using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using SQLite;
using SQLitePCL;
using Wino.Core.Domain.Enums;
using Wino.Services;
using Windows.Storage;

namespace Wino.Mail.WinUI.Services;

internal sealed record AutomationMail(string Id, string Account, string Sender, string Subject, bool HasAttachments, bool Unread);

internal sealed record AutomationRule(string Keyword, string Sender, bool AttachmentsOnly, bool UnreadOnly, string Category, bool AutoRun = false);

internal sealed record AutomationItem(string Id, string Account, string Subject, string Category);

internal sealed record ClassificationCount(string Category, int Count);

internal sealed record ClassificationBatch(int Scanned, int Skipped, List<AutomationItem> Items, List<ClassificationCount> Counts);

internal sealed record AutomationRun(DateTimeOffset At, string Action, int Matched, int Created);

internal sealed record AgentAutomationState(AutomationRule? Rule, List<AutomationItem>? Tasks, List<AutomationItem>? Completed)
{
    public List<AutomationRun>? History { get; init; }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AgentAutomationState))]
[JsonSerializable(typeof(AutomationRun))]
internal partial class AgentAutomationJsonContext : JsonSerializerContext;

internal sealed partial class AgentAutomation
{
    private const string StateFileName = "agent-automation-state.json";
    private const int MaxHistoryCount = 50;
    private const string ManualScanAction = "手动扫描";
    private const string ScheduledScanAction = "定时扫描";
    private const string CompleteTaskAction = "完成任务";
    private const string SaveRuleAction = "保存规则";

    private const string BasicInboxQuery = """
        WITH Ranked AS (
            SELECT c.Id, a.Address, a.Name, c.FromName, c.FromAddress, c.Subject,
                   c.HasAttachments, c.IsRead, c.UniqueId, c.CreationDate,
                   ROW_NUMBER() OVER (
                       PARTITION BY a.Id
                       ORDER BY c.CreationDate DESC, hex(c.UniqueId) DESC, c.Id DESC
                   ) AS RowNumber
            FROM MailCopy c
            INNER JOIN MailItemFolder f ON f.Id = c.FolderId
            INNER JOIN MailAccount a ON a.Id = f.MailAccountId
            WHERE f.SpecialFolderType = ?
        )
        SELECT Id, Address, Name, FromName, FromAddress, Subject,
               HasAttachments, IsRead, UniqueId
        FROM Ranked
        WHERE RowNumber <= 500
        ORDER BY CreationDate DESC, hex(UniqueId) DESC, Id DESC
        """;

    private const string SharedInboxQuery = """
        WITH Ranked AS (
            SELECT c.Id, a.Address, a.Name, c.FromName, c.FromAddress, c.Subject,
                   c.HasAttachments, c.IsRead, c.UniqueId, c.CreationDate,
                   ROW_NUMBER() OVER (
                       PARTITION BY a.Id, COALESCE(f.MailboxAddress, '')
                       ORDER BY c.CreationDate DESC, hex(c.UniqueId) DESC, c.Id DESC
                   ) AS RowNumber
            FROM MailCopy c
            INNER JOIN MailItemFolder f ON f.Id = c.FolderId
            INNER JOIN MailAccount a ON a.Id = f.MailAccountId
            WHERE COALESCE(f.IsContainer, 0) = 0
              AND (
                  (COALESCE(f.MailboxAddress, '') = '' AND f.SpecialFolderType = ?)
                  OR (COALESCE(f.MailboxAddress, '') <> '' AND f.MailboxRole = ?)
              )
        )
        SELECT Id, Address, Name, FromName, FromAddress, Subject,
               HasAttachments, IsRead, UniqueId
        FROM Ranked
        WHERE RowNumber <= 500
        ORDER BY CreationDate DESC, hex(UniqueId) DESC, Id DESC
        """;

    private readonly string _folderPath;
    private readonly string _databasePath;
    private readonly string _statePath;
    private static readonly SemaphoreSlim _gate = new(1, 1);

    public AgentAutomation()
        : this(ApplicationData.Current.LocalFolder.Path)
    {
    }

    public AgentAutomation(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);

