using ClosedXML.Excel;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.AI.Parsing;
using SmartKB.Application.Common;
using SmartKB.Application.Features.Settings;
using SmartKB.Application.Services;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.Documents;

/// <summary>对话历史的取法：条数由调用方决定、按时间顺序、开头多余的助手消息丢弃</summary>
public class ChatHistoryTests
{
    private static async Task<(ChatService Chat, long SessionId)> SetupAsync(int turns)
    {
        var db = TestDb.Create();
        var session = new ChatSession { UserId = 1 };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync();

        var chat = new ChatService(new ChatStore(db));
        for (var i = 1; i <= turns; i++)
        {
            await chat.AddUserMessageAsync(1, session.Id, $"问{i}");
            await chat.SaveAssistantMessageAsync(session.Id, $"答{i}", null);
        }
        return (chat, session.Id);
    }

    [Fact]
    public async Task 按时间顺序返回_默认最近8条()
    {
        var (chat, sessionId) = await SetupAsync(turns: 6);

        var history = await chat.GetHistoryAsync(sessionId);

        Assert.Equal(["问3", "答3", "问4", "答4", "问5", "答5", "问6", "答6"],
            history.Select(h => h.Content).ToList());
        Assert.Equal(ChatMessageRole.User, history[0].Role);
        Assert.Equal(ChatMessageRole.Assistant, history[1].Role);
    }

    [Fact]
    public async Task 条数由调用方指定_不再写死()
    {
        var (chat, sessionId) = await SetupAsync(turns: 6);

        var history = await chat.GetHistoryAsync(sessionId, 4);

        Assert.Equal(["问5", "答5", "问6", "答6"], history.Select(h => h.Content).ToList());
    }

    [Fact]
    public async Task 失败轮次_问和答之间夹着占位回答_顺序仍然正确()
    {
        var db = TestDb.Create();
        var session = new ChatSession { UserId = 1 };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var chat = new ChatService(new ChatStore(db));
        await chat.AddUserMessageAsync(1, session.Id, "问题A");
        await chat.SaveAssistantMessageAsync(session.Id, "（本次回答未完成，请重新提问）", null);
        await chat.AddUserMessageAsync(1, session.Id, "问题A");
        await chat.SaveAssistantMessageAsync(session.Id, "答A", null);

        var history = await chat.GetHistoryAsync(session.Id);

        // 一问一答成对，不再出现两条连续的用户消息
        Assert.Equal([ChatMessageRole.User, ChatMessageRole.Assistant, ChatMessageRole.User, ChatMessageRole.Assistant],
            history.Select(h => h.Role).ToList());
    }

