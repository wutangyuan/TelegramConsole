#!/usr/bin/env python3
"""Generate program-friendly A-share premarket, intraday, or closing market briefs."""

from __future__ import annotations

import argparse
import concurrent.futures
import csv
import datetime as dt
import html
import io
import json
import math
import os
import re
import sys
import tempfile
import time
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from html.parser import HTMLParser
from typing import Any
from zoneinfo import ZoneInfo


SCHEMA_VERSION = "1.1"
CHINA_TZ = ZoneInfo("Asia/Shanghai")
TENCENT_INDEX_URL = "https://qt.gtimg.cn/q=sh000001,sz399001,sz399006,sh000300,sh000688"
SINA_BASE_URL = "https://vip.stock.finance.sina.com.cn/quotes_service/api/json_v2.php"
SINA_COUNT_PATH = "Market_Center.getHQNodeStockCount"
SINA_LIST_PATH = "Market_Center.getHQNodeData"
FRED_CSV_URL = "https://fred.stlouisfed.org/graph/fredgraph.csv"
EASTMONEY_REPORT_URL = "https://reportapi.eastmoney.com/report/list"
EASTMONEY_SECTOR_URL = "https://82.push2.eastmoney.com/webguest/api/qt/clist/get"
NBS_PREVIEW_URL = "https://www.stats.gov.cn/fbyg/"
SZSE_CALENDAR_URL = "https://investor.szse.cn/English/services/trading/calendar/index.html"
OFFICIAL_EVENT_SOURCES = (
    ("中国人民银行", "https://www.pbc.gov.cn/"),
    ("中国证监会", "https://www.csrc.gov.cn/csrc/c100119/common_list.shtml"),
    ("上海证券交易所", "https://www.sse.com.cn/"),
)
PAGE_SIZE = 100
MAX_WORKERS = 4
HTTP_ATTEMPTS = 4
CACHE_PATH = Path(tempfile.gettempdir()) / "a-share-open-close-market-cache-v1.json"


class ReportError(Exception):
    def __init__(self, code: str, message: str, exit_code: int = 2) -> None:
        super().__init__(message)
        self.code = code
        self.exit_code = exit_code


def parse_args() -> argparse.Namespace:
    parser = argparse.ArgumentParser(description="A股每日盘前/盘中/收盘结构化简报")
    parser.add_argument("mode", choices=("open", "intraday", "close"))
    parser.add_argument("--format", choices=("json", "text", "html"), default="json")
    parser.add_argument("--output", help="将结果写入文件；省略时输出到 stdout")
    parser.add_argument("--pretty", action="store_true")
    parser.add_argument("--date", help="要求数据属于该交易日（YYYY-MM-DD）")
    parser.add_argument(
        "--premarket-date",
        help="生成该日期的盘前分析（YYYY-MM-DD）；A 股部分使用最近交易日收盘数据，不等待当日开盘",
    )
    parser.add_argument(
        "--intraday-if-open",
        action="store_true",
        help="盘前窗口已结束且行情源已产生目标交易日数据时，自动生成盘中快照或收盘复盘",
    )
    parser.add_argument("--top", type=int, default=5)
    parser.add_argument("--research-top", type=int, help="券商研报关注标的数量；默认与 --top 相同")
    parser.add_argument("--timeout", type=float, default=12.0)
    parser.add_argument("--proxy", help="显式 HTTP/HTTPS 代理 URL")
    parser.add_argument("--cache-ttl", type=float, default=60.0, help="跨进程缓存秒数，默认 60")
    parser.add_argument("--refresh", action="store_true", help="忽略缓存并重新请求行情源")
    args = parser.parse_args()
    if not 0 <= args.top <= 20:
        parser.error("--top must be between 0 and 20")
    if args.research_top is not None and not 0 <= args.research_top <= 20:
        parser.error("--research-top must be between 0 and 20")
    if args.timeout <= 0:
        parser.error("--timeout must be positive")
    if args.cache_ttl < 0:
        parser.error("--cache-ttl cannot be negative")
    if args.date and args.premarket_date:
        parser.error("--date and --premarket-date cannot be used together")
    if args.premarket_date and args.mode != "open":
        parser.error("--premarket-date is only valid for open mode")
    if args.intraday_if_open and not args.premarket_date:
        parser.error("--intraday-if-open requires --premarket-date")
    for argument_name, value in (("--date", args.date), ("--premarket-date", args.premarket_date)):
        if value:
            try:
                dt.date.fromisoformat(value)
            except ValueError:
                parser.error(f"{argument_name} must use YYYY-MM-DD")
    return args


def make_opener(proxy: str | None) -> urllib.request.OpenerDirector:
    if proxy:
        return urllib.request.build_opener(urllib.request.ProxyHandler({"http": proxy, "https": proxy}))
    return urllib.request.build_opener()


def request_bytes(
    url: str,
    timeout: float,
    proxy: str | None,
    referer: str,
    *,
    expect_json: bool = False,
    source_name: str = "",
) -> bytes:
    request = urllib.request.Request(
        url,
        headers={"Accept": "*/*", "User-Agent": "a-share-open-close/1.0", "Referer": referer},
    )
    last_error: Exception | None = None
    source = urllib.parse.urlparse(url).netloc or url
    for attempt in range(HTTP_ATTEMPTS):
        try:
            with make_opener(proxy).open(request, timeout=timeout) as response:
                raw = response.read()
            if expect_json:
                try:
                    json.loads(raw.decode("utf-8-sig"))
                except (UnicodeDecodeError, json.JSONDecodeError) as exc:
                    # Upstream may return a rate-limit/maintenance HTML page with HTTP 200.
                    # Treat it as a transient failure and retry instead of failing the whole report.
                    snippet = repr(raw[:120])
                    last_error = ReportError(
                        "invalid_source_response",
                        f"{source_name}返回了无效 JSON（前 {min(len(raw), 120)} 字节：{snippet}）",
                    )
                    if attempt == HTTP_ATTEMPTS - 1:
                        raise last_error from exc
                    time.sleep(1.5 * (attempt + 1))
                    continue
            return raw
        except urllib.error.HTTPError as exc:
            last_error = exc
            retryable = exc.code in (408, 425, 429, 456) or 500 <= exc.code <= 599
            if not retryable or attempt == HTTP_ATTEMPTS - 1:
                break
        except (urllib.error.URLError, TimeoutError, OSError) as exc:
            last_error = exc
            if attempt == HTTP_ATTEMPTS - 1:
                break
        time.sleep(1.5 * (attempt + 1))
    raise ReportError(
        "source_unavailable",
        f"行情源请求失败（{source}，已重试 {HTTP_ATTEMPTS} 次）: {last_error}",
    ) from last_error


def finite_number(value: Any) -> float | None:
    if isinstance(value, bool) or value is None:
        return None
    try:
        number = float(value)
    except (TypeError, ValueError):
        return None
    return number if math.isfinite(number) else None


def round_number(value: float | None, digits: int = 2) -> float | None:
    return None if value is None else round(value, digits)


def parse_tencent_indices(timeout: float, proxy: str | None) -> list[dict[str, Any]]:
    raw = request_bytes(TENCENT_INDEX_URL, timeout, proxy, "https://gu.qq.com/")
    text = raw.decode("gb18030", errors="replace")
    indices: list[dict[str, Any]] = []
    for statement in text.split(";"):
        if '="' not in statement:
            continue
        content = statement.split('="', 1)[1].rstrip('"\r\n ')
        fields = content.split("~")
        if len(fields) < 36:
            continue
        try:
            quote_time = dt.datetime.strptime(fields[30], "%Y%m%d%H%M%S").replace(tzinfo=CHINA_TZ)
        except ValueError:
            continue
        indices.append(
            {
                "code": fields[2],
                "name": fields[1],
                "current": finite_number(fields[3]),
                "previous_close": finite_number(fields[4]),
                "open": finite_number(fields[5]),
                "change": finite_number(fields[31]),
                "change_pct": finite_number(fields[32]),
                "high": finite_number(fields[33]),
                "low": finite_number(fields[34]),
                "quote_time": quote_time,
            }
        )
    if len(indices) < 3:
        raise ReportError("incomplete_source_data", f"主要指数数据不完整: indices={len(indices)}")
    return indices


def parse_json_bytes(raw: bytes, source_name: str) -> Any:
    try:
        return json.loads(raw.decode("utf-8-sig"))
    except (UnicodeDecodeError, json.JSONDecodeError) as exc:
        raise ReportError("invalid_source_response", f"{source_name}返回了无效 JSON") from exc


