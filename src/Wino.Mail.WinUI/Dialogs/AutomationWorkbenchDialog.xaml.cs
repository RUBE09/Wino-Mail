using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.Storage;
using Windows.Storage.Pickers;
using WinRT.Interop;
using Wino.Mail.WinUI.Services;

namespace Wino.Mail.WinUI.Dialogs;

internal static class AutomationRowText
{
    internal static string DisplaySubject(string? subject)
        => string.IsNullOrWhiteSpace(subject) ? "（无主题）" : subject.Trim();

    internal static string ComposeMeta(string? account, string? category)
    {
        var accountText = account?.Trim() ?? string.Empty;
        var categoryText = category?.Trim() ?? string.Empty;

        if (accountText.Length == 0)
            return categoryText;
        if (categoryText.Length == 0)
            return accountText;

        return $"{accountText} · {categoryText}";
    }
}

public sealed class AutomationMailPreviewRow
{
    public AutomationMailPreviewRow(string subject, string account, string category)
    {
        Subject = subject;
        Account = account;
        Category = category;
    }

    public string Subject { get; }

    public string Account { get; }

    public string Category { get; }

    public string DisplaySubject => AutomationRowText.DisplaySubject(Subject);

    public string MetaText => AutomationRowText.ComposeMeta(Account, Category);

    public string AutomationName => string.IsNullOrEmpty(MetaText)
        ? DisplaySubject
        : $"{DisplaySubject}，{MetaText}";
}

public sealed class AutomationTaskRow
{
    internal AutomationTaskRow(AutomationItem item)
    {
        Item = item;
        CompleteKey = AgentAutomation.ItemKey(item);
    }

    internal AutomationItem Item { get; }

    public string Id => Item.Id;

    public string CompleteKey { get; }

    public string DisplaySubject => AutomationRowText.DisplaySubject(Item.Subject);

    public string MetaText => AutomationRowText.ComposeMeta(Item.Account, Item.Category);

    public string AutomationName => string.IsNullOrEmpty(MetaText)
        ? DisplaySubject
        : $"{DisplaySubject}，{MetaText}";

    public string CompleteAutomationId => $"AutomationTaskComplete_{Item.Id}";

    public string CompleteAutomationName => $"完成任务：{DisplaySubject}";
}

public sealed class AutomationClassificationRow
{
    private string _selectedCategory;

    internal AutomationClassificationRow(AutomationItem item, string automationKey, IEnumerable<string> categories)
    {
        Id = item.Id;
        Account = item.Account;
        Subject = item.Subject;
        SuggestedCategory = AutomationWorkbenchDialog.NormalizeCategory(item.Category);
        _selectedCategory = SuggestedCategory;
        AutomationKey = automationKey;
        CategoryOptions = new List<string>(categories);
    }

    public string Id { get; }

    public string Account { get; }

    public string Subject { get; }

    public string SuggestedCategory { get; }

    public string AutomationKey { get; }

    public List<string> CategoryOptions { get; }

    public string SelectedCategory
    {
        get => _selectedCategory;
        set
        {
            if (!string.IsNullOrWhiteSpace(value))
                _selectedCategory = value.Trim();
        }
    }

    public bool IsApproved { get; set; } = true;

    public string DisplaySubject => AutomationRowText.DisplaySubject(Subject);

    public string MetaText => AutomationRowText.ComposeMeta(Account, $"建议分类：{SuggestedCategory}");

    public string AutomationName => string.IsNullOrEmpty(MetaText)
        ? DisplaySubject
        : $"{DisplaySubject}，{MetaText}";

    public string RowAutomationId => $"ClassificationRow_{AutomationKey}";

    public string ApprovalAutomationId => $"ClassificationApprove_{AutomationKey}";

    public string ApprovalAutomationName => $"批准：{DisplaySubject}";

    public string CategoryAutomationId => $"ClassificationCategory_{AutomationKey}";

    public string CategoryAutomationName => $"分类：{DisplaySubject}";

    internal AutomationItem ToApprovedItem()
        => new(Id, Account, Subject, string.IsNullOrWhiteSpace(_selectedCategory) ? SuggestedCategory : _selectedCategory);
}

public sealed partial class AutomationWorkbenchDialog : ContentDialog
{
    private const string DefaultPreviewHint = "点击“预览匹配邮件”读取收件箱；编辑规则会清除预览。";
    private const string MissingFilterMessage = "请填写发件人或主题关键词，或勾选“仅含附件”/“仅未读”。";
    private const string DefaultClassificationHint = "尚未预览。";

