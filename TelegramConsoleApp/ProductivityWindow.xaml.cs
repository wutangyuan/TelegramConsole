using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Input;

namespace TelegramConsoleApp;

public partial class ProductivityWindow : Window
{
    private readonly ITelegramService _telegram;
    private IReadOnlyList<DialogItem> _dialogs;
    private readonly AccountProfile _account;
    private readonly ISettingsStore _store;
    private readonly AppSettings _settings;
    private readonly IAppLogger _logger;
    private Guid? _editingRuleId;
    private Guid? _editingForwardFilterId;
    private List<ForwardedSenderEntryRow> _allowEntries = [];
    private List<ForwardedSenderEntryRow> _excludeEntries = [];

    public ProductivityWindow(
        ITelegramService telegram,
        IReadOnlyList<DialogItem> dialogs,
        AccountProfile account,
        ISettingsStore store,
        AppSettings settings,
        IAppLogger logger)
    {
        InitializeComponent();
        _telegram = telegram;
        _dialogs = dialogs;
        _account = account;
        _store = store;
        _settings = settings;
        _logger = logger;

        BindDialogs(dialogs, selectFirstWhenEmpty: true);
        RuleTriggerBox.ItemsSource = Enum.GetValues<AutomationTrigger>()
            .Select(x => new EnumOption<AutomationTrigger>(x, LocalizationManager.Get("AutomationTrigger" + x))).ToArray();
        RuleTriggerBox.SelectedIndex = 0;
        RuleActionBox.ItemsSource = Enum.GetValues<AutomationAction>()
            .Select(x => new EnumOption<AutomationAction>(x, LocalizationManager.Get("AutomationAction" + x))).ToArray();
        RuleActionBox.SelectedIndex = 2;
        ServerScheduleDatePicker.SelectedDate = DateTime.Today.AddDays(1);
        RenderRules();
        InitializeForwardedFilterUi();
    }

    private void BindDialogs(IReadOnlyList<DialogItem> dialogs, bool selectFirstWhenEmpty)
    {
        var selectedSearch = (SearchScopeBox.SelectedItem as SearchScope)?.Dialog;
        var selectedSchedule = ServerScheduleDialogBox.SelectedItem as DialogItem;
        var selectedDraft = DraftDialogBox.SelectedItem as DialogItem;
        var selectedForward = ForwardTargetBox.SelectedItem as DialogItem;
        var selectedRuleTarget = RuleTargetBox.SelectedItem as DialogItem;
        var selectedRuleChat = (RuleChatBox.SelectedItem as SearchScope)?.Dialog;
        var selectedForwardChat = (ForwardFilterChatBox.SelectedItem as SearchScope)?.Dialog;
        _dialogs = dialogs;
        var scopes = new[] { new SearchScope(LocalizationManager.Get("AllDialogs"), null) }
            .Concat(dialogs.Select(x => new SearchScope(x.DisplayName, x))).ToArray();
        SearchScopeBox.ItemsSource = scopes;
        ServerScheduleDialogBox.ItemsSource = dialogs;
        DraftDialogBox.ItemsSource = dialogs;
        FolderDialogsList.ItemsSource = dialogs;
        ForwardTargetBox.ItemsSource = dialogs;
        RuleTargetBox.ItemsSource = dialogs;
        RuleChatBox.ItemsSource = scopes;
        ForwardFilterChatBox.ItemsSource = scopes;
        RestoreSelection(SearchScopeBox, scopes, selectedSearch, selectFirstWhenEmpty);
        RestoreSelection(ServerScheduleDialogBox, dialogs, selectedSchedule, selectFirstWhenEmpty);
        RestoreSelection(DraftDialogBox, dialogs, selectedDraft, selectFirstWhenEmpty);
        RestoreSelection(ForwardTargetBox, dialogs, selectedForward, selectFirstWhenEmpty);
        RestoreSelection(RuleTargetBox, dialogs, selectedRuleTarget, selectFirstWhenEmpty);
        RestoreSelection(RuleChatBox, scopes, selectedRuleChat, selectFirstWhenEmpty);
        RestoreSelection(ForwardFilterChatBox, scopes, selectedForwardChat, selectFirstWhenEmpty);
    }