def decode_web_text(raw: bytes) -> str:
    for encoding in ("utf-8-sig", "utf-8", "gb18030"):
        try:
            return raw.decode(encoding)
        except UnicodeDecodeError:
            continue
    return raw.decode("utf-8", errors="replace")


def fetch_szse_holidays(year: int, timeout: float, proxy: str | None) -> set[dt.date]:
    raw = request_bytes(SZSE_CALENDAR_URL, timeout, proxy, "https://investor.szse.cn/English/")
    text = decode_web_text(raw)
    text = html.unescape(re.sub(r"<[^>]+>", " ", text))
    text = re.sub(r"\s+", " ", text)
    year_match = re.search(r"Holiday Schedule\s*\(\s*((?:\d\s*){4})\)", text, re.IGNORECASE)
    calendar_year = int(re.sub(r"\s+", "", year_match.group(1))) if year_match else None
    if calendar_year != year:
        raise ReportError("calendar_unavailable", f"深交所交易日历尚未提供 {year} 年休市安排")

    months = {
        name.lower(): number for number, name in enumerate(
            ("", "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December")
        ) if name
    }
    month_pattern = "|".join(name.title() for name in months)
    ordinal = r"\s*(?:st|nd|rd|th)?"
    holidays: set[dt.date] = set()
    range_pattern = re.compile(
        rf"close\s+from\s+({month_pattern})\s+(\d{{1,2}}){ordinal}[^.]*?\s+to\s+"
        rf"(?:({month_pattern})\s+)?(\d{{1,2}}){ordinal}",
        re.IGNORECASE,
    )
    for match in range_pattern.finditer(text):
        start_month = months[match.group(1).lower()]
        end_month = months[(match.group(3) or match.group(1)).lower()]
        current = dt.date(year, start_month, int(match.group(2)))
        end = dt.date(year, end_month, int(match.group(4)))
        while current <= end:
            holidays.add(current)
            current += dt.timedelta(days=1)
    single_pattern = re.compile(
        rf"close\s+on\s+({month_pattern})\s+(\d{{1,2}}){ordinal}", re.IGNORECASE
    )
    for match in single_pattern.finditer(text):
        holidays.add(dt.date(year, months[match.group(1).lower()], int(match.group(2))))
    if not holidays:
        raise ReportError("calendar_unavailable", f"无法解析深交所 {year} 年休市安排")
    return holidays


def fetch_fred_us_market(timeout: float, proxy: str | None, end_date: dt.date) -> dict[str, Any]:
    definitions = (
        ("DJIA", "道琼斯"),
        ("SP500", "标普500"),
        ("NASDAQCOM", "纳斯达克"),
        ("VIXCLS", "VIX恐慌指数"),
    )

    def fetch_series(series_id: str, name: str) -> dict[str, Any] | None:
        params = {
            "id": series_id,
            "cosd": (end_date - dt.timedelta(days=14)).isoformat(),
            "coed": end_date.isoformat(),
        }
        url = f"{FRED_CSV_URL}?{urllib.parse.urlencode(params)}"
        raw = request_bytes(url, timeout, proxy, "https://fred.stlouisfed.org/")
        rows = list(csv.DictReader(io.StringIO(raw.decode("utf-8-sig"))))
        observations: list[tuple[str, float]] = []
        for row in rows:
            value = finite_number(row.get(series_id))
            if value is not None:
                observations.append((str(row.get("observation_date") or ""), value))
        if not observations:
            return None
        date_text, value = observations[-1]
        previous = observations[-2][1] if len(observations) > 1 else None
        return {
            "series_id": series_id,
            "name": name,
            "date": date_text,
            "value": round_number(value),
            "change_pct": round_number(pct_change(value, previous)),
        }

    items: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=4) as executor:
        futures = [executor.submit(fetch_series, series_id, name) for series_id, name in definitions]
        for future in concurrent.futures.as_completed(futures):
            if item := future.result():
                items.append(item)
    order = {series_id: index for index, (series_id, _) in enumerate(definitions)}
    items.sort(key=lambda item: order[item["series_id"]])
    if len(items) < 3:
        raise ReportError("incomplete_source_data", "FRED 隔夜美股数据不完整")
    latest_date = max(item["date"] for item in items if item["date"])
    return {"as_of": latest_date, "items": items, "source": "FRED（圣路易斯联储）"}


def fetch_tencent_us_market(timeout: float, proxy: str | None) -> dict[str, Any]:
    url = "https://qt.gtimg.cn/q=usDJI,usIXIC,usINX"
    raw = request_bytes(url, timeout, proxy, "https://gu.qq.com/")
    definitions = {".DJI": ("DJIA", "道琼斯"), ".IXIC": ("NASDAQCOM", "纳斯达克"), ".INX": ("SP500", "标普500")}
    items: list[dict[str, Any]] = []
    for statement in raw.decode("gb18030", errors="replace").split(";"):
        if '="' not in statement:
            continue
        fields = statement.split('="', 1)[1].rstrip('"\r\n ').split("~")
        if len(fields) < 33 or fields[2] not in definitions:
            continue
        series_id, name = definitions[fields[2]]
        items.append(
            {
                "series_id": series_id,
                "name": name,
                "date": fields[30][:10],
                "value": round_number(finite_number(fields[3])),
                "change_pct": round_number(finite_number(fields[32])),
            }
        )
    if len(items) < 3:
        raise ReportError("incomplete_source_data", "腾讯美股指数备用行情不完整")
    order = {"DJIA": 0, "SP500": 1, "NASDAQCOM": 2}
    items.sort(key=lambda item: order[item["series_id"]])
    return {
        "as_of": max(item["date"] for item in items),
        "items": items,
        "source": "腾讯行情（FRED不可用时的备用源）",
        "is_fallback": True,
    }


def fetch_us_market(timeout: float, proxy: str | None, end_date: dt.date) -> dict[str, Any]:
    try:
        return fetch_fred_us_market(timeout, proxy, end_date)
    except ReportError as fred_error:
        result = fetch_tencent_us_market(timeout, proxy)
        result["fallback_reason"] = str(fred_error)
        return result


def fetch_sector_moves(timeout: float, proxy: str | None, top: int) -> dict[str, Any]:
    def fetch_direction(order: int) -> list[dict[str, Any]]:
        params = {
            "pn": 1,
            "pz": max(10, top),
            "po": order,
            "np": 1,
            "fltt": 2,
            "invt": 2,
            "fid": "f3",
            "fs": "m:90+s:4",
            "fields": "f12,f14,f2,f3,f62,f184",
            "ut": "bd1d9ddb04089700cf9c27f6f7426281",
        }
        url = f"{EASTMONEY_SECTOR_URL}?{urllib.parse.urlencode(params)}"
        payload = parse_json_bytes(request_bytes(
            url, timeout, proxy, "https://quote.eastmoney.com/center/",
            expect_json=True, source_name="东方财富板块行情"), "东方财富板块行情")
        rows = payload.get("data", {}).get("diff", []) if isinstance(payload, dict) else []
        sectors = []
        for row in rows:
            if not isinstance(row, dict):
                continue
            name = str(row.get("f14") or "").strip()
            change_pct = finite_number(row.get("f3"))
            if not name or change_pct is None:
                continue
            sectors.append(
                {
                    "code": str(row.get("f12") or ""),
                    "name": name,
                    "change_pct": round_number(change_pct),
                    "net_inflow_cny": round_number(finite_number(row.get("f62"))),
                }
            )
        return sectors

    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as executor:
        leaders_future = executor.submit(fetch_direction, 1)
        laggards_future = executor.submit(fetch_direction, 0)
        leaders, laggards = leaders_future.result(), laggards_future.result()
    if not leaders or not laggards:
        raise ReportError("incomplete_source_data", "东方财富板块行情为空")
    return {
        "leaders": leaders[:top],
        "laggards": laggards[:top],
        "source": "东方财富板块行情",
    }


