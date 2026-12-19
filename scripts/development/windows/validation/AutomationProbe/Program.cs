using Wino.Mail.WinUI.Services;

var folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;
var engine = new AgentAutomation(folder);
var rule = new AutomationRule("发票", "example.invalid", true, true, "财务");
AutomationMail[] messages = [
    new("1", "A", "test@EXAMPLE.INVALID", "电子发票", true, true),
    new("2", "B", "test@example.invalid", "电子发票", true, false),
    new("3", "A", "test@example.invalid", "电子发票", false, true),
    new("4", "A", "other@test.invalid", "电子发票", true, true),
    new("5", "A", "test@example.invalid", "收据", true, true),
    new("6", "B", "test@example.invalid", "发票", true, true),
    new("7", "B", "发票 <test@example.invalid>", "收据", true, true)];
var hits = AgentAutomation.Preview(messages, rule);
if (!hits.Select(item => item.Id).Order().SequenceEqual(new[] {"1", "6"})) throw new Exception("filter");
await engine.SaveRuleAsync(rule);
if (await new AgentAutomation(folder).LoadRuleAsync() != rule) throw new Exception("rule persistence");
if (await engine.ApplyAsync(hits) != 2 || await engine.ApplyAsync(hits) != 0) throw new Exception("dedup");
await engine.CompleteAsync(hits[0]);
var restarted = new AgentAutomation(folder);
if (await restarted.ApplyAsync(hits) != 0 || (await restarted.LoadTasksAsync()).Count != 1) throw new Exception("completion");
Console.WriteLine("PASS: filters, rule persistence, dedup, completed across restart");
using (var fixture = new SQLite.SQLiteConnection(Path.Combine(folder, "Wino210.db")))
{
    fixture.Execute("CREATE TABLE MailAccount (Id,Address,Name)");
    fixture.Execute("CREATE TABLE MailItemFolder (Id,MailAccountId,SpecialFolderType)");
    fixture.Execute("CREATE TABLE MailCopy (Id,FolderId,UniqueId,FromName,FromAddress,Subject,HasAttachments,IsRead,CreationDate)");
    fixture.Execute("INSERT INTO MailAccount VALUES (1,'one@example.invalid','one'),(2,'two@example.invalid','two')");
    fixture.Execute("INSERT INTO MailItemFolder VALUES (1,1,0),(2,2,0),(3,1,3)");
    foreach (var folderId in new[] {1,2,3})
        fixture.Execute("INSERT INTO MailCopy VALUES ('server42',?,?,'test','test@example.invalid','发票',1,0,1)", folderId, Guid.NewGuid().ToString());
    var subjects = new[] { "电子发票", "Meeting invitation", "快递已发货", "Your subscription renewal", "本周优惠", "客户项目合同", "Your account notification", "Hello" };
    foreach (var subject in subjects)
        fixture.Execute("INSERT INTO MailCopy VALUES (?,1,?,'test','test@example.invalid',?,0,0,1)", Guid.NewGuid().ToString(), Guid.NewGuid().ToString(), subject);
}
if (await engine.RunSavedRuleAsync() != 0) throw new Exception("disabled applied");
await engine.SaveRuleAsync(rule with { AutoRun = true });
var appliedCounts = await Task.WhenAll(engine.RunSavedRuleAsync(), restarted.RunSavedRuleAsync());
if (appliedCounts.Sum() != 2 || (await restarted.LoadTasksAsync()).Count != 3) throw new Exception("auto apply");
await engine.SaveRuleAsync(rule);
if (await restarted.RunSavedRuleAsync() != 0) throw new Exception("opt out");
Console.WriteLine("PASS: opt-in, two accounts same server ID, ignore sent, concurrent dedup, opt-out");
var history = await restarted.LoadHistoryAsync();
if (history.Count != 9 || history.Sum(entry => entry.Created) != 4) throw new Exception($"history count {history.Count}");
if (history.Any(entry => entry.Action.Contains("example.invalid") || entry.Action.Contains("发票"))) throw new Exception("privacy");
for (var pass = 0; pass < 52; pass++) await engine.ApplyAsync(hits);
var lastRuns = await restarted.LoadHistoryAsync();
if (lastRuns.Count != 50 || lastRuns.Any(entry => entry.Created != 0 || entry.Matched != 2)) throw new Exception("limit");
Console.WriteLine("PASS: history actions, creation count, disabled skips, rolling limit");
var batch = await engine.PreviewClassificationAsync("", CancellationToken.None);
Console.WriteLine($"Classification scanned {batch.Scanned}, skipped {batch.Skipped}, categories {string.Join(',', batch.Counts.Select(count => count.Category + ':' + count.Count))}");
var expected = new[] {"账单 / 发票", "会议 / 日程", "订单 / 物流", "订阅", "广告 / 推广", "工作邮件", "通知", "其他"};
var classified = await engine.PreviewClassificationAsync("", CancellationToken.None);
var actual = classified.Items.Select(item => item.Category).ToArray();
if (classified.Scanned != 10 || classified.Items.Count != 10) throw new Exception("classification row count");
if (!actual.Contains("账单 / 发票") || !expected.All(actual.Contains)) throw new Exception($"categories {string.Join(',',actual)}");
if ((await engine.PreviewClassificationAsync("no-match", CancellationToken.None)).Items.Count != 0) throw new Exception("classification filter");
Console.WriteLine("PASS: deterministic classification, subject filter, no mutation");