    [Fact]
    public async Task 以助手消息开头的截断结果_丢掉开头的助手消息()
    {
        var db = TestDb.Create();
        var session = new ChatSession { UserId = 1 };
        db.ChatSessions.Add(session);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var chat = new ChatService(new ChatStore(db));
        await chat.AddUserMessageAsync(1, session.Id, "问1");
        await chat.SaveAssistantMessageAsync(session.Id, "答1", null);
        await chat.AddUserMessageAsync(1, session.Id, "问2");
        await chat.SaveAssistantMessageAsync(session.Id, "答2", null);

        // 只取 3 条时，最早的那条是"答1"，它对应的提问不在历史里
        var history = await chat.GetHistoryAsync(session.Id, 3);

        Assert.Equal(["问2", "答2"], history.Select(h => h.Content).ToList());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    [InlineData(9999)]
    public async Task 越界的条数_被限制在合理范围(int take)
    {
        var (chat, sessionId) = await SetupAsync(turns: 6);

        var history = await chat.GetHistoryAsync(sessionId, take);

        // 不抛异常即可：取到一条助手消息时，按规则丢掉后可能为空
        Assert.InRange(history.Count, 0, 100);
    }
}

/// <summary>Excel 日期单元格入库时统一成 ISO 格式</summary>
public class XlsxDateParsingTests
{
    [Fact]
    public async Task 日期单元格_输出ISO格式_不跟显示格式走()
    {
        var path = Path.Combine(Path.GetTempPath(), $"smartkb-date-{Guid.NewGuid():N}.xlsx");
        try
        {
            using (var workbook = new XLWorkbook())
            {
                var sheet = workbook.Worksheets.Add("台账");
                sheet.Cell(1, 1).Value = "合同编号";
                sheet.Cell(1, 2).Value = "签订日期";
                sheet.Cell(1, 3).Value = "金额";

                sheet.Cell(2, 1).Value = "HT-001";
                sheet.Cell(2, 2).Value = new DateTime(2026, 1, 5);
                sheet.Cell(2, 3).Value = 100;

                sheet.Cell(3, 1).Value = "HT-002";
                sheet.Cell(3, 2).Value = new DateTime(2026, 3, 8, 9, 30, 0);
                sheet.Cell(3, 3).Value = 2500.5;

                workbook.SaveAs(path);
            }

            var parsed = await new XlsxDocumentParser().ParseAsync(path, TestContext.Current.CancellationToken);

            var rows = Assert.IsType<List<Dictionary<string, string>>>(parsed.LedgerRows);
            Assert.Equal(2, rows.Count);
            Assert.Equal("2026-01-05", rows[0]["签订日期"]);
            Assert.Equal("2026-03-08 09:30:00", rows[1]["签订日期"]);
            // 非日期单元格不受影响
            Assert.Equal("HT-001", rows[0]["合同编号"]);
            Assert.Equal("100", rows[0]["金额"]);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void 只有时间的单元格_只输出时间()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("排班");
        var cell = sheet.Cell(1, 1);
        cell.Value = new DateTime(1899, 12, 30, 14, 5, 0);

        Assert.Equal("14:05:00", XlsxDocumentParser.ReadCell(cell));
    }

    [Fact]
    public void 文本单元格_原样去空白()
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add("s");
        sheet.Cell(1, 1).Value = "  待定  ";

        Assert.Equal("待定", XlsxDocumentParser.ReadCell(sheet.Cell(1, 1)));
    }
}

/// <summary>配置中心新增的两个配置项</summary>
public class ContextSettingsTests
{
    private static Dictionary<string, System.Text.Json.JsonElement> O(params (string Key, string Json)[] pairs) =>
        pairs.ToDictionary(
            p => p.Key,
            p => System.Text.Json.JsonDocument.Parse(p.Json).RootElement.Clone(),
            StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void 历史条数_覆盖生效并夹到2到20之间()
    {
        var s = SettingsService.Apply(RagDefaults.Instance, O(("rag.history_messages", "16")));
        Assert.Equal(16, s.HistoryMessages);

        var tooBig = SettingsService.Apply(RagDefaults.Instance, O(("rag.history_messages", "999")));
        Assert.Equal(20, tooBig.HistoryMessages);

        var tooSmall = SettingsService.Apply(RagDefaults.Instance, O(("rag.history_messages", "0")));
        Assert.Equal(2, tooSmall.HistoryMessages);

        var bad = SettingsService.Apply(RagDefaults.Instance, O(("rag.history_messages", "\"很多\"")));
        Assert.Equal(8, bad.HistoryMessages); // 类型不符回退默认
    }

    [Fact]
    public void 追问改写开关_默认开启_可关闭()
    {
        Assert.True(RagDefaults.Instance.QueryRewriteEnabled);

        var off = SettingsService.Apply(RagDefaults.Instance, O(("rag.query_rewrite_enabled", "false")));
        Assert.False(off.QueryRewriteEnabled);

        var bad = SettingsService.Apply(RagDefaults.Instance, O(("rag.query_rewrite_enabled", "0")));
        Assert.True(bad.QueryRewriteEnabled); // bool 只认 true/false
    }

    [Fact]
    public void 两项都在后台可配置清单里()
    {
        var keys = RagDefaults.Descriptors.Select(d => d.Key).ToList();

        Assert.Contains("rag.history_messages", keys);
        Assert.Contains("rag.query_rewrite_enabled", keys);
        Assert.All(RagDefaults.Descriptors.Where(d => d.Key is "rag.history_messages" or "rag.query_rewrite_enabled"),
            d => Assert.Equal("retrieval", d.Group));
    }

    [Fact]
    public void 默认值与生效值一致()
    {
        Assert.Equal(8, SettingsService.DefaultValue("rag.history_messages", RagDefaults.Instance).GetInt32());
        Assert.True(SettingsService.DefaultValue("rag.query_rewrite_enabled", RagDefaults.Instance).GetBoolean());
    }

    [Fact]
    public async Task 更新_越界的历史条数被拒绝()
    {
        using var scope = new CqrsTestScope(isAdmin: true);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.history_messages", "999"))), TestContext.Current.CancellationToken));
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.query_rewrite_enabled", "\"yes\""))), TestContext.Current.CancellationToken));

        var saved = await scope.Sender.SendAsync(new UpdateSettingsCommand(O(("rag.history_messages", "12"), ("rag.query_rewrite_enabled", "false"))), TestContext.Current.CancellationToken);
        Assert.Equal(12, saved.HistoryMessages);
        Assert.False(saved.QueryRewriteEnabled);
    }
}