def fetch_broker_reports(timeout: float, proxy: str | None, end_date: dt.date) -> list[dict[str, Any]]:
    params = {
        "pageSize": 80,
        "beginTime": (end_date - dt.timedelta(days=10)).isoformat(),
        "endTime": end_date.isoformat(),
        "pageNo": 1,
        "fields": "",
        "qType": 0,
    }
    url = f"{EASTMONEY_REPORT_URL}?{urllib.parse.urlencode(params)}"
    payload = parse_json_bytes(request_bytes(
        url, timeout, proxy, "https://data.eastmoney.com/report/",
        expect_json=True, source_name="东方财富券商研报"), "东方财富券商研报")
    rows = payload.get("data", []) if isinstance(payload, dict) else []
    reports: list[dict[str, Any]] = []
    for row in rows:
        if not isinstance(row, dict):
            continue
        code = str(row.get("stockCode") or "").strip()
        name = str(row.get("stockName") or "").strip()
        organisation = str(row.get("orgSName") or row.get("orgName") or "").strip()
        title = str(row.get("title") or "").strip()
        if not re.fullmatch(r"[036]\d{5}", code) or not name or not organisation or not title:
            continue
        reports.append(
            {
                "code": code,
                "name": name,
                "organisation": organisation,
                "rating": str(row.get("emRatingName") or row.get("sRatingName") or "未评级").strip(),
                "title": title,
                "industry": str(row.get("indvInduName") or "").strip(),
                "published_at": str(row.get("publishDate") or "")[:19],
                "source_url": f"https://data.eastmoney.com/report/{code}.html",
            }
        )
    if not reports:
        raise ReportError("incomplete_source_data", "近期公开券商研报为空")
    return reports


class AnchorTextParser(HTMLParser):
    def __init__(self) -> None:
        super().__init__()
        self.items: list[tuple[str, str]] = []
        self._href: str | None = None
        self._parts: list[str] = []

    def handle_starttag(self, tag: str, attrs: list[tuple[str, str | None]]) -> None:
        if tag.lower() == "a":
            self._href = dict(attrs).get("href")
            self._parts = []

    def handle_data(self, data: str) -> None:
        if self._href is not None:
            self._parts.append(data)

    def handle_endtag(self, tag: str) -> None:
        if tag.lower() == "a" and self._href is not None:
            text = re.sub(r"\s+", " ", "".join(self._parts)).strip()
            if text:
                self.items.append((text, self._href))
            self._href = None
            self._parts = []


def date_from_url(url: str) -> dt.date | None:
    match = re.search(r"(?<!\d)(20\d{6})(?!\d)", url)
    if not match:
        return None
    try:
        return dt.datetime.strptime(match.group(1), "%Y%m%d").date()
    except ValueError:
        return None


def fetch_nbs_events(reference_date: dt.date, timeout: float, proxy: str | None) -> list[dict[str, Any]]:
    raw = request_bytes(NBS_PREVIEW_URL, min(timeout, 7), proxy, NBS_PREVIEW_URL)
    parser = AnchorTextParser()
    parser.feed(decode_web_text(raw))
    candidates: list[tuple[dt.date, str, str]] = []
    seen: set[str] = set()
    for text, href in parser.items:
        match = re.match(r"(\d{1,2})月(\d{1,2})日\s+周.\s+(\d{1,2}:\d{2})", text)
        if not match:
            continue
        try:
            event_date = dt.date(reference_date.year, int(match.group(1)), int(match.group(2)))
        except ValueError:
            continue
        if not reference_date <= event_date <= reference_date + dt.timedelta(days=7):
            continue
        url = urllib.parse.urljoin(NBS_PREVIEW_URL, href)
        if url not in seen:
            seen.add(url)
            candidates.append((event_date, match.group(3), url))

    def fetch_detail(candidate: tuple[dt.date, str, str]) -> dict[str, Any]:
        event_date, event_time, url = candidate
        page = decode_web_text(request_bytes(url, min(timeout, 7), proxy, NBS_PREVIEW_URL))
        match = re.search(r"trs_editor_view[^>]*>.*?<p[^>]*>.*?(?:<span[^>]*>)?(.*?)(?:</span>)?</p>", page, re.S | re.I)
        title = re.sub(r"<[^>]+>", " ", match.group(1) if match else "国家统计局数据发布")
        title = html.unescape(re.sub(r"\s+", " ", title)).strip()
        return {
            "title": title or "国家统计局数据发布",
            "source": "国家统计局",
            "date": event_date.isoformat(),
            "time": event_time,
            "url": url,
        }

    items: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=min(4, max(1, len(candidates)))) as executor:
        futures = [executor.submit(fetch_detail, candidate) for candidate in candidates[:4]]
        for future in concurrent.futures.as_completed(futures):
            try:
                items.append(future.result())
            except ReportError:
                continue
    return sorted(items, key=lambda item: (item["date"], item["time"]))


def fetch_official_source(
    name: str,
    url: str,
    reference_date: dt.date,
    timeout: float,
    proxy: str | None,
) -> list[dict[str, Any]]:
    raw = request_bytes(url, min(timeout, 7), proxy, url)
    parser = AnchorTextParser()
    parser.feed(decode_web_text(raw))
    keywords = ("发布", "公告", "数据", "统计", "利率", "公开市场", "逆回购", "监管", "交易", "指数")
    seen: set[str] = set()
    items: list[dict[str, Any]] = []
    for title, href in parser.items:
        normalized = re.sub(r"\s+", " ", title).strip(" -｜|")
        if not 8 <= len(normalized) <= 90 or not any(keyword in normalized for keyword in keywords):
            continue
        if normalized in seen:
            continue
        published = date_from_url(href)
        if published is None or not reference_date - dt.timedelta(days=3) <= published <= reference_date:
            continue
        seen.add(normalized)
        items.append({"title": normalized, "source": name, "date": published.isoformat(), "url": urllib.parse.urljoin(url, href)})
        if len(items) >= 2:
            break
    return items


def fetch_official_events(reference_date: dt.date, timeout: float, proxy: str | None) -> list[dict[str, Any]]:
    try:
        items = fetch_nbs_events(reference_date, timeout, proxy)
    except ReportError:
        items = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(OFFICIAL_EVENT_SOURCES)) as executor:
        futures = {
            executor.submit(fetch_official_source, name, url, reference_date, timeout, proxy): name
            for name, url in OFFICIAL_EVENT_SOURCES
        }
        for future in concurrent.futures.as_completed(futures):
            try:
                items.extend(future.result())
            except ReportError:
                continue
    if not items:
        raise ReportError("source_unavailable", "官方事件信息源暂不可用")
    return items[:6]


def fetch_enrichments(timeout: float, proxy: str | None, session_date: dt.date, top: int) -> dict[str, Any]:
    jobs = {
        "us_market": lambda: fetch_us_market(timeout, proxy, session_date),
        "sectors": lambda: fetch_sector_moves(timeout, proxy, top),
        "broker_reports": lambda: fetch_broker_reports(timeout, proxy, session_date),
        "official_events": lambda: fetch_official_events(session_date, timeout, proxy),
    }
    results: dict[str, Any] = {}
    statuses: list[dict[str, str]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=len(jobs)) as executor:
        futures = {executor.submit(job): name for name, job in jobs.items()}
        for future in concurrent.futures.as_completed(futures):
            name = futures[future]
            try:
                results[name] = future.result()
                statuses.append({"provider": name, "status": "ok", "detail": ""})
            except (ReportError, ValueError, KeyError) as exc:
                results[name] = None
                statuses.append({"provider": name, "status": "unavailable", "detail": str(exc)})
    results["source_status"] = sorted(statuses, key=lambda item: item["provider"])
    return results


def sina_url(path: str, params: dict[str, Any]) -> str:
    return f"{SINA_BASE_URL}/{path}?{urllib.parse.urlencode(params)}"


def fetch_sina_page(page: int, timeout: float, proxy: str | None) -> list[dict[str, Any]]:
    url = sina_url(
        SINA_LIST_PATH,
        {
            "page": page,
            "num": PAGE_SIZE,
            "sort": "symbol",
            "asc": 1,
            "node": "hs_a",
            "symbol": "",
            "_s_r_a": "page",
        },
    )
    payload = parse_json_bytes(request_bytes(
        url, timeout, proxy, "https://finance.sina.com.cn/",
        expect_json=True, source_name="新浪股票列表"), "新浪股票列表")
    if not isinstance(payload, list):
        raise ReportError("invalid_source_response", f"新浪股票列表第 {page} 页格式无效")
    return [row for row in payload if isinstance(row, dict) and not str(row.get("symbol", "")).startswith("bj")]


def fetch_sina_stocks(timeout: float, proxy: str | None) -> list[dict[str, Any]]:
    count_url = sina_url(SINA_COUNT_PATH, {"node": "hs_a"})
    count_payload = parse_json_bytes(
        request_bytes(
            count_url, timeout, proxy, "https://finance.sina.com.cn/",
            expect_json=True, source_name="新浪股票数量"),
        "新浪股票数量",
    )
    try:
        count = int(count_payload)
    except (TypeError, ValueError) as exc:
        raise ReportError("invalid_source_response", "新浪股票数量格式无效") from exc
    pages = max(1, math.ceil(count / PAGE_SIZE))
    rows: list[dict[str, Any]] = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=MAX_WORKERS) as executor:
        futures = [executor.submit(fetch_sina_page, page, timeout, proxy) for page in range(1, pages + 1)]
        for future in concurrent.futures.as_completed(futures):
            rows.extend(future.result())
    unique = {str(row.get("symbol") or row.get("code")): row for row in rows}
    stocks = list(unique.values())
    if len(stocks) < 4500:
        raise ReportError("incomplete_source_data", f"沪深 A 股数据不完整: stocks={len(stocks)}, expected≈{count}")
    return stocks