    private static void RestoreSelection(System.Windows.Controls.Primitives.Selector selector, IEnumerable<DialogItem> items, DialogItem? selected, bool selectFirstWhenEmpty)
    {
        selector.SelectedItem = selected is null ? null : items.FirstOrDefault(x => x.Id == selected.Id && x.Kind == selected.Kind);
        if (selector.SelectedItem is null && selectFirstWhenEmpty && selector.Items.Count > 0) selector.SelectedIndex = 0;
    }

    private static void RestoreSelection(System.Windows.Controls.Primitives.Selector selector, IEnumerable<SearchScope> scopes, DialogItem? selected, bool selectFirstWhenEmpty)
    {
        selector.SelectedItem = scopes.FirstOrDefault(x => selected is null ? x.Dialog is null : x.Dialog?.Id == selected.Id && x.Dialog.Kind == selected.Kind);
        if (selector.SelectedItem is null && selectFirstWhenEmpty && selector.Items.Count > 0) selector.SelectedIndex = 0;
    }

    private async void RefreshDialogs_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialogs = await _telegram.RefreshDialogsAsync();
        BindDialogs(dialogs, selectFirstWhenEmpty: false);
        ProductivityStatusText.Text = $"已从 Telegram 刷新 {dialogs.Count} 个会话";
    });

    private async void Search_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var query = SearchTextBox.Text.Trim();
        if (query.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("SearchHint"));
        var dialog = (SearchScopeBox.SelectedItem as SearchScope)?.Dialog;
        var topicId = (TopicBox.SelectedItem as ForumTopicItem)?.Id;
        var results = await _telegram.SearchMessagesAsync(query, dialog);
        if (topicId is int id) results = results.Where(x => x.TopicId == id).ToArray();
        SearchResultList.ItemsSource = results.Select(x => new SearchRow(
            x.ChatId, x.ChatKind, x.ChatTitle, x.MessageId, x.Time.ToString("yyyy-MM-dd HH:mm:ss"),
            x.Sender, x.Text, x.IsOutgoing, x.TopicId, x.TopicId?.ToString() ?? "-", x.Source)).ToArray();
    });

    private async void LoadTopics_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = (SearchScopeBox.SelectedItem as SearchScope)?.Dialog
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectSpecificChat"));
        if (!dialog.IsForum) throw new InvalidOperationException(LocalizationManager.Get("ChatIsNotForum"));
        TopicBox.ItemsSource = await _telegram.LoadForumTopicsAsync(dialog);
        if (TopicBox.Items.Count > 0) TopicBox.SelectedIndex = 0;
    });

    private void SearchScopeBox_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (LoadTopicsButton is null || TopicBox is null) return;
        var isForum = (SearchScopeBox.SelectedItem as SearchScope)?.Dialog?.IsForum == true;
        LoadTopicsButton.IsEnabled = isForum;
        TopicBox.IsEnabled = isForum;
        if (!isForum) TopicBox.ItemsSource = null;
    }

    private async void Reply_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var row = SelectedMessage();
        await _telegram.SendReplyAsync(DialogOf(row), row.MessageId, RequiredOperationText());
    });

    private async void QuoteReply_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var row = SelectedMessage();
        await _telegram.SendReplyAsync(DialogOf(row), row.MessageId, RequiredOperationText(), row.Text);
    });

    private async void EditMessage_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var row = SelectedMessage();
        if (!row.IsOutgoing) throw new InvalidOperationException(LocalizationManager.Get("EditOwnOnly"));
        await _telegram.EditMessageAsync(DialogOf(row), row.MessageId, RequiredOperationText());
    });

    private async void DeleteMessage_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var rows = SearchResultList.SelectedItems.Cast<SearchRow>().ToArray();
        if (rows.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("SelectMessage"));
        if (System.Windows.MessageBox.Show(LocalizationManager.Format("ConfirmDeleteMessages", rows.Length),
                LocalizationManager.Get("ConfirmTitle"), MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        foreach (var group in rows.GroupBy(x => (x.ChatId, x.ChatKind, x.ChatTitle)))
            await _telegram.DeleteMessagesAsync(
                new DialogItem(group.Key.ChatTitle, group.Key.ChatId, group.Key.ChatKind, group.Key.ChatKind != "User"),
                group.Select(x => x.MessageId).ToArray());
        SearchResultList.ItemsSource = null;
    });

    private async void ForwardMessage_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var rows = SearchResultList.SelectedItems.Cast<SearchRow>().ToArray();
        if (rows.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("SelectMessage"));
        var target = ForwardTargetBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectForwardTarget"));
        foreach (var group in rows.GroupBy(x => (x.ChatId, x.ChatKind, x.ChatTitle)))
            await _telegram.ForwardMessagesAsync(
                new DialogItem(group.Key.ChatTitle, group.Key.ChatId, group.Key.ChatKind, group.Key.ChatKind != "User"),
                group.Select(x => x.MessageId).ToArray(), target);
    });

    private async void CopyLink_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var row = SelectedMessage();
            var link = _telegram.GetMessageLink(DialogOf(row), row.MessageId);
            if (link.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("NoPublicMessageLink"));
            if (!await ClipboardHelper.TrySetTextAsync(link))
                throw new InvalidOperationException("复制失败，请稍后重试");
        }
        catch (Exception ex) { ShowError(UserMessageFormatter.From(ex)); }
    }

    private async void CreateServerSchedule_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = ServerScheduleDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        if (ServerScheduleDatePicker.SelectedDate is not DateTime date ||
            !TimeSpan.TryParseExact(ServerScheduleTimeBox.Text.Trim(), @"hh\:mm", CultureInfo.InvariantCulture, out var time))
            throw new InvalidOperationException(LocalizationManager.Get("InvalidDateTime"));
        var text = ServerScheduleTextBox.Text.Trim();
        if (text.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("MessageRequired"));
        await _telegram.ScheduleServerMessageAsync(dialog, text, date.Date + time);
        await RefreshServerSchedulesAsync();
    });

    private async void RefreshServerSchedules_Click(object sender, RoutedEventArgs e) =>
        await RunAsync(RefreshServerSchedulesAsync);

    private async Task RefreshServerSchedulesAsync()
    {
        var dialog = ServerScheduleDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        var items = await _telegram.LoadServerScheduledMessagesAsync(dialog);
        ServerScheduleList.ItemsSource = items.Select(x => new ServerScheduleRow(
            x.ChatId, x.ChatKind, x.ChatTitle, x.MessageId, x.SendAt.ToString("yyyy-MM-dd HH:mm:ss"), x.Text)).ToArray();
    }

    private async void DeleteServerSchedules_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var selected = ServerScheduleList.SelectedItems.Cast<ServerScheduleRow>().ToArray();
        if (selected.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("SelectServerSchedule"));
        var dialog = ServerScheduleDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        await _telegram.DeleteServerScheduledMessagesAsync(dialog, selected.Select(x => x.MessageId).ToArray());
        await RefreshServerSchedulesAsync();
    });

    private void SaveRule_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = RuleNameBox.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("RuleNameRequired"));
            var trigger = ((EnumOption<AutomationTrigger>)RuleTriggerBox.SelectedItem).Value;
            var pattern = RulePatternBox.Text.Trim();
            var scope = RuleChatBox.SelectedItem as SearchScope;
            if (trigger == AutomationTrigger.Chat && scope?.Dialog is null)
                throw new InvalidOperationException(LocalizationManager.Get("SpecificChatRuleRequired"));
            if (trigger is not AutomationTrigger.Mention and not AutomationTrigger.Chat && pattern.Length == 0)
                throw new InvalidOperationException(LocalizationManager.Get("RulePatternRequired"));
            if (trigger == AutomationTrigger.RegularExpression)
                _ = System.Text.RegularExpressions.Regex.Match("", pattern, System.Text.RegularExpressions.RegexOptions.None,
                    TimeSpan.FromMilliseconds(500));
            var action = ((EnumOption<AutomationAction>)RuleActionBox.SelectedItem).Value;
            var target = RuleTargetBox.SelectedItem as DialogItem;
            if (action == AutomationAction.Telegram && target is null)
                throw new InvalidOperationException(LocalizationManager.Get("SelectNotificationTarget"));
            if (action == AutomationAction.Email && string.IsNullOrWhiteSpace(RuleEmailBox.Text))
                throw new InvalidOperationException(LocalizationManager.Get("EmailRequired"));
            var rule = _editingRuleId is Guid id
                ? _account.AutomationRules.First(x => x.Id == id)
                : new AutomationRule();
            rule.Name = name;
            rule.Trigger = trigger;
            rule.Pattern = pattern;
            rule.ChatId = scope?.Dialog?.Id;
            rule.Action = action;
            rule.TargetPeerId = target?.Id;
            rule.TargetPeerKind = target?.Kind ?? "";
            rule.TargetPeerTitle = target?.Name ?? "";
            rule.EmailRecipient = RuleEmailBox.Text.Trim();
            rule.MessageTemplate = RuleTemplateBox.Text.Trim();
            if (_editingRuleId is null) _account.AutomationRules.Add(rule);
            _editingRuleId = null;
            SaveRules();
            ClearRuleEditor();
        }
        catch (Exception ex) { ShowError(UserMessageFormatter.From(ex)); }
    }

    private void LoadRule_Click(object sender, RoutedEventArgs e)
    {
        if (RuleList.SelectedItem is not RuleRow row) { ShowError(LocalizationManager.Get("SelectRule")); return; }
        var rule = _account.AutomationRules.First(x => x.Id == row.Id);
        _editingRuleId = rule.Id;
        RuleNameBox.Text = rule.Name;
        RuleTriggerBox.SelectedItem = RuleTriggerBox.Items.Cast<EnumOption<AutomationTrigger>>()
            .First(x => x.Value == rule.Trigger);
        RulePatternBox.Text = rule.Pattern;
        RuleChatBox.SelectedItem = RuleChatBox.Items.Cast<SearchScope>().FirstOrDefault(x => x.Dialog?.Id == rule.ChatId) ?? RuleChatBox.Items[0];
        RuleActionBox.SelectedItem = RuleActionBox.Items.Cast<EnumOption<AutomationAction>>()
            .First(x => x.Value == rule.Action);
        RuleTargetBox.SelectedItem = _dialogs.FirstOrDefault(x => x.Id == rule.TargetPeerId && x.Kind == rule.TargetPeerKind);
        RuleEmailBox.Text = rule.EmailRecipient;
        RuleTemplateBox.Text = rule.MessageTemplate;
    }

    private void DeleteRule_Click(object sender, RoutedEventArgs e)
    {
        var ids = RuleList.SelectedItems.Cast<RuleRow>().Select(x => x.Id).ToHashSet();
        if (ids.Count == 0) { ShowError(LocalizationManager.Get("SelectRule")); return; }
        _account.AutomationRules.RemoveAll(x => ids.Contains(x.Id));
        SaveRules();
    }

    private void ToggleRule_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (RuleList.SelectedItem is not RuleRow row) return;
        var rule = _account.AutomationRules.First(x => x.Id == row.Id);
        rule.Enabled = !rule.Enabled;
        SaveRules();
    }

    private void SaveRules()
    {
        _store.SaveAccount(_account);
        _telegram.ConfigureAutomationRules(_account.AutomationRules);
        RenderRules();
    }

    private void RenderRules() => RuleList.ItemsSource = _account.AutomationRules.Select(x => new RuleRow(
        x.Id, x.Enabled ? LocalizationManager.Get("Enabled") : LocalizationManager.Get("Disabled"),
        x.Name, LocalizationManager.Get("AutomationTrigger" + x.Trigger), x.Pattern,
        LocalizationManager.Get("AutomationAction" + x.Action), x.MessageTemplate)).ToArray();

    private void ClearRuleEditor()
    {
        RuleNameBox.Clear(); RulePatternBox.Clear(); RuleEmailBox.Clear();
    }

    private async void SaveDraft_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = DraftDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        await _telegram.SaveCloudDraftAsync(dialog, DraftTextBox.Text);
        SetStatus(LocalizationManager.Format("CloudDraftSaved", dialog.Name));
    });

    private async void LoadDraft_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = DraftDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        var draft = await _telegram.LoadCloudDraftAsync(dialog);
        DraftTextBox.Text = draft;
        SetStatus(string.IsNullOrEmpty(draft)
            ? LocalizationManager.Format("CloudDraftEmpty", dialog.Name)
            : LocalizationManager.Format("CloudDraftLoaded", dialog.Name, draft.Length));
        DraftTextBox.Focus();
        DraftTextBox.CaretIndex = DraftTextBox.Text.Length;
    });

    private async void ClearDraft_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialog = DraftDialogBox.SelectedItem as DialogItem
                     ?? throw new InvalidOperationException(LocalizationManager.Get("SelectTargetChat"));
        await _telegram.SaveCloudDraftAsync(dialog, "");
        DraftTextBox.Clear();
        SetStatus(LocalizationManager.Format("CloudDraftCleared", dialog.Name));
    });

    private async void CreateFolder_Click(object sender, RoutedEventArgs e) => await RunAsync(async () =>
    {
        var dialogs = FolderDialogsList.SelectedItems.Cast<DialogItem>().ToArray();
        await _telegram.CreateDialogFolderAsync(FolderNameBox.Text.Trim(), dialogs);
        await RefreshFoldersAsync();
    });

    private async void RefreshFolders_Click(object sender, RoutedEventArgs e) => await RunAsync(RefreshFoldersAsync);

    private async Task RefreshFoldersAsync() => FolderList.ItemsSource = await _telegram.LoadDialogFoldersAsync();

    private void SetStatus(string message) => ProductivityStatusText.Text = message;

    private void OpenGuide_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var path = Path.Combine(AppContext.BaseDirectory, "docs", "EFFICIENCY_TOOLS.md");
            if (!File.Exists(path)) throw new FileNotFoundException(LocalizationManager.Get("GuideNotFound"), path);
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) { ShowError(UserMessageFormatter.From(ex)); }
    }

    private SearchRow SelectedMessage() => SearchResultList.SelectedItem as SearchRow
        ?? throw new InvalidOperationException(LocalizationManager.Get("SelectMessage"));

    private static DialogItem DialogOf(SearchRow row) =>
        new(row.ChatTitle, row.ChatId, row.ChatKind, row.ChatKind != "User");

    private string RequiredOperationText()
    {
        var text = OperationTextBox.Text.Trim();
        return text.Length == 0 ? throw new InvalidOperationException(LocalizationManager.Get("MessageRequired")) : text;
    }

    private async Task RunAsync(Func<Task> action)
    {
        try { await action(); }
        catch (Exception ex)
        {
            if (ex is not InvalidOperationException)
                _logger.Error("Productivity", "效率工具操作失败", ex);
            ShowError(UserMessageFormatter.From(ex));
        }
    }

    private void InitializeForwardedFilterUi()
    {
        RefreshKnownUsers();
        ClearForwardedFilterEditor();
        RenderForwardedFilters();
    }

    private void ForwardedListEnabled_Changed(object sender, RoutedEventArgs e) => UpdateForwardedFilterHelp();

    private void UpdateForwardedFilterHelp()
    {
        var allow = AllowListEnabledBox.IsChecked == true;
        var exclude = ExcludeListEnabledBox.IsChecked == true;
        var key = !allow && !exclude ? "ForwardedHelpNone"
            : allow && !exclude ? "ForwardedHelpAllowOnly"
            : !allow && exclude ? "ForwardedHelpExcludeOnly"
            : "ForwardedHelpBoth";
        ForwardedFilterHelpText.Text = LocalizationManager.Get(key);
    }

    private void RefreshKnownUsers()
    {
        IReadOnlyList<TelegramUserOption> users = [];
        try { users = _telegram.GetKnownUsers(); }
        catch (Exception ex) { _logger.Warning("Productivity", "读取已知用户失败", ex); }
        AllowUserBox.ItemsSource = users;
        ExcludeUserBox.ItemsSource = users;
    }

    private void ClearForwardedFilterEditor()
    {
        _editingForwardFilterId = null;
        ForwardFilterNameBox.Clear();
        ForwardFilterEnabledBox.IsChecked = true;
        ForwardFilterChatBox.SelectedIndex = 0;
        AllowListEnabledBox.IsChecked = false;
        ExcludeListEnabledBox.IsChecked = false;
        AllowManualBox.Clear();
        ExcludeManualBox.Clear();
        _allowEntries = [];
        _excludeEntries = [];
        AllowEntriesList.ItemsSource = _allowEntries;
        ExcludeEntriesList.ItemsSource = _excludeEntries;
        UpdateForwardedFilterHelp();
    }

    private void RenderForwardedFilters() => ForwardedFilterList.ItemsSource = _account.ForwardedSenderFilters
        .Select(x => new ForwardedFilterRow(
            x.Id,
            x.Enabled ? LocalizationManager.Get("Enabled") : LocalizationManager.Get("Disabled"),
            x.Name,
            string.IsNullOrWhiteSpace(x.ChatTitle) ? LocalizationManager.Get("AllDialogs") : x.ChatTitle,
            FormatForwardedList(x.AllowList),
            FormatForwardedList(x.ExcludeList)))
        .ToArray();

    private static string FormatForwardedList(ForwardedSenderList? list)
    {
        if (list is null || !list.Enabled || list.Senders.Count == 0)
            return LocalizationManager.Get("Disabled");
        return string.Join("、", list.Senders.Select(x =>
            x.UserId != 0 ? $"{x.Text} ({x.UserId})" : x.Text));
    }

    private void AddAllowUser_Click(object sender, RoutedEventArgs e) =>
        AddPickedForwardedUser(AllowUserBox, _allowEntries, AllowEntriesList);

    private void AddExcludeUser_Click(object sender, RoutedEventArgs e) =>
        AddPickedForwardedUser(ExcludeUserBox, _excludeEntries, ExcludeEntriesList);

    private void AddAllowManual_Click(object sender, RoutedEventArgs e) =>
        AddManualForwardedUser(AllowManualBox, _allowEntries, AllowEntriesList);

    private void AddExcludeManual_Click(object sender, RoutedEventArgs e) =>
        AddManualForwardedUser(ExcludeManualBox, _excludeEntries, ExcludeEntriesList);

    private void RemoveAllowEntry_Click(object sender, RoutedEventArgs e) =>
        RemoveForwardedEntries(_allowEntries, AllowEntriesList);

    private void RemoveExcludeEntry_Click(object sender, RoutedEventArgs e) =>
        RemoveForwardedEntries(_excludeEntries, ExcludeEntriesList);

    private static void AddPickedForwardedUser(
        System.Windows.Controls.ComboBox picker,
        List<ForwardedSenderEntryRow> entries,
        System.Windows.Controls.ListBox list)
    {
        if (picker.SelectedItem is not TelegramUserOption user)
        {
            ShowError(LocalizationManager.Get("SelectUser"));
            return;
        }
        entries.Add(new ForwardedSenderEntryRow(new ForwardedSenderEntry
        {
            UserId = user.Id,
            Text = user.DisplayName
        }));
        list.ItemsSource = entries.ToArray();
    }

    private static void AddManualForwardedUser(
        System.Windows.Controls.TextBox input,
        List<ForwardedSenderEntryRow> entries,
        System.Windows.Controls.ListBox list)
    {
        var text = input.Text.Trim();
        if (text.Length == 0)
        {
            ShowError(LocalizationManager.Get("ManualEntryRequired"));
            return;
        }
        var userId = long.TryParse(text, out var parsed) && parsed > 0 ? parsed : 0;
        entries.Add(new ForwardedSenderEntryRow(new ForwardedSenderEntry
        {
            UserId = userId,
            Text = userId != 0 ? parsed.ToString() : text
        }));
        input.Clear();
        list.ItemsSource = entries.ToArray();
    }

    private static void RemoveForwardedEntries(
        List<ForwardedSenderEntryRow> entries,
        System.Windows.Controls.ListBox list)
    {
        foreach (var row in list.SelectedItems.Cast<ForwardedSenderEntryRow>().ToArray()) entries.Remove(row);
        list.ItemsSource = entries.ToArray();
    }

    private void SaveForwardedFilter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var name = ForwardFilterNameBox.Text.Trim();
            if (name.Length == 0) throw new InvalidOperationException(LocalizationManager.Get("RuleNameRequired"));
            var scope = ForwardFilterChatBox.SelectedItem as SearchScope;
            var rule = _editingForwardFilterId is Guid id
                ? _account.ForwardedSenderFilters.First(x => x.Id == id)
                : new ForwardedSenderFilterRule();
            rule.Name = name;
            rule.Enabled = ForwardFilterEnabledBox.IsChecked == true;
            rule.ChatId = scope?.Dialog?.Id;
            rule.ChatTitle = scope?.Dialog?.Name ?? "";
            rule.AllowList = new ForwardedSenderList
            {
                Enabled = AllowListEnabledBox.IsChecked == true,
                Senders = _allowEntries.Select(x => x.Entry).ToList()
            };
            rule.ExcludeList = new ForwardedSenderList
            {
                Enabled = ExcludeListEnabledBox.IsChecked == true,
                Senders = _excludeEntries.Select(x => x.Entry).ToList()
            };
            ValidateForwardedList(rule.AllowList, LocalizationManager.Get("AllowList"));
            ValidateForwardedList(rule.ExcludeList, LocalizationManager.Get("ExcludeList"));
            if (_editingForwardFilterId is null) _account.ForwardedSenderFilters.Add(rule);
            _store.SaveAccount(_account);
            _telegram.ConfigureForwardedSenderFilters(_account.ForwardedSenderFilters);
            ClearForwardedFilterEditor();
            RenderForwardedFilters();
        }
        catch (Exception ex) { ShowError(UserMessageFormatter.From(ex)); }
    }

    private static void ValidateForwardedList(ForwardedSenderList list, string label)
    {
        if (!list.Enabled) return;
        if (list.Senders.Count == 0)
            throw new InvalidOperationException(string.Format(
                LocalizationManager.Get("ForwardedListRequired"), label));
    }

    private void LoadForwardedFilter_Click(object sender, RoutedEventArgs e)
    {
        if (ForwardedFilterList.SelectedItem is not ForwardedFilterRow row)
        {
            ShowError(LocalizationManager.Get("SelectRule"));
            return;
        }
        var rule = _account.ForwardedSenderFilters.First(x => x.Id == row.Id);
        _editingForwardFilterId = rule.Id;
        ForwardFilterNameBox.Text = rule.Name;
        ForwardFilterEnabledBox.IsChecked = rule.Enabled;
        ForwardFilterChatBox.SelectedItem = ForwardFilterChatBox.Items.Cast<SearchScope>()
            .FirstOrDefault(x => x.Dialog?.Id == rule.ChatId) ?? ForwardFilterChatBox.Items[0];
        AllowListEnabledBox.IsChecked = rule.AllowList?.Enabled == true;
        ExcludeListEnabledBox.IsChecked = rule.ExcludeList?.Enabled == true;
        _allowEntries = (rule.AllowList?.Senders ?? []).Select(x => new ForwardedSenderEntryRow(x)).ToList();
        _excludeEntries = (rule.ExcludeList?.Senders ?? []).Select(x => new ForwardedSenderEntryRow(x)).ToList();
        AllowEntriesList.ItemsSource = _allowEntries;
        ExcludeEntriesList.ItemsSource = _excludeEntries;
        UpdateForwardedFilterHelp();
    }

    private void DeleteForwardedFilter_Click(object sender, RoutedEventArgs e)
    {
        if (ForwardedFilterList.SelectedItem is not ForwardedFilterRow row)
        {
            ShowError(LocalizationManager.Get("SelectRule"));
            return;
        }
        _account.ForwardedSenderFilters.RemoveAll(x => x.Id == row.Id);
        _store.SaveAccount(_account);
        _telegram.ConfigureForwardedSenderFilters(_account.ForwardedSenderFilters);
        ClearForwardedFilterEditor();
        RenderForwardedFilters();
    }

    private void ToggleForwardedFilter_DoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ForwardedFilterList.SelectedItem is not ForwardedFilterRow row) return;
        var rule = _account.ForwardedSenderFilters.First(x => x.Id == row.Id);
        rule.Enabled = !rule.Enabled;
        _store.SaveAccount(_account);
        _telegram.ConfigureForwardedSenderFilters(_account.ForwardedSenderFilters);
        RenderForwardedFilters();
    }

    private static void ShowError(string message) => System.Windows.MessageBox.Show(
        message, LocalizationManager.Get("OperationFailed"), MessageBoxButton.OK, MessageBoxImage.Error);

    private sealed record SearchScope(string Name, DialogItem? Dialog);
    private sealed record SearchRow(long ChatId, string ChatKind, string ChatTitle, int MessageId,
        string TimeText, string Sender, string Text, bool IsOutgoing, int? TopicId, string TopicText, string Source);
    private sealed record ServerScheduleRow(long ChatId, string ChatKind, string ChatTitle, int MessageId, string SendAtText, string Text);
    private sealed record RuleRow(Guid Id, string EnabledText, string Name, string TriggerText, string Pattern, string ActionText, string Template);
    private sealed record ForwardedFilterRow(Guid Id, string EnabledText, string Name, string ChatTitle, string AllowText, string ExcludeText);
    private sealed class ForwardedSenderEntryRow
    {
        public ForwardedSenderEntryRow(ForwardedSenderEntry entry) => Entry = entry;
        public ForwardedSenderEntry Entry { get; }
        public string Label => Entry.UserId != 0 ? $"{Entry.Text} ({Entry.UserId})" : Entry.Text;
    }
    private sealed record EnumOption<T>(T Value, string Name) where T : struct, Enum;
}