        _folderPath = Path.GetFullPath(folder);
        _databasePath = Path.Combine(_folderPath, DatabaseService.CurrentDatabaseName);
        _statePath = Path.Combine(_folderPath, StateFileName);
    }

    public Task<List<AutomationMail>> ReadInboxAsync()
        => Task.Run(ReadInbox);

    public Task<ClassificationBatch> PreviewClassificationAsync(string keyword, CancellationToken cancellationToken)
    {
        var normalizedKeyword = NormalizeFilter(keyword);

        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            var mails = ReadInbox();
            var items = new List<AutomationItem>();
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            var scanned = 0;
            var skipped = 0;

            foreach (var mail in mails)
            {
                cancellationToken.ThrowIfCancellationRequested();
                scanned++;

                if (mail is null ||
                    string.IsNullOrWhiteSpace(mail.Subject) ||
                    (normalizedKeyword is not null && !Contains(mail.Subject, normalizedKeyword)))
                {
                    skipped++;
                    continue;
                }

                var category = ClassifySubject(mail.Subject);
                items.Add(new AutomationItem(mail.Id, mail.Account, mail.Subject, category));
                counts[category] = counts.TryGetValue(category, out var count) ? count + 1 : 1;
            }

            var orderedCounts = counts
                .OrderByDescending(pair => pair.Value)
                .ThenBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new ClassificationCount(pair.Key, pair.Value))
                .ToList();

            return new ClassificationBatch(scanned, skipped, items, orderedCounts);
        }, cancellationToken);
    }

    private static string ClassifySubject(string subject)
    {
        if (ContainsAny(subject, "发票", "电子发票", "增值税", "invoice", "receipt", "payment", "billing", "账单", "付款", "支付", "扣款"))
            return "账单 / 发票";

        if (ContainsAny(subject, "会议", "邀请", "日程", "meeting", "calendar", "invitation", "invite"))
            return "会议 / 日程";

        if (ContainsAny(subject, "订单", "订购", "物流", "快递", "配送", "已发货", "已送达", "order", "shipment", "shipping", "delivery", "tracking"))
            return "订单 / 物流";

        if (ContainsAny(subject, "订阅", "newsletter", "renewal", "续订", "续费", "subscription", "unsubscribe"))
            return "订阅";

        if (ContainsAny(subject, "促销", "优惠", "折扣", "特价", "促销", "promotion", "discount", "sale", "offer", "广告", "推广"))
            return "广告 / 推广";

        if (ContainsAny(subject, "验证码", "校验码", "动态码", "verification code", "security code", "passcode", "otp"))
            return "账号安全通知";

        if (ContainsAny(subject, "通知", "提醒", "警报", "notification", "alert", "reminder", "warning"))
            return "通知";

        if (ContainsAny(subject, "工作", "项目", "客户", "报告", "合同", "需求", "计划", "review", "project", "customer", "contract", "report", "work"))
            return "工作邮件";

        return "其他";
    }

    private static bool ContainsAny(string value, params string[] keywords)
    {
        foreach (var keyword in keywords)
        {
            if (value.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return false;
    }

    public static List<AutomationItem> Preview(IEnumerable<AutomationMail> mails, AutomationRule rule)
    {
        ArgumentNullException.ThrowIfNull(mails);
        ArgumentNullException.ThrowIfNull(rule);

        var keyword = NormalizeFilter(rule.Keyword);
        var sender = NormalizeFilter(rule.Sender);

        if (keyword is null && sender is null && !rule.AttachmentsOnly && !rule.UnreadOnly)
            throw new ArgumentException("At least one filter must be specified.", nameof(rule));

        var items = new List<AutomationItem>();

        foreach (var mail in mails)
        {
            if (mail is null)
                continue;

            if (keyword is not null && !Contains(mail.Subject, keyword))
                continue;

            if (sender is not null && !Contains(mail.Sender, sender))
                continue;

            if (rule.AttachmentsOnly && !mail.HasAttachments)
                continue;

            if (rule.UnreadOnly && !mail.Unread)
                continue;

            items.Add(new AutomationItem(mail.Id, mail.Account, mail.Subject, rule.Category));
        }

        return items;
    }

    public async Task<AutomationRule?> LoadRuleAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            return state.Rule;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task SaveRuleAsync(AutomationRule rule)
    {
        ArgumentNullException.ThrowIfNull(rule);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            var history = AppendHistory(state.History, DateTimeOffset.UtcNow, SaveRuleAction, 0, 0);
            await WriteStateAsync(state with { Rule = rule, History = history }).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> ApplyAsync(IEnumerable<AutomationItem> items)
    {
        ArgumentNullException.ThrowIfNull(items);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            return await ApplyCoreAsync(state, items, ManualScanAction).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<int> RunSavedRuleAsync()
    {
        AutomationRule? rule;

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            rule = state.Rule;
        }
        finally
        {
            _gate.Release();
        }

        if (rule is null || !rule.AutoRun)
            return 0;

        var mails = await ReadInboxAsync().ConfigureAwait(false);
        var items = Preview(mails, rule);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            var currentRule = state.Rule;

            if (currentRule is null || !currentRule.AutoRun || currentRule != rule)
                return 0;

            return await ApplyCoreAsync(state, items, ScheduledScanAction).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<List<AutomationRun>> LoadHistoryAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            return new List<AutomationRun>(state.History ?? new List<AutomationRun>());
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<int> ApplyCoreAsync(AgentAutomationState state, IEnumerable<AutomationItem> items, string action)
    {
        var tasks = new List<AutomationItem>(state.Tasks ?? new List<AutomationItem>());
        var completed = state.Completed ?? new List<AutomationItem>();
        var seenKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var task in tasks)
            seenKeys.Add(ItemKey(task));

        foreach (var item in completed)
            seenKeys.Add(ItemKey(item));

        var matched = 0;
        var added = 0;

        foreach (var item in items)
        {
            if (item is null)
                continue;

            matched++;

            if (!seenKeys.Add(ItemKey(item)))
                continue;

            tasks.Add(item);
            added++;
        }

        var history = AppendHistory(state.History, DateTimeOffset.UtcNow, action, matched, added);
        await WriteStateAsync(state with { Tasks = tasks, Completed = completed, History = history }).ConfigureAwait(false);

        return added;
    }

    public async Task<List<AutomationItem>> LoadTasksAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            return new List<AutomationItem>(state.Tasks ?? new List<AutomationItem>());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task CompleteAsync(AutomationItem item)
    {
        ArgumentNullException.ThrowIfNull(item);

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            var state = await LoadStateAsync().ConfigureAwait(false);
            var key = ItemKey(item);
            var tasks = new List<AutomationItem>();
            var changed = false;

            foreach (var task in state.Tasks ?? new List<AutomationItem>())
            {
                if (string.Equals(ItemKey(task), key, StringComparison.Ordinal))
                {
                    changed = true;
                    continue;
                }

                tasks.Add(task);
            }

            var completed = new List<AutomationItem>(state.Completed ?? new List<AutomationItem>());
            var alreadyCompleted = false;

            foreach (var tombstone in completed)
            {
                if (string.Equals(ItemKey(tombstone), key, StringComparison.Ordinal))
                {
                    alreadyCompleted = true;
                    break;
                }
            }

            if (!alreadyCompleted)
            {
                completed.Add(item);
                changed = true;
            }

            if (changed)
            {
                var history = AppendHistory(state.History, DateTimeOffset.UtcNow, CompleteTaskAction, 0, 0);
                await WriteStateAsync(state with { Tasks = tasks, Completed = completed, History = history }).ConfigureAwait(false);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private List<AutomationMail> ReadInbox()
    {
        var mails = new List<AutomationMail>();

        if (!File.Exists(_databasePath))
            return mails;

        using var connection = OpenDatabaseReadOnly();
        var supportsSharedInbox = SupportsSharedInbox(connection);
        using var statement = new Statement(connection, supportsSharedInbox ? SharedInboxQuery : BasicInboxQuery);
        statement.BindInt(1, (int)SpecialFolderType.Inbox);
        if (supportsSharedInbox)
            statement.BindInt(2, (int)SpecialFolderType.Inbox);

        while (statement.Step())
        {
            var account = statement.Text(1);
            if (string.IsNullOrWhiteSpace(account))
                account = statement.Text(2);
            else
                account = account.Trim();

            var uniqueId = statement.GuidValue(8);
            var id = uniqueId != Guid.Empty
                ? uniqueId.ToString("D")
                : BuildFallbackId(account, statement.Text(0));

            var sender = FormatSender(statement.Text(3), statement.Text(4));
            var subject = statement.Text(5);
            var hasAttachments = statement.Long(6) != 0;
            var unread = statement.Long(7) == 0;

            mails.Add(new AutomationMail(id, account, sender, subject, hasAttachments, unread));
        }

        return mails;
    }

    private static bool SupportsSharedInbox(SQLiteConnection connection)
    {
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var statement = new Statement(connection, "PRAGMA table_info(MailItemFolder)");
        while (statement.Step())
            columns.Add(statement.Text(1));

        return columns.Contains("IsContainer") &&
               columns.Contains("MailboxAddress") &&
               columns.Contains("MailboxRole");
    }

    private SQLiteConnection OpenDatabaseReadOnly()
    {
        var connection = new SQLiteConnection(new SQLiteConnectionString(
            _databasePath,
            SQLiteOpenFlags.ReadOnly | SQLiteOpenFlags.NoMutex,
            storeDateTimeAsTicks: true));
        connection.BusyTimeout = TimeSpan.FromSeconds(5);
        return connection;
    }

    private static string FormatSender(string name, string address)
    {
        var trimmedName = name.Trim();
        var trimmedAddress = address.Trim();

        if (trimmedName.Length == 0)
            return trimmedAddress;

        if (trimmedAddress.Length == 0)
            return trimmedName;

        return $"{trimmedName} <{trimmedAddress}>";
    }

    private static string? NormalizeFilter(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string BuildFallbackId(string account, string serverId)
        => string.Concat("server:", account.Length.ToString(CultureInfo.InvariantCulture), ":", account, ":", serverId);

    private static bool Contains(string? value, string filter)
        => !string.IsNullOrEmpty(value) && value.Contains(filter, StringComparison.OrdinalIgnoreCase);

    internal static string ItemKey(AutomationItem item)
        => string.Concat(KeyPart(item.Id), "\u001f", KeyPart(item.Category).ToUpperInvariant());

    private static string KeyPart(string? value)
        => value ?? string.Empty;

    private static List<AutomationRun> AppendHistory(
        List<AutomationRun>? history,
        DateTimeOffset at,
        string action,
        int matched,
        int created)
    {
        var runs = new List<AutomationRun>(MaxHistoryCount + 1)
        {
            new AutomationRun(at, action, matched, created)
        };

        if (history is not null)
        {
            foreach (var run in history)
            {
                if (run is null)
                    continue;

                runs.Add(run);
            }
        }

        return NormalizeHistory(runs);
    }

    private static List<AutomationRun> NormalizeHistory(List<AutomationRun>? history)
        => history is null
            ? new List<AutomationRun>()
            : history
                .Where(run => run is not null)
                .OrderByDescending(run => run.At)
                .Take(MaxHistoryCount)
                .ToList();

    private static AgentAutomationState EmptyState()
        => new(null, new List<AutomationItem>(), new List<AutomationItem>())
        {
            History = new List<AutomationRun>(),
        };

    private async Task<AgentAutomationState> LoadStateAsync()
    {
        if (!File.Exists(_statePath))
            return EmptyState();

        try
        {
            var json = await File.ReadAllTextAsync(_statePath).ConfigureAwait(false);
            var state = JsonSerializer.Deserialize(json, AgentAutomationJsonContext.Default.AgentAutomationState);

            return state is null
                ? EmptyState()
                : new AgentAutomationState(
                    state.Rule,
                    state.Tasks ?? new List<AutomationItem>(),
                    state.Completed ?? new List<AutomationItem>())
                {
                    History = NormalizeHistory(state.History),
                };
        }
        catch (FileNotFoundException)
        {
            return EmptyState();
        }
        catch (JsonException)
        {
            return EmptyState();
        }
    }

    private async Task WriteStateAsync(AgentAutomationState state)
    {
        Directory.CreateDirectory(_folderPath);

        var json = JsonSerializer.Serialize(state, AgentAutomationJsonContext.Default.AgentAutomationState);
        var temporaryPath = Path.Combine(_folderPath, $"{StateFileName}.{Guid.NewGuid():N}.tmp");

        try
        {
            await File.WriteAllTextAsync(temporaryPath, json).ConfigureAwait(false);
            File.Move(temporaryPath, _statePath, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath))
                    File.Delete(temporaryPath);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private sealed partial class Statement : IDisposable
    {
        private readonly sqlite3 _db;
        private readonly sqlite3_stmt _statement;

        public Statement(SQLiteConnection connection, string sql)
        {
            _db = connection.Handle;
            var rc = raw.sqlite3_prepare_v2(_db, sql, out _statement);
            if (rc != raw.SQLITE_OK)
                throw Error(rc);
        }

        public void BindInt(int index, int value)
        {
            var rc = raw.sqlite3_bind_int(_statement, index, value);
            if (rc != raw.SQLITE_OK)
                throw Error(rc);
        }

        public bool Step()
        {
            var rc = raw.sqlite3_step(_statement);
            return rc switch
            {
                raw.SQLITE_ROW => true,
                raw.SQLITE_DONE => false,
                _ => throw Error(rc),
            };
        }

        public long Long(int column) => raw.sqlite3_column_int64(_statement, column);

        public string Text(int column)
        {
            if (raw.sqlite3_column_type(_statement, column) == raw.SQLITE_NULL)
                return string.Empty;

            return raw.sqlite3_column_text(_statement, column).utf8_to_string();
        }

        public Guid GuidValue(int column)
        {
            var type = raw.sqlite3_column_type(_statement, column);

            if (type == raw.SQLITE_BLOB)
            {
                var bytes = raw.sqlite3_column_blob(_statement, column);
                return bytes is { Length: 16 } ? new Guid(bytes) : Guid.Empty;
            }

            if (type == raw.SQLITE_TEXT &&
                Guid.TryParse(raw.sqlite3_column_text(_statement, column).utf8_to_string(), out var value))
                return value;

            return Guid.Empty;
        }

        public void Dispose() => _statement.Dispose();

        private SQLiteException Error(int rc)
            => SQLiteException.New((SQLite3.Result)rc, raw.sqlite3_errmsg(_db).utf8_to_string());
    }
}