def load_cache(ttl: float) -> tuple[list[dict[str, Any]], list[dict[str, Any]]] | None:
    if ttl <= 0 or not CACHE_PATH.exists() or time.time() - CACHE_PATH.stat().st_mtime > ttl:
        return None
    try:
        payload = json.loads(CACHE_PATH.read_text(encoding="utf-8"))
        indices = payload["indices"]
        stocks = payload["stocks"]
        for row in indices:
            row["quote_time"] = dt.datetime.fromisoformat(row["quote_time"])
        if len(indices) < 3 or len(stocks) < 4500:
            return None
        return indices, stocks
    except (OSError, KeyError, TypeError, ValueError, json.JSONDecodeError):
        return None


def save_cache(indices: list[dict[str, Any]], stocks: list[dict[str, Any]]) -> None:
    temporary = CACHE_PATH.with_suffix(f".{os.getpid()}.tmp")
    serialized_indices = [dict(row, quote_time=row["quote_time"].isoformat()) for row in indices]
    try:
        temporary.write_text(
            json.dumps({"indices": serialized_indices, "stocks": stocks}, ensure_ascii=False, separators=(",", ":")),
            encoding="utf-8",
        )
        os.replace(temporary, CACHE_PATH)
    except OSError:
        try:
            temporary.unlink(missing_ok=True)
        except OSError:
            pass


def fetch_market(
    timeout: float,
    proxy: str | None,
    cache_ttl: float,
    refresh: bool,
) -> tuple[list[dict[str, Any]], list[dict[str, Any]]]:
    if not refresh and (cached := load_cache(cache_ttl)) is not None:
        return cached
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as executor:
        index_future = executor.submit(parse_tencent_indices, timeout, proxy)
        stock_future = executor.submit(fetch_sina_stocks, timeout, proxy)
        indices, stocks = index_future.result(), stock_future.result()
    save_cache(indices, stocks)
    return indices, stocks


def pct_change(value: float | None, previous: float | None) -> float | None:
    if value is None or previous is None or previous == 0:
        return None
    return (value - previous) / previous * 100


def build_index(row: dict[str, Any], mode: str) -> dict[str, Any]:
    previous = finite_number(row.get("previous_close"))
    value = finite_number(row.get("open" if mode == "open" else "current"))
    pct = pct_change(value, previous) if mode == "open" else finite_number(row.get("change_pct"))
    change = None if value is None or previous is None else value - previous
    return {
        "code": row["code"],
        "name": row["name"],
        "value": round_number(value),
        "change": round_number(change),
        "change_pct": round_number(pct),
        "previous_close": round_number(previous),
        "open": round_number(finite_number(row.get("open"))),
        "high": round_number(finite_number(row.get("high"))),
        "low": round_number(finite_number(row.get("low"))),
    }


def build_stock_move(row: dict[str, Any], mode: str) -> dict[str, Any] | None:
    previous = finite_number(row.get("settlement"))
    value = finite_number(row.get("open" if mode == "open" else "trade"))
    pct = pct_change(value, previous) if mode == "open" else finite_number(row.get("changepercent"))
    code = str(row.get("code") or "")
    name = str(row.get("name") or "")
    if not code or not name or value is None or value <= 0 or previous is None or previous <= 0 or pct is None:
        return None
    return {
        "code": code,
        "name": name,
        "value": round_number(value),
        "change": round_number(value - previous),
        "change_pct": round_number(pct),
    }


def build_research_watch(
    reports: list[dict[str, Any]] | None,
    moves: list[dict[str, Any]],
    top: int,
) -> list[dict[str, Any]]:
    if not reports or top <= 0:
        return []
    moves_by_code = {item["code"]: item for item in moves}
    grouped: dict[str, list[dict[str, Any]]] = {}
    for report in reports:
        grouped.setdefault(report["code"], []).append(report)
    ranked = sorted(
        grouped.values(),
        key=lambda group: (len({item["organisation"] for item in group}), max(item["published_at"] for item in group)),
        reverse=True,
    )
    result: list[dict[str, Any]] = []
    for group in ranked[:top]:
        latest = max(group, key=lambda item: item["published_at"])
        move = moves_by_code.get(latest["code"], {})
        organisations = list(dict.fromkeys(item["organisation"] for item in group))
        result.append(
            {
                **latest,
                "report_count": len(group),
                "organisations": organisations[:3],
                "value": move.get("value"),
                "change_pct": move.get("change_pct"),
            }
        )
    return result


def build_market_features(
    breadth: dict[str, Any],
    overnight_us: dict[str, Any] | None,
    sectors: dict[str, Any] | None,
) -> list[str]:
    features: list[str] = []
    if overnight_us:
        equity = [item for item in overnight_us.get("items", []) if item.get("series_id") != "VIXCLS"]
        positive = sum(1 for item in equity if (item.get("change_pct") or 0) > 0)
        negative = sum(1 for item in equity if (item.get("change_pct") or 0) < 0)
        if positive == len(equity) and equity:
            features.append("隔夜美股三大指数集体收涨，外盘风险偏好偏强。")
        elif negative == len(equity) and equity:
            features.append("隔夜美股三大指数集体收跌，外盘风险偏好偏弱。")
        elif equity:
            features.append("隔夜美股主要指数涨跌分化，外盘方向并不一致。")
        vix = next((item for item in overnight_us.get("items", []) if item.get("series_id") == "VIXCLS"), None)
        if vix and vix.get("change_pct") is not None:
            direction = "上升" if vix["change_pct"] > 0 else "回落"
            features.append(f"VIX {direction} {abs(vix['change_pct']):.2f}%，关注波动率变化。")
    ratio = finite_number(breadth.get("advance_decline_ratio"))
    if ratio is not None:
        if ratio >= 1.5:
            features.append("A股上涨家数明显多于下跌家数，市场宽度偏强。")
        elif ratio <= 0.67:
            features.append("A股下跌家数明显多于上涨家数，市场宽度偏弱。")
        else:
            features.append("A股涨跌家数接近，市场宽度相对均衡。")
    if sectors and sectors.get("leaders"):
        names = "、".join(item["name"] for item in sectors["leaders"][:3])
        features.append(f"行业涨幅靠前方向：{names}。")
    return features


def build_premarket_outlook(
    breadth: dict[str, Any],
    overnight_us: dict[str, Any] | None,
    sectors: dict[str, Any] | None,
) -> dict[str, list[str]]:
    """Build conditional premarket observations without pretending to predict a certain outcome."""
    signals: list[str] = []
    scenarios: list[str] = []
    risks: list[str] = []

    us_equity = [] if not overnight_us else [
        item for item in overnight_us.get("items", []) if item.get("series_id") != "VIXCLS"
    ]
    us_changes = [finite_number(item.get("change_pct")) for item in us_equity]
    us_changes = [value for value in us_changes if value is not None]
    positive_us = sum(1 for value in us_changes if value > 0)
    negative_us = sum(1 for value in us_changes if value < 0)
    if us_changes:
        if positive_us == len(us_changes):
            signals.append("隔夜美股主要指数普涨，外盘风险偏好对 A 股开盘情绪偏正面。")
        elif negative_us == len(us_changes):
            signals.append("隔夜美股主要指数普跌，A 股开盘需防范外盘风险偏好传导。")
        else:
            signals.append("隔夜美股主要指数分化，A 股更可能由国内事件与行业线索主导。")

    vix = None if not overnight_us else next(
        (item for item in overnight_us.get("items", []) if item.get("series_id") == "VIXCLS"), None
    )
    vix_change = None if not vix else finite_number(vix.get("change_pct"))
    if vix_change is not None:
        signals.append(
            f"VIX 隔夜{'上升' if vix_change > 0 else '回落'} {abs(vix_change):.2f}%，"
            f"{'波动风险升温' if vix_change > 0 else '短线避险压力缓和'}。"
        )

    ratio = finite_number(breadth.get("advance_decline_ratio"))
    if ratio is not None:
        if ratio >= 1.35:
            signals.append("上一交易日 A 股市场宽度偏强，盘前可观察强势方向是否延续。")
        elif ratio <= 0.75:
            signals.append("上一交易日 A 股市场宽度偏弱，盘前应优先观察止跌确认而非追高。")
        else:
            signals.append("上一交易日 A 股涨跌分布相对均衡，盘前暂无单边宽度优势。")

    leaders = [] if not sectors else sectors.get("leaders", [])[:3]
    if leaders:
        signals.append("上一交易日强势行业线索：" + "、".join(item["name"] for item in leaders) + "。")

    external_bias = positive_us - negative_us
    if external_bias > 0 and (ratio is None or ratio >= 0.9):
        scenarios.append("基准情景：开盘情绪偏稳或偏强；若量价同步，可关注强势板块中的承接。")
    elif external_bias < 0 or (ratio is not None and ratio < 0.75):
        scenarios.append("基准情景：开盘可能承压；若指数低开，应等待抛压收敛和成交确认。")
    else:
        scenarios.append("基准情景：指数或延续震荡分化，事件驱动与业绩线索的相对强弱更重要。")
    scenarios.append("验证条件：集合竞价与开盘后成交额、主要指数方向、板块扩散度需相互印证。")
    risks.extend(
        [
            "盘前判断基于公开的上一交易日和隔夜数据，突发政策、公告与海外事件可能使情景失效。",
            "关注候选来自公开券商研报索引，不等同于买入评级复核，更不代表确定收益。",
        ]
    )
    return {"signals": signals, "scenarios": scenarios, "risks": risks}