    private readonly AgentAutomation _automation = new();
    private readonly AgentAttachmentArchive _attachmentArchive =
        new(Path.Combine(ApplicationData.Current.LocalFolder.Path, "Mime"));
    private List<AutomationItem>? _previewItems;
    private ArchivePlan? _archivePlan;
    private CancellationTokenSource? _archiveCancellation;
    private ClassificationBatch? _classificationBatch;
    private CancellationTokenSource? _classificationCancellation;
    private bool _isBusy;
    private bool _isClosed;
    private bool _isLoadingRule;

    public ObservableCollection<AutomationMailPreviewRow> PreviewRows { get; } = new();

    public ObservableCollection<AutomationTaskRow> TaskRows { get; } = new();

    public ObservableCollection<AutomationClassificationRow> ClassificationRows { get; } = new();

    public AutomationWorkbenchDialog()
    {
        _isLoadingRule = true;
        InitializeComponent();
        _isLoadingRule = false;
        UpdateActionAvailability();
    }

    private async void DialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        _isClosed = false;
        SetBusy(true);
        SetStatus("正在载入规则与待办…", InfoBarSeverity.Informational);

        string? loadError = null;
        var autoRunEnabled = false;

        try
        {
            _isLoadingRule = true;
            var rule = await _automation.LoadRuleAsync();
            if (_isClosed)
                return;

            if (rule is not null)
            {
                ApplyRule(rule);
                autoRunEnabled = rule.AutoRun;
            }
        }
        catch (Exception ex)
        {
            loadError = "读取规则失败：" + ex.Message;
        }
        finally
        {
            _isLoadingRule = false;
        }

        if (_isClosed)
            return;

        try
        {
            await LoadTasksCoreAsync();
        }
        catch (Exception ex)
        {
            var taskError = "加载待办任务失败：" + ex.Message;
            loadError = loadError is null ? taskError : $"{loadError}；{taskError}";
        }

        if (_isClosed)
            return;

        await RefreshHistoryAsync();

        if (_isClosed)
            return;

        if (loadError is null)
            SetStatus(
                autoRunEnabled
                    ? "就绪。自动运行已启用：每 5 分钟检查最近 500 封收件箱邮件。"
                    : "就绪。自动运行未启用。",
                InfoBarSeverity.Informational);
        else
            SetStatus(loadError, InfoBarSeverity.Error);