def build_report(
    mode: str,
    indices_raw: list[dict[str, Any]],
    stocks_raw: list[dict[str, Any]],
    top: int,
    research_top: int | None = None,
    enrichments: dict[str, Any] | None = None,
    report_date: dt.date | None = None,
    execution_note: str | None = None,
) -> dict[str, Any]:
    enrichments = enrichments or {}
    now = dt.datetime.now(CHINA_TZ)
    as_of = max(row["quote_time"] for row in indices_raw)
    is_premarket = mode == "open" and report_date is not None
    source_mode = "open" if mode == "open" and not is_premarket else "close"
    moves = [move for row in stocks_raw if (move := build_stock_move(row, source_mode)) is not None]
    advancing = sum(1 for move in moves if move["change_pct"] > 0.005)
    declining = sum(1 for move in moves if move["change_pct"] < -0.005)
    unchanged = len(moves) - advancing - declining
    ranked = sorted(moves, key=lambda item: item["change_pct"], reverse=True)
    amount = sum(finite_number(row.get("amount")) or 0 for row in stocks_raw) if source_mode == "close" else None
    ratio = None if declining == 0 else advancing / declining
    snapshot_at = (
        now
        if is_premarket
        else dt.datetime.combine(as_of.date(), dt.time(9, 30), tzinfo=CHINA_TZ)
        if mode == "open"
        else as_of
    )
    breadth = {
        "symbols_counted": len(moves),
        "advancing": advancing,
        "declining": declining,
        "unchanged": unchanged,
        "advance_decline_ratio": round_number(ratio),
        "up_5_pct_or_more": sum(1 for move in moves if move["change_pct"] >= 5),
        "down_5_pct_or_more": sum(1 for move in moves if move["change_pct"] <= -5),
        "up_9_5_pct_or_more": sum(1 for move in moves if move["change_pct"] >= 9.5),
        "down_9_5_pct_or_more": sum(1 for move in moves if move["change_pct"] <= -9.5),
    }
    overnight_us = enrichments.get("us_market")
    sectors = enrichments.get("sectors")
    research_limit = top if research_top is None else research_top
    research_watch = build_research_watch(enrichments.get("broker_reports"), moves, research_limit)
    return {
        "schema_version": SCHEMA_VERSION,
        "ok": True,
        "market": "A-share",
        "mode": mode,
        "analysis_type": "premarket" if is_premarket else mode,
        "report_date": (report_date or as_of.date()).isoformat(),
        "session_date": as_of.date().isoformat(),
        "snapshot_at": snapshot_at.isoformat(timespec="seconds"),
        "as_of": as_of.isoformat(timespec="seconds"),
        "generated_at": now.isoformat(timespec="seconds"),
        "execution_note": execution_note,
        "data_status": "premarket_previous_session" if is_premarket else (
            "current_session" if as_of.date() == now.date() else "latest_available"
        ),
        "indices": [build_index(row, source_mode) for row in indices_raw],
        "breadth": breadth,
        "turnover": None if amount is None else {
            "amount_cny": round(amount, 2),
            "amount_trillion_cny": round(amount / 1_000_000_000_000, 3),
        },
        "leaders": ranked[:top],
        "laggards": list(reversed(ranked[-top:])) if top else [],
        "overnight_us": overnight_us,
        "market_features": build_market_features(breadth, overnight_us, sectors),
        "premarket_outlook": build_premarket_outlook(breadth, overnight_us, sectors) if is_premarket else None,
        "sector_moves": sectors,
        "today_events": enrichments.get("official_events") or [],
        "research_watch": research_watch,
        "research_watch_limit": research_limit,
        "research_watch_note": (
            "最近 10 日公开券商研报关注度，仅作盘前候选与原文索引，不代表本程序推荐或买入建议。"
            if is_premarket
            else "最近 10 日公开券商研报关注度，仅作关注标的与原文索引，不代表本程序推荐或买入建议。"
        ),
        "source_status": enrichments.get("source_status", []),
        "source": {
            "providers": [
                "腾讯行情（A股指数）",
                "新浪行情（A股个股）",
                "FRED/圣路易斯联储（美股与VIX）",
                "东方财富（板块行情与券商研报聚合）",
                "统计局/央行/证监会/交易所（官方信息）",
                "深交所（交易日历）",
            ],
            "indices_endpoint": TENCENT_INDEX_URL,
            "stocks_endpoint": f"{SINA_BASE_URL}/{SINA_LIST_PATH}",
            "trading_calendar_endpoint": SZSE_CALENDAR_URL,
            "is_official_exchange_feed": False,
        },
        "disclaimer": "行情与研报索引仅供信息参考，不构成投资建议；请核对原始来源并自行承担决策风险。",
    }


def sign(value: float | None) -> str:
    return "--" if value is None else f"{value:+.2f}%"


def short_text(value: Any, length: int = 42) -> str:
    text = re.sub(r"\s+", " ", str(value or "")).strip()
    return text if len(text) <= length else text[: length - 1] + "…"


def render_text(report: dict[str, Any]) -> str:
    is_open = report["mode"] == "open"
    is_premarket = report.get("analysis_type") == "premarket"
    is_intraday = report.get("analysis_type") == "intraday"
    label = "盘前分析" if is_premarket else "盘中分析" if is_intraday else "早盘分析" if is_open else "收盘复盘"
    report_day = dt.date.fromisoformat(report.get("report_date") or report["session_date"])
    source_day = dt.date.fromisoformat(report["session_date"])
    weekday = "一二三四五六日"[report_day.weekday()]
    lines = [
        f"📊【A股·{label}】",
        f"📅 {report_day.year}年{report_day.month}月{report_day.day}日 周{weekday}",
        "━━━━━━━━━━━━━━",
    ]
    if report.get("execution_note"):
        lines.extend(
            [
                "",
                "ℹ️【本次输出缘由】",
                f"• {report['execution_note']}",
                f"• 当前行情时点为 {report['as_of']}；本报告按{label}口径生成，不再沿用盘前预测口径。",
            ]
        )

    overnight = report.get("overnight_us")
    lines.extend(["", "一、隔夜美股复盘"])
    if overnight and overnight.get("items"):
        lines.append(f"【主要指数】（{overnight.get('as_of') or '--'}，{overnight.get('source') or '公开数据源'}）")
        for item in overnight["items"]:
            value_text = "--" if item.get("value") is None else f"{item['value']:,.2f}"
            lines.append(f"• {item['name']}：{value_text}（{sign(item.get('change_pct'))}）")
    else:
        lines.append("• 隔夜美股数据源暂不可用，本节不填入推测数据。")
    if report.get("market_features") and not is_premarket:
        lines.append("【市场特征】")
        lines.extend(f"• {feature}" for feature in report["market_features"])

    if is_premarket:
        outlook = report.get("premarket_outlook") or {}
        lines.extend(["", "二、盘前情景研判", "【已知信号】"])
        lines.extend(f"• {item}" for item in outlook.get("signals", []))
        lines.append("【情景与验证】")
        lines.extend(f"• {item}" for item in outlook.get("scenarios", []))

    lines.extend(
        [
            "",
            (f"三、上一交易日 A 股复盘（{source_day.isoformat()} 收盘）" if is_premarket else f"二、A股{label}"),
            "【主要指数收盘】" if is_premarket else "【主要指数】",
        ]
    )
    for item in report["indices"]:
        value_text = "--" if item["value"] is None else f"{item['value']:,.2f}"
        lines.append(f"• {item['name']}：{value_text}（{sign(item['change_pct'])}）")
    breadth = report["breadth"]
    lines.extend(
        [
            "【市场宽度】",
            f"• 上涨 {breadth['advancing']} / 下跌 {breadth['declining']} / 平盘 {breadth['unchanged']}，涨跌比 {(breadth['advance_decline_ratio'] or 0):.2f}",
            f"• 涨幅≥5% {breadth['up_5_pct_or_more']} 家，跌幅≤-5% {breadth['down_5_pct_or_more']} 家",
        ]
    )
    if report["turnover"]:
        turnover_label = "盘中累计成交额" if is_intraday else "成交额"
        lines.append(f"• 沪深 A 股{turnover_label}约 {report['turnover']['amount_trillion_cny']:.3f} 万亿元")

    sectors = report.get("sector_moves")
    if sectors:
        lines.extend(
            [
                ("🔥 上一交易日领涨板块：" if is_premarket else "🔥 领涨板块：") + "；".join(f"{item['name']} {sign(item.get('change_pct'))}" for item in sectors.get("leaders", [])),
                ("❄️ 上一交易日领跌板块：" if is_premarket else "❄️ 领跌板块：") + "；".join(f"{item['name']} {sign(item.get('change_pct'))}" for item in sectors.get("laggards", [])),
            ]
        )
    lines.extend(
        [
            ("📈 上一交易日个股涨幅靠前：" if is_premarket else "📈 个股涨幅靠前：") + "；".join(f"{item['name']} {sign(item['change_pct'])}" for item in report["leaders"]),
            ("📉 上一交易日个股跌幅靠前：" if is_premarket else "📉 个股跌幅靠前：") + "；".join(f"{item['name']} {sign(item['change_pct'])}" for item in report["laggards"]),
            "",
            "四、今日关注事件" if is_premarket else "三、今日关注事件",
        ]
    )
    events = report.get("today_events") or []
    lines.extend(
        [
            f"• {item.get('date', '')}{(' ' + item.get('time', '')) if item.get('time') else ''} "
            f"[{item['source']}] {short_text(item['title'], 52)}"
            for item in events
        ]
        or ["• 官方公开信息源暂未提取到有效事项。"]
    )
    lines.extend(["", "五、盘前关注候选（券商研报索引，非买入建议）" if is_premarket else "四、今日关注标的（券商研报索引）"])
    research = report.get("research_watch") or []
    if research:
        for index, item in enumerate(research, 1):
            pct = sign(item.get("change_pct"))
            organisations = "、".join(item.get("organisations") or [item.get("organisation", "")])
            lines.append(
                f"{index}. {item['name']}（{item['code']}，{pct}）— {organisations} / "
                f"{item.get('rating') or '未评级'} / {str(item.get('published_at') or '')[:10]}"
            )
            lines.append(f"   入选依据：{short_text(item.get('title'), 52)}；近 10 日收录 {item.get('report_count', 1)} 篇公开研报。")
    else:
        lines.append("• 近期公开券商研报数据暂不可用。")
    lines.extend(
        [
            f"说明：{report.get('research_watch_note', '')}",
            "",
            "数据源：" + " / ".join(report.get("source", {}).get("providers", [])),
        ]
    )
    unavailable = [item["provider"] for item in report.get("source_status", []) if item.get("status") != "ok"]
    if unavailable:
        lines.append("暂不可用模块：" + "、".join(unavailable))
    if is_premarket:
        lines.append("风险条件：" + "；".join((report.get("premarket_outlook") or {}).get("risks", [])))
    lines.extend(
        [
            (
                f"数据时点：A 股基准为 {report['as_of']}（上一交易日收盘）；报告日为 {report_day.isoformat()}，不等待当日开盘行情。"
                if is_premarket
                else f"数据时点：{report['as_of']}（{'当日行情' if report['data_status'] == 'current_session' else '最近可用行情'}）"
            ),
            report["disclaimer"],
        ]
    )
    return "\n".join(lines)


def telegram_movement(value: str) -> str:
    marker = "🔴" if value.startswith("+") else "🟢" if value.startswith("-") else "⚪"
    return f'{marker} <b>{html.escape(value)}</b>'


def telegram_stock_item(value: str) -> str:
    match = re.match(r"^(.*?)\s+([+-]\d+(?:\.\d+)?%|--)$", value.strip())
    if not match:
        return html.escape(value)
    name, movement = match.groups()
    return f'<b>{html.escape(name)}</b> {telegram_movement(movement)}'


def render_telegram_html(report: dict[str, Any]) -> str:
    rendered: list[str] = []
    for line in render_text(report).splitlines():
        if re.match(r"^[一二三四五六七八九十]+、", line):
            rendered.append(f"<b>{html.escape(line)}</b>")
            continue

        research = re.match(
            r"^(\d+\.)\s+([^（]+)(（[^，]+，)([+-]\d+(?:\.\d+)?%|--)(）.*)$",
            line,
        )
        if research:
            number, name, prefix, movement, suffix = research.groups()
            rendered.append(
                f'<b>{html.escape(number + " " + name)}</b>'
                f'{html.escape(prefix)}{telegram_movement(movement)}{html.escape(suffix)}'
            )
            continue

        if "个股涨幅靠前：" in line or "个股跌幅靠前：" in line:
            label, values = line.split("：", 1)
            items = "；".join(telegram_stock_item(item) for item in values.split("；") if item)
            rendered.append(f"<b>{html.escape(label)}：</b>{items}")
            continue

        rendered.append(html.escape(line))
    return "\n".join(rendered)


def movement_class(value: float | None) -> str:
    if value is None or abs(value) < 0.005:
        return "flat"
    return "up" if value > 0 else "down"


def html_number(value: float | None, digits: int = 2) -> str:
    return "--" if value is None else f"{value:,.{digits}f}"


def html_pct(value: float | None) -> str:
    return "--" if value is None else f"{value:+.2f}%"


def render_mover_rows(items: list[dict[str, Any]]) -> str:
    if not items:
        return '<tr><td colspan="3" class="empty">暂无数据</td></tr>'
    rows = []
    for index, item in enumerate(items, 1):
        pct = finite_number(item.get("change_pct"))
        rows.append(
            '<tr>'
            f'<td><strong><span class="rank">{index}.</span> {html.escape(str(item.get("name") or ""))}</strong><small>{html.escape(str(item.get("code") or ""))}</small></td>'
            f'<td>{html_number(finite_number(item.get("value")))}</td>'
            f'<td class="{movement_class(pct)}">{html_pct(pct)}</td>'
            '</tr>'
        )
    return "".join(rows)