        SetBusy(false);
    }

    private void DialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        _isClosed = true;
        CancelArchiveOperation();
        CancelClassificationOperation();
    }

    private void DialogClosed(ContentDialog sender, ContentDialogClosedEventArgs args)
    {
        _isClosed = true;
        CancelArchiveOperation();
        CancelClassificationOperation();
    }

    private void RuleInputChanged(object sender, TextChangedEventArgs e)
        => HandleRuleEdited();

    private void RuleOptionChanged(object sender, RoutedEventArgs e)
        => HandleRuleEdited();

    private void ArchiveKeywordChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingRule)
            return;

        if (_archiveCancellation is { IsCancellationRequested: false } cts)
            cts.Cancel();

        var hadPreview = _archivePlan is not null;
        _archivePlan = null;

        if (hadPreview)
            SetArchiveStatus("主题已修改，请重新预览附件。");

        UpdateActionAvailability();
    }

    private async void ArchivePreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        var keyword = ArchiveKeywordBox.Text.Trim();
        _archivePlan = null;
        UpdateActionAvailability();

        var cts = new CancellationTokenSource();
        _archiveCancellation = cts;
        SetBusy(true);
        SetArchiveStatus("正在扫描本机缓存附件…");

        try
        {
            var plan = await _attachmentArchive.PreviewAsync(keyword, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (_isClosed)
                return;

            _archivePlan = plan;
            SetArchiveStatus(plan.Count > 0
                ? $"扫描 {plan.Scanned} 封，跳过 {plan.Skipped} 封，可导出 {plan.Count} 个附件。"
                : $"扫描 {plan.Scanned} 封，跳过 {plan.Skipped} 封，未找到可导出的附件。");
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
                SetArchiveStatus("已取消预览附件。");
        }
        catch (Exception)
        {
            if (!_isClosed)
                SetArchiveStatus("预览附件失败，请稍后重试。");
        }
        finally
        {
            if (ReferenceEquals(_archiveCancellation, cts))
                _archiveCancellation = null;

            cts.Dispose();

            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async void ArchiveExportClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        if (_archivePlan is not { Count: > 0 } plan)
        {
            UpdateActionAvailability();
            SetArchiveStatus("请先预览并确认有可导出的附件。");
            return;
        }

        string? destination;
        try
        {
            destination = await PickArchiveFolderAsync();
        }
        catch (Exception)
        {
            if (!_isClosed)
                SetArchiveStatus("无法打开文件夹选择器，请稍后重试。");
            return;
        }

        if (_isClosed)
            return;

        if (string.IsNullOrWhiteSpace(destination))
        {
            SetArchiveStatus(_archivePlan is { Count: > 0 } current
                ? $"未选择文件夹，未导出。当前可导出 {current.Count} 个附件。"
                : "未选择文件夹，未导出。");
            return;
        }

        if (_isBusy || !ReferenceEquals(_archivePlan, plan))
        {
            SetArchiveStatus("预览已失效，请重新预览附件。");
            UpdateActionAvailability();
            return;
        }

        var cts = new CancellationTokenSource();
        _archiveCancellation = cts;
        SetBusy(true);
        SetArchiveStatus("正在导出附件…");

        try
        {
            var result = await _attachmentArchive.ExportAsync(plan, destination, cts.Token);
            if (_isClosed)
                return;

            SetArchiveStatus($"导出完成：已导出 {result.Exported} 个，重复 {result.Duplicates} 个，跳过 {result.Skipped} 个。");
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
                SetArchiveStatus("已取消导出附件。");
        }
        catch (Exception)
        {
            if (!_isClosed)
                SetArchiveStatus("导出附件失败，请稍后重试。");
        }
        finally
        {
            if (ReferenceEquals(_archiveCancellation, cts))
                _archiveCancellation = null;

            cts.Dispose();

            if (!_isClosed)
                SetBusy(false);
        }
    }

    private void ArchiveCancelClicked(object sender, RoutedEventArgs e)
    {
        if (_archiveCancellation is not { IsCancellationRequested: false } cts)
            return;

        cts.Cancel();
        SetArchiveStatus("正在取消…");
        UpdateActionAvailability();
    }

    private async Task<string?> PickArchiveFolderAsync()
    {
        var mainWindow = WinoApplication.MainWindow;
        if (mainWindow is null)
            return null;

        var picker = new FolderPicker
        {
            SuggestedStartLocation = PickerLocationId.DocumentsLibrary
        };
        picker.FileTypeFilter.Add("*");

        var windowHandle = WindowNative.GetWindowHandle(mainWindow);
        InitializeWithWindow.Initialize(picker, windowHandle);

        var pickedFolder = await picker.PickSingleFolderAsync();
        return pickedFolder?.Path;
    }

    private void CancelArchiveOperation()
    {
        if (_archiveCancellation is { IsCancellationRequested: false } cts)
            cts.Cancel();
    }

    private void SetArchiveStatus(string message)
    {
        if (!string.Equals(ArchiveStatusText.Text, message, StringComparison.Ordinal))
            ArchiveStatusText.Text = message;
    }

    private void ClassificationKeywordChanged(object sender, TextChangedEventArgs e)
    {
        if (_isLoadingRule)
            return;

        var hadPreview = _classificationBatch is not null ||
                         ClassificationRows.Count > 0 ||
                         _classificationCancellation is not null;

        CancelClassificationOperation();
        ClearClassificationPreview(resetStatus: false);

        if (hadPreview)
            SetClassificationStatus("主题关键词已修改，请重新预览分类建议。");

        UpdateActionAvailability();
    }

    private async void ClassificationPreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        var keyword = ClassificationKeywordBox.Text.Trim();
        ClearClassificationPreview(resetStatus: false);

        var cts = new CancellationTokenSource();
        _classificationCancellation = cts;
        SetBusy(true);
        SetClassificationStatus("正在按邮件主题在本机生成确定性分类建议…");

        try
        {
            var batch = await _automation.PreviewClassificationAsync(keyword, cts.Token);
            cts.Token.ThrowIfCancellationRequested();
            if (_isClosed)
                return;

            ApplyClassificationBatch(batch);
        }
        catch (OperationCanceledException)
        {
            if (!_isClosed)
            {
                SetClassificationStatus(string.Equals(
                    ClassificationKeywordBox.Text.Trim(),
                    keyword,
                    StringComparison.Ordinal)
                    ? "已取消分类预览。"
                    : "主题关键词已修改，请重新预览分类建议。");
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                ClearClassificationPreview(resetStatus: false);
                SetClassificationStatus("预览分类失败：" + ex.Message);
            }
        }
        finally
        {
            if (ReferenceEquals(_classificationCancellation, cts))
                _classificationCancellation = null;

            cts.Dispose();

            if (!_isClosed)
                SetBusy(false);
        }
    }

    private void ApplyClassificationBatch(ClassificationBatch batch)
    {
        var categories = new List<string>();
        var seenCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddCategory(string? category)
        {
            var normalized = NormalizeCategory(category);
            if (seenCategories.Add(normalized))
                categories.Add(normalized);
        }

        foreach (var count in batch.Counts)
        {
            if (count is not null)
                AddCategory(count.Category);
        }

        foreach (var item in batch.Items)
        {
            if (item is not null)
                AddCategory(item.Category);
        }

        var countParts = new List<string>();
        foreach (var count in batch.Counts)
        {
            if (count is null)
                continue;

            countParts.Add($"{NormalizeCategory(count.Category)} {count.Count}");
        }

        if (countParts.Count == 0 && batch.Items.Count > 0)
        {
            var derivedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var derivedOrder = new List<string>();

            foreach (var item in batch.Items)
            {
                if (item is null)
                    continue;

                var category = NormalizeCategory(item.Category);
                if (!derivedCounts.ContainsKey(category))
                {
                    derivedCounts[category] = 0;
                    derivedOrder.Add(category);
                }

                derivedCounts[category]++;
            }

            foreach (var category in derivedOrder)
                countParts.Add($"{category} {derivedCounts[category]}");
        }

        ClassificationRows.Clear();
        var usedAutomationKeys = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;

        foreach (var item in batch.Items)
        {
            if (item is null)
                continue;

            index++;
            var baseKey = string.IsNullOrWhiteSpace(item.Id) ? $"item{index}" : item.Id.Trim();
            var automationKey = baseKey;
            var suffix = 2;

            while (!usedAutomationKeys.Add(automationKey))
            {
                automationKey = $"{baseKey}_{suffix}";
                suffix++;
            }

            ClassificationRows.Add(new AutomationClassificationRow(item, automationKey, categories));
        }

        _classificationBatch = batch;

        if (countParts.Count > 0)
        {
            ClassificationCountsText.Text = $"分类统计：{string.Join(" · ", countParts)}";
            ClassificationCountsText.Visibility = Visibility.Visible;
        }
        else
        {
            ClassificationCountsText.Text = string.Empty;
            ClassificationCountsText.Visibility = Visibility.Collapsed;
        }

        if (ClassificationRows.Count > 0)
        {
            ClassificationListContainer.Visibility = Visibility.Visible;
            SetClassificationStatus($"扫描 {batch.Scanned} 封，跳过 {batch.Skipped} 封，生成 {ClassificationRows.Count} 条分类建议。");
        }
        else
        {
            ClassificationListContainer.Visibility = Visibility.Collapsed;
            SetClassificationStatus($"扫描 {batch.Scanned} 封，跳过 {batch.Skipped} 封，未生成分类建议。");
        }

        UpdateActionAvailability();
    }

    private async void ClassificationSaveClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        if (_classificationBatch is null)
        {
            SetClassificationStatus("请先预览分类建议。");
            return;
        }

        var approved = new List<AutomationItem>();
        foreach (var row in ClassificationRows)
        {
            if (!row.IsApproved)
                continue;

            var item = row.ToApprovedItem();
            if (string.IsNullOrWhiteSpace(item.Category))
            {
                SetClassificationStatus("分类不能为空，请为已批准项选择分类。");
                return;
            }

            approved.Add(item);
        }

        if (approved.Count == 0)
        {
            SetClassificationStatus("未勾选任何已批准的分类建议，未保存待办。");
            SetStatus("未勾选任何已批准的分类建议。", InfoBarSeverity.Warning);
            return;
        }

        var approvedItems = approved.ToArray();
        SetBusy(true);
        SetClassificationStatus("正在保存已批准的本地待办…");
        SetStatus("正在保存已批准的本地待办…", InfoBarSeverity.Informational);

        try
        {
            var created = await _automation.ApplyAsync(approvedItems);
            if (_isClosed)
                return;

            ClearClassificationPreview(resetStatus: false);
            await RefreshHistoryAsync();
            if (_isClosed)
                return;

            string? taskLoadError = null;
            try
            {
                await LoadTasksCoreAsync();
            }
            catch (Exception ex)
            {
                taskLoadError = ex.Message;
            }

            if (_isClosed)
                return;

            if (taskLoadError is not null)
            {
                SetClassificationStatus($"已保存 {created} 个本地待办，但刷新列表失败：{taskLoadError}");
                SetStatus($"已创建 {created} 个待办，但刷新列表失败：{taskLoadError}", InfoBarSeverity.Warning);
            }
            else if (created > 0)
            {
                SetClassificationStatus($"已保存 {created} 个本地待办（批准 {approvedItems.Length} 封），未修改服务器邮件。");
                SetStatus($"已创建 {created} 个待办。", InfoBarSeverity.Success);
            }
            else
            {
                SetClassificationStatus($"已批准 {approvedItems.Length} 封，但邮件已有对应待办，未创建新任务。");
                SetStatus("邮件已有对应待办，未创建新任务。", InfoBarSeverity.Informational);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
            {
                SetClassificationStatus("保存已批准的待办失败：" + ex.Message);
                SetStatus("保存已批准的待办失败：" + ex.Message, InfoBarSeverity.Error);
            }
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private void ClassificationCancelClicked(object sender, RoutedEventArgs e)
    {
        if (_classificationCancellation is not { IsCancellationRequested: false } cts)
            return;

        cts.Cancel();
        SetClassificationStatus("正在取消分类预览…");
        UpdateActionAvailability();
    }

    private void CancelClassificationOperation()
    {
        if (_classificationCancellation is { IsCancellationRequested: false } cts)
            cts.Cancel();
    }

    private void ClearClassificationPreview(bool resetStatus)
    {
        _classificationBatch = null;
        ClassificationRows.Clear();
        ClassificationListContainer.Visibility = Visibility.Collapsed;
        ClassificationCountsText.Text = string.Empty;
        ClassificationCountsText.Visibility = Visibility.Collapsed;

        if (resetStatus)
            SetClassificationStatus(DefaultClassificationHint);

        UpdateActionAvailability();
    }

    private void SetClassificationStatus(string message)
    {
        if (!string.Equals(ClassificationStatusText.Text, message, StringComparison.Ordinal))
            ClassificationStatusText.Text = message;
    }

    internal static string NormalizeCategory(string? category)
        => string.IsNullOrWhiteSpace(category) ? "未分类" : category.Trim();

    private void AutoRunChanged(object sender, RoutedEventArgs e)
    {
        if (_isLoadingRule || _isBusy || _isClosed)
            return;

        SetStatus(
            AutomationAutoRunCheck.IsChecked == true
                ? "已勾选自动运行，保存后生效。"
                : "已取消自动运行，保存后生效。",
            InfoBarSeverity.Informational);
    }

    private void HandleRuleEdited()
    {
        if (_isLoadingRule)
            return;

        var hadPreview = _previewItems is not null;
        ClearPreview();

        if (hadPreview && !_isBusy)
            SetStatus("规则已修改，预览已清除。", InfoBarSeverity.Informational);
    }

    private async void SaveRuleClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        var rule = BuildRule();
        if (!ValidateRule(rule))
            return;

        SetBusy(true);
        SetStatus("正在保存规则…", InfoBarSeverity.Informational);

        try
        {
            await _automation.SaveRuleAsync(rule);
            if (_isClosed)
                return;

            await RefreshHistoryAsync();
            if (_isClosed)
                return;

            SetStatus(
                rule.AutoRun
                    ? "规则已保存，自动运行已启用。"
                    : "规则已保存，自动运行未启用。",
                InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetStatus("保存规则失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async void PreviewClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        var rule = BuildRule();
        if (!ValidateRule(rule))
            return;

        SetBusy(true);
        ClearPreview();
        SetStatus("正在读取收件箱并匹配邮件…", InfoBarSeverity.Informational);

        try
        {
            var mails = await _automation.ReadInboxAsync();
            if (_isClosed)
                return;

            var matches = AgentAutomation.Preview(mails, rule);
            if (_isClosed)
                return;

            _previewItems = matches;
            PreviewRows.Clear();
            foreach (var item in matches)
                PreviewRows.Add(new AutomationMailPreviewRow(item.Subject, item.Account, item.Category));

            if (matches.Count > 0)
            {
                PreviewSummaryText.Text = $"匹配 {matches.Count} 封";
                PreviewEmptyHint.Visibility = Visibility.Collapsed;
                PreviewListContainer.Visibility = Visibility.Visible;
                SetStatus($"已匹配 {matches.Count} 封，可批量创建待办。", InfoBarSeverity.Success);
            }
            else
            {
                PreviewSummaryText.Text = "无匹配邮件";
                PreviewEmptyHint.Text = "收件箱中没有符合当前规则的邮件。";
                PreviewEmptyHint.Visibility = Visibility.Visible;
                PreviewListContainer.Visibility = Visibility.Collapsed;
                SetStatus("没有匹配的邮件。", InfoBarSeverity.Informational);
            }
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetStatus("预览匹配邮件失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async void BatchCreateClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        if (_previewItems is not { Count: > 0 } preview)
        {
            SetStatus("请先预览匹配邮件。", InfoBarSeverity.Warning);
            return;
        }

        var items = preview.ToArray();
        SetBusy(true);
        SetStatus("正在创建待办…", InfoBarSeverity.Informational);

        try
        {
            var created = await _automation.ApplyAsync(items);
            if (_isClosed)
                return;

            ClearPreview();
            await RefreshHistoryAsync();
            if (_isClosed)
                return;

            string? taskLoadError = null;
            try
            {
                await LoadTasksCoreAsync();
            }
            catch (Exception ex)
            {
                taskLoadError = ex.Message;
            }

            if (_isClosed)
                return;

            if (taskLoadError is not null)
                SetStatus($"已创建 {created} 个待办，但刷新列表失败：{taskLoadError}", InfoBarSeverity.Warning);
            else if (created > 0)
                SetStatus($"已创建 {created} 个待办。", InfoBarSeverity.Success);
            else
                SetStatus("邮件已有对应待办，未创建新任务。", InfoBarSeverity.Informational);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetStatus("创建待办失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async void RefreshClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        SetBusy(true);
        SetStatus("正在刷新待办…", InfoBarSeverity.Informational);

        try
        {
            await LoadTasksCoreAsync();
            if (_isClosed)
                return;

            await RefreshHistoryAsync();
            if (_isClosed)
                return;

            SetStatus("待办已刷新。", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetStatus("刷新待办失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    [WinRT.DynamicWindowsRuntimeCast(typeof(Button))]
    private async void CompleteTaskClicked(object sender, RoutedEventArgs e)
    {
        if (_isBusy || _isClosed)
            return;

        if (sender is not Button button || button.Tag is not string key || key.Length == 0)
            return;

        var row = TaskRows.FirstOrDefault(candidate => string.Equals(candidate.CompleteKey, key, StringComparison.Ordinal));
        if (row is null)
            return;

        SetBusy(true);
        SetStatus("正在完成任务…", InfoBarSeverity.Informational);

        try
        {
            await _automation.CompleteAsync(row.Item);
            if (_isClosed)
                return;

            await LoadTasksCoreAsync();
            if (_isClosed)
                return;

            await RefreshHistoryAsync();
            if (_isClosed)
                return;

            SetStatus("已标记为完成。", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                SetStatus("完成任务失败：" + ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            if (!_isClosed)
                SetBusy(false);
        }
    }

    private async Task LoadTasksCoreAsync()
    {
        var tasks = await _automation.LoadTasksAsync();
        if (_isClosed)
            return;

        TaskRows.Clear();
        foreach (var item in tasks)
            TaskRows.Add(new AutomationTaskRow(item));

        if (tasks.Count > 0)
        {
            TaskSummaryText.Text = $"{tasks.Count} 个待办";
            TaskEmptyHint.Visibility = Visibility.Collapsed;
            TaskListContainer.Visibility = Visibility.Visible;
        }
        else
        {
            TaskSummaryText.Text = "暂无待办";
            TaskEmptyHint.Text = "暂无待办。";
            TaskEmptyHint.Visibility = Visibility.Visible;
            TaskListContainer.Visibility = Visibility.Collapsed;
        }
    }

    private async Task RefreshHistoryAsync()
    {
        try
        {
            await RefreshHistoryCoreAsync();
        }
        catch (Exception ex)
        {
            if (!_isClosed)
                AutomationHistoryText.Text = "读取最近操作失败：" + ex.Message;
        }
    }

    private async Task RefreshHistoryCoreAsync()
    {
        var history = await _automation.LoadHistoryAsync();
        if (_isClosed)
            return;

        var lines = new List<string>();
        foreach (var run in history)
        {
            if (run is null)
                continue;

            var time = run.At.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
            var action = string.IsNullOrWhiteSpace(run.Action) ? "操作" : run.Action.Trim();
            lines.Add($"{time} · {action} · 匹配 {run.Matched} · 创建 {run.Created}");
        }

        var text = lines.Count == 0
            ? "暂无操作记录。"
            : string.Join(Environment.NewLine, lines);

        if (!string.Equals(AutomationHistoryText.Text, text, StringComparison.Ordinal))
            AutomationHistoryText.Text = text;
    }

    private AutomationRule BuildRule() => new(
        KeywordBox.Text.Trim(),
        SenderBox.Text.Trim(),
        AttachmentsOnlyCheckBox.IsChecked == true,
        UnreadOnlyCheckBox.IsChecked == true,
        CategoryBox.Text.Trim(),
        AutoRun: AutomationAutoRunCheck.IsChecked == true);

    private void ApplyRule(AutomationRule rule)
    {
        SenderBox.Text = rule.Sender ?? string.Empty;
        KeywordBox.Text = rule.Keyword ?? string.Empty;
        AttachmentsOnlyCheckBox.IsChecked = rule.AttachmentsOnly;
        UnreadOnlyCheckBox.IsChecked = rule.UnreadOnly;
        CategoryBox.Text = rule.Category ?? string.Empty;
        AutomationAutoRunCheck.IsChecked = rule.AutoRun;
    }

    private bool ValidateRule(AutomationRule rule)
    {
        if (rule.Sender.Length > 0 || rule.Keyword.Length > 0 || rule.AttachmentsOnly || rule.UnreadOnly)
            return true;

        SetStatus(MissingFilterMessage, InfoBarSeverity.Warning);
        return false;
    }

    private void ClearPreview()
    {
        _previewItems = null;
        PreviewRows.Clear();
        PreviewListContainer.Visibility = Visibility.Collapsed;
        PreviewEmptyHint.Text = DefaultPreviewHint;
        PreviewEmptyHint.Visibility = Visibility.Visible;
        PreviewSummaryText.Text = "尚未预览";
        UpdateActionAvailability();
    }

    private void SetBusy(bool isBusy)
    {
        _isBusy = isBusy;

        SenderBox.IsEnabled = !isBusy;
        KeywordBox.IsEnabled = !isBusy;
        AttachmentsOnlyCheckBox.IsEnabled = !isBusy;
        UnreadOnlyCheckBox.IsEnabled = !isBusy;
        CategoryBox.IsEnabled = !isBusy;
        AutomationAutoRunCheck.IsEnabled = !isBusy;
        ArchiveKeywordBox.IsEnabled = !isBusy;
        ClassificationKeywordBox.IsEnabled = !isBusy;
        SaveRuleButton.IsEnabled = !isBusy;
        PreviewButton.IsEnabled = !isBusy;
        RefreshButton.IsEnabled = !isBusy;
        PreviewList.IsEnabled = !isBusy;
        ClassificationList.IsEnabled = !isBusy;
        TaskList.IsEnabled = !isBusy;
        BusyProgressBar.Visibility = isBusy ? Visibility.Visible : Visibility.Collapsed;
        UpdateActionAvailability();
    }

    private void UpdateActionAvailability()
    {
        BatchCreateButton.IsEnabled = !_isBusy && _previewItems is { Count: > 0 };
        ArchivePreviewButton.IsEnabled = !_isBusy;
        ArchiveExportButton.IsEnabled = !_isBusy && _archivePlan is { Count: > 0 };
        ArchiveCancelButton.IsEnabled = _isBusy && _archiveCancellation is { IsCancellationRequested: false };
        ClassificationPreviewButton.IsEnabled = !_isBusy;
        ClassificationSaveButton.IsEnabled = !_isBusy && _classificationBatch is { Items.Count: > 0 };
        ClassificationCancelButton.IsEnabled = _isBusy && _classificationCancellation is { IsCancellationRequested: false };
    }

    private void SetStatus(string message, InfoBarSeverity severity)
    {
        StatusInfoBar.Message = message;
        StatusInfoBar.Severity = severity;
        StatusInfoBar.IsOpen = true;
    }
}