def render_enrichment_html(report: dict[str, Any]) -> str:
    is_premarket = report.get("analysis_type") == "premarket"
    overnight = report.get("overnight_us") or {}
    us_cards = "".join(
        f'<article class="index-card {movement_class(finite_number(item.get("change_pct")))}">'
        f'<div class="index-name">{html.escape(str(item.get("name") or ""))}</div>'
        f'<div class="index-value">{html_number(finite_number(item.get("value")))}</div>'
        f'<div class="index-change">{html_pct(finite_number(item.get("change_pct")))}</div></article>'
        for item in overnight.get("items", [])
    ) or '<p class="empty">隔夜美股数据源暂不可用。</p>'
    outlook = report.get("premarket_outlook") or {}
    feature_items = (
        [*outlook.get("signals", []), *outlook.get("scenarios", [])]
        if is_premarket
        else report.get("market_features", [])
    )
    features = "".join(f'<li>{html.escape(str(item))}</li>' for item in feature_items)
    events = "".join(
        f'<li><a href="{html.escape(str(item.get("url") or "#"), quote=True)}" target="_blank" rel="noreferrer">'
        f'{html.escape(str(item.get("title") or ""))}</a><small>{html.escape(str(item.get("date") or ""))} '
        f'{html.escape(str(item.get("time") or ""))} · {html.escape(str(item.get("source") or ""))}</small></li>'
        for item in report.get("today_events", [])
    ) or '<li class="empty">官方公开信息源暂未提取到有效事项。</li>'
    research = "".join(
        '<article class="research-card">'
        f'<header><strong><span class="rank">{index}.</span> {html.escape(str(item.get("name") or ""))}</strong><span>{html.escape(str(item.get("code") or ""))}</span>'
        f'<b class="{movement_class(finite_number(item.get("change_pct")))}">{html_pct(finite_number(item.get("change_pct")))}</b></header>'
        f'<p>{html.escape(str(item.get("title") or ""))}</p>'
        f'<footer>{html.escape("、".join(item.get("organisations") or [str(item.get("organisation") or "")]))} · '
        f'{html.escape(str(item.get("rating") or "未评级"))} · '
        f'{html.escape(str(item.get("published_at") or "")[:10])} · 近 10 日 {int(item.get("report_count") or 1)} 篇</footer></article>'
        for index, item in enumerate(report.get("research_watch", []), 1)
    ) or '<p class="empty">近期公开券商研报数据暂不可用。</p>'
    sectors = report.get("sector_moves") or {}
    sector_html = ""
    if sectors:
        sector_html = (
            '<div class="sector-line up"><b>🔥 领涨板块</b> '
            + "；".join(f'{html.escape(item["name"])} {html_pct(finite_number(item.get("change_pct")))}' for item in sectors.get("leaders", []))
            + '</div><div class="sector-line down"><b>❄️ 领跌板块</b> '
            + "；".join(f'{html.escape(item["name"])} {html_pct(finite_number(item.get("change_pct")))}' for item in sectors.get("laggards", []))
            + "</div>"
        )
    return f'''
    <section class="section">
      <div class="section-title"><h2>隔夜美股复盘{'与盘前情景' if is_premarket else ''}</h2><span class="hint">{html.escape(str(overnight.get("source") or "数据源暂不可用"))} · {html.escape(str(overnight.get("as_of") or ""))}</span></div>
      <div class="indices us-indices">{us_cards}</div>
      <ul class="feature-list">{features}</ul>
    </section>
    <section class="section">
      <div class="section-title"><h2>行业板块</h2><span class="hint">公开板块行情</span></div>
      {sector_html or '<p class="empty">板块数据源暂不可用。</p>'}
    </section>
    <section class="section two-columns">
      <div><div class="section-title"><h2>今日关注事件</h2><span class="hint">官方公开信息</span></div><ul class="event-list">{events}</ul></div>
      <div><div class="section-title"><h2>{'盘前关注候选' if is_premarket else '今日关注标的'}（券商研报索引）</h2><span class="hint">非买入建议</span></div><div class="research-grid">{research}</div></div>
    </section>'''


def render_html(report: dict[str, Any]) -> str:
    is_open = report["mode"] == "open"
    is_premarket = report.get("analysis_type") == "premarket"
    is_intraday = report.get("analysis_type") == "intraday"
    mode_label = "每日盘前分析" if is_premarket else "盘中分析" if is_intraday else "每日开盘" if is_open else "每日收盘"
    status_label = "上一交易日收盘基准" if is_premarket else (
        "盘中实时快照" if is_intraday else "当日行情" if report["data_status"] == "current_session" else "最近交易日"
    )
    display_date = report.get("report_date") or report["session_date"]
    breadth = report["breadth"]
    total = max(1, breadth["advancing"] + breadth["declining"] + breadth["unchanged"])
    up_width = breadth["advancing"] / total * 100
    down_width = breadth["declining"] / total * 100
    flat_width = max(0.0, 100 - up_width - down_width)
    turnover = report.get("turnover")
    turnover_text = "--" if not turnover else f"{turnover['amount_trillion_cny']:.3f} 万亿元"

    index_cards = []
    for item in report["indices"]:
        pct = finite_number(item.get("change_pct"))
        index_cards.append(
            f'<article class="index-card {movement_class(pct)}">'
            f'<div class="index-name">{html.escape(str(item.get("name") or ""))}</div>'
            f'<div class="index-value">{html_number(finite_number(item.get("value")))}</div>'
            f'<div class="index-change">{html_pct(pct)}</div>'
            '</article>'
        )

    snapshot_note = (
        f'报告日 {html.escape(display_date)} · A 股基准为 {html.escape(report["session_date"])} 收盘'
        if is_premarket
        else f'开盘快照 {html.escape(report["snapshot_at"])} · 行情源截至 {html.escape(report["as_of"])}'
        if is_open
        else f'行情源截至 {html.escape(report["as_of"])}'
    )
    execution_note = (
        '<section class="section execution-note"><div class="section-title"><h2>本次输出缘由</h2>'
        '<span class="hint">自动切换分析阶段</span></div><p>'
        + html.escape(str(report.get("execution_note") or ""))
        + f'</p><p>当前行情时点为 {html.escape(report["as_of"])}；本报告按{mode_label}口径生成，不再沿用盘前预测口径。</p></section>'
        if report.get("execution_note")
        else ""
    )
    source_names = " / ".join(html.escape(str(name)) for name in report["source"].get("providers", []))

    return f'''<!doctype html>
<html lang="zh-CN">
<head>
  <meta charset="utf-8">
  <meta name="viewport" content="width=device-width,initial-scale=1">
  <title>A股{mode_label} · {html.escape(display_date)}</title>
  <style>
    :root{{--up:#d93025;--down:#078a55;--flat:#64748b;--ink:#12213a;--muted:#6b7890;--line:#e5eaf2;--paper:#fff;--bg:#f1f4f9}}
    *{{box-sizing:border-box}} body{{margin:0;background:var(--bg);color:var(--ink);font-family:"Microsoft YaHei","PingFang SC",system-ui,sans-serif}}
    .page{{width:min(1180px,calc(100% - 32px));margin:28px auto 48px}}
    .hero{{position:relative;overflow:hidden;padding:34px 38px;border-radius:24px;background:linear-gradient(135deg,#102544 0%,#173c67 62%,#1a5777 100%);color:#fff;box-shadow:0 18px 45px rgba(20,43,76,.2)}}
    .hero:after{{content:"";position:absolute;width:330px;height:330px;border:1px solid rgba(255,255,255,.12);border-radius:50%;right:-115px;top:-150px;box-shadow:0 0 0 55px rgba(255,255,255,.035)}}
    .eyebrow{{font-size:13px;letter-spacing:.18em;color:#9fd7ed}} h1{{margin:9px 0 8px;font-size:clamp(28px,5vw,48px);letter-spacing:-.03em}}
    .hero-meta{{display:flex;gap:10px;flex-wrap:wrap;color:#d8e8f3;font-size:14px}} .badge{{padding:5px 10px;border:1px solid rgba(255,255,255,.22);border-radius:999px;background:rgba(255,255,255,.08)}}
    .section{{margin-top:20px;padding:25px;border:1px solid var(--line);border-radius:20px;background:var(--paper);box-shadow:0 8px 25px rgba(24,42,69,.055)}}
    .section-title{{display:flex;align-items:end;justify-content:space-between;gap:12px;margin-bottom:18px}} h2{{margin:0;font-size:20px}} .hint{{color:var(--muted);font-size:13px}}
    .indices{{display:grid;grid-template-columns:repeat(5,minmax(0,1fr));gap:12px}} .index-card{{padding:17px;border-radius:15px;background:#f8fafc;border:1px solid #edf1f6}}
    .index-name{{font-size:13px;color:var(--muted)}} .index-value{{margin-top:8px;font-size:23px;font-weight:750;letter-spacing:-.025em}} .index-change{{margin-top:4px;font-weight:700}}
    .up .index-change,.up{{color:var(--up)}} .down .index-change,.down{{color:var(--down)}} .flat .index-change,.flat{{color:var(--flat)}}
    .metrics{{display:grid;grid-template-columns:repeat(4,1fr);gap:12px}} .metric{{padding:18px;border-radius:15px;background:#f8fafc}} .metric-label{{font-size:13px;color:var(--muted)}} .metric-value{{margin-top:7px;font-size:24px;font-weight:760}}
    .breadth{{display:flex;height:11px;margin-top:18px;border-radius:999px;overflow:hidden;background:#edf1f5}} .breadth span{{display:block}} .breadth-up{{background:var(--up)}} .breadth-flat{{background:#a5afbd}} .breadth-down{{background:var(--down)}}
    .breadth-note{{display:flex;gap:20px;margin-top:10px;color:var(--muted);font-size:12px}}
    .tables{{display:grid;grid-template-columns:1fr 1fr;gap:16px}} .table-card{{overflow:hidden;border:1px solid var(--line);border-radius:16px}} .table-head{{padding:15px 17px;background:#f8fafc;font-weight:750}}
    table{{width:100%;border-collapse:collapse}} th,td{{padding:13px 16px;text-align:right;border-top:1px solid var(--line);font-size:14px}} th:first-child,td:first-child{{text-align:left}} th{{color:var(--muted);font-size:12px;font-weight:600}} td small{{display:block;margin-top:2px;color:#9aa4b3;font-weight:400}}
    .empty{{text-align:center!important;color:var(--muted)}} footer{{padding:20px 4px;color:var(--muted);font-size:12px;line-height:1.7}}
    .us-indices{{grid-template-columns:repeat(4,minmax(0,1fr))}} .feature-list,.event-list{{margin:18px 0 0;padding-left:22px;line-height:1.85;color:#40506a}}
    .event-list a{{color:#176da9;text-decoration:none}} .event-list small{{display:block;color:var(--muted)}} .sector-line{{padding:12px 0;line-height:1.8}}
    .two-columns{{display:grid;grid-template-columns:1fr 1fr;gap:28px}} .research-grid{{display:grid;gap:10px}} .research-card{{padding:14px;border:1px solid var(--line);border-radius:12px;background:#f8fafc}}
    .research-card header{{display:flex;align-items:center;gap:8px}} .research-card header span{{color:var(--muted);font-size:12px}} .research-card header .rank{{color:inherit;font-size:inherit;font-weight:800}} .research-card header b{{margin-left:auto}} .research-card p{{margin:9px 0;color:#34445d;line-height:1.55}} .research-card footer{{padding:0;font-size:12px}}
    .rank{{font-weight:800}}
    .execution-note{{border-color:#9fc9e8;background:#f2f9ff}} .execution-note p{{margin:8px 0 0;line-height:1.75;color:#35536d}}
    @media(max-width:900px){{.indices{{grid-template-columns:repeat(2,1fr)}}.metrics{{grid-template-columns:repeat(2,1fr)}}.two-columns{{grid-template-columns:1fr}}}}
    @media(max-width:640px){{.page{{width:min(100% - 20px,1180px);margin-top:10px}}.hero{{padding:26px 22px;border-radius:18px}}.section{{padding:18px;border-radius:16px}}.indices,.tables{{grid-template-columns:1fr}}.metrics{{grid-template-columns:1fr 1fr}}}}
  </style>
</head>
<body>
  <main class="page">
    <header class="hero">
      <div class="eyebrow">A-SHARE MARKET BRIEF</div>
      <h1>A股{mode_label}</h1>
      <div class="hero-meta"><span class="badge">{html.escape(display_date)}</span><span class="badge">{status_label}</span><span>{snapshot_note}</span></div>
    </header>
    {execution_note}
    <section class="section">
      <div class="section-title"><h2>{'上一交易日主要指数' if is_premarket else '主要指数'}</h2><span class="hint">红涨绿跌</span></div>
      <div class="indices">{''.join(index_cards)}</div>
    </section>
    <section class="section">
      <div class="section-title"><h2>{'上一交易日市场宽度' if is_premarket else '市场宽度'}</h2><span class="hint">统计 {breadth['symbols_counted']:,} 只有效样本</span></div>
      <div class="metrics">
        <div class="metric"><div class="metric-label">上涨家数</div><div class="metric-value up">{breadth['advancing']:,}</div></div>
        <div class="metric"><div class="metric-label">下跌家数</div><div class="metric-value down">{breadth['declining']:,}</div></div>
        <div class="metric"><div class="metric-label">涨跌比</div><div class="metric-value">{html_number(finite_number(breadth['advance_decline_ratio']))}</div></div>
        <div class="metric"><div class="metric-label">成交额</div><div class="metric-value">{turnover_text}</div></div>
      </div>
      <div class="breadth" aria-label="市场涨跌分布"><span class="breadth-up" style="width:{up_width:.2f}%"></span><span class="breadth-flat" style="width:{flat_width:.2f}%"></span><span class="breadth-down" style="width:{down_width:.2f}%"></span></div>
      <div class="breadth-note"><span>上涨 {breadth['advancing']:,}</span><span>平盘 {breadth['unchanged']:,}</span><span>下跌 {breadth['declining']:,}</span></div>
    </section>
    <section class="section">
      <div class="section-title"><h2>{'上一交易日涨跌排行' if is_premarket else '涨跌排行'}</h2><span class="hint">{'按盘中涨跌幅排序' if is_intraday else '按收盘涨跌幅排序'}</span></div>
      <div class="tables">
        <div class="table-card"><div class="table-head up">领涨</div><table><thead><tr><th>股票</th><th>价格</th><th>涨跌幅</th></tr></thead><tbody>{render_mover_rows(report['leaders'])}</tbody></table></div>
        <div class="table-card"><div class="table-head down">领跌</div><table><thead><tr><th>股票</th><th>价格</th><th>涨跌幅</th></tr></thead><tbody>{render_mover_rows(report['laggards'])}</tbody></table></div>
      </div>
    </section>
    {render_enrichment_html(report)}
    <footer>数据源：{source_names or '公开行情接口'}。{html.escape(report['disclaimer'])}<br>生成时间：{html.escape(report['generated_at'])}</footer>
  </main>
</body>
</html>'''


def emit_error(error: ReportError) -> int:
    print(json.dumps({"ok": False, "error": {"code": error.code, "message": str(error)}}, ensure_ascii=False))
    return error.exit_code


def main() -> int:
    args = parse_args()
    try:
        report_date = dt.date.fromisoformat(args.premarket_date) if args.premarket_date else None
        effective_mode = args.mode
        execution_note: str | None = None
        calendar_status: dict[str, str] | None = None
        if report_date and report_date.weekday() >= 5:
            raise ReportError("non_trading_weekday", f"盘前报告日 {report_date} 为周末", 3)
        if report_date:
            try:
                holidays = fetch_szse_holidays(report_date.year, args.timeout, args.proxy)
                calendar_status = {"provider": "szse_calendar", "status": "ok", "detail": ""}
            except ReportError as calendar_error:
                holidays = set()
                calendar_status = {
                    "provider": "szse_calendar",
                    "status": "unavailable",
                    "detail": str(calendar_error),
                }
            if report_date in holidays:
                raise ReportError("market_holiday", f"盘前报告日 {report_date} 在深交所休市安排内", 3)

        indices, stocks = fetch_market(args.timeout, args.proxy, args.cache_ttl, args.refresh)
        market_as_of = max(row["quote_time"] for row in indices)
        session_date = market_as_of.date()
        if report_date and session_date >= report_date:
            if args.intraday_if_open and session_date == report_date:
                effective_mode = "intraday" if market_as_of.time() < dt.time(15, 0) else "close"
                actual_label = "盘中分析" if effective_mode == "intraday" else "当日收盘复盘"
                execution_note = (
                    f"原任务请求 {report_date} 盘前分析，但行情源已产生当日 "
                    f"{market_as_of.strftime('%H:%M')} 行情，盘前窗口已结束，因此自动改为{actual_label}。"
                )
            else:
                raise ReportError(
                    "premarket_window_closed",
                    f"{report_date} 已产生盘中行情，无法再把当前快照冒充盘前数据；请在开盘前执行",
                    3,
                )
        if report_date and effective_mode == "open" and market_as_of.time() < dt.time(14, 55):
            raise ReportError(
                "incomplete_previous_session",
                f"行情基准日 {session_date} 尚未收盘，暂不能生成下一交易日盘前分析",
                3,
            )
        enrichment_date = report_date or session_date
        enrichments = fetch_enrichments(args.timeout, args.proxy, enrichment_date, args.top)
        if calendar_status:
            enrichments.setdefault("source_status", []).append(calendar_status)
        report = build_report(
            effective_mode,
            indices,
            stocks,
            args.top,
            args.research_top,
            enrichments,
            report_date,
            execution_note,
        )
        if args.date and report["session_date"] != args.date:
            raise ReportError(
                "session_date_mismatch",
                f"期望交易日 {args.date}，行情源最新交易日为 {report['session_date']}",
                3,
            )
        if args.format == "text":
            rendered = render_text(report)
        elif args.format == "html":
            rendered = render_html(report)
        else:
            report["rendered_text"] = render_text(report)
            report["rendered_telegram_html"] = render_telegram_html(report)
            report["rendered_html"] = render_html(report)
            separators = None if args.pretty else (",", ":")
            rendered = json.dumps(report, ensure_ascii=False, indent=2 if args.pretty else None, separators=separators)
        if args.output:
            output_path = Path(args.output).expanduser().resolve()
            output_path.parent.mkdir(parents=True, exist_ok=True)
            output_path.write_text(rendered, encoding="utf-8")
            print(str(output_path))
        else:
            print(rendered)
        return 0
    except ReportError as error:
        return emit_error(error)


if __name__ == "__main__":
    sys.exit(main())
