using System.Text.Json;
using HandlerR.Abstractions;
using SmartKB.Application.Common;
using SmartKB.Application.Dtos;
using SmartKB.Application.Features.AgentTools;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Tests.AgentTools;

/// <summary>工具管理命令：保存校验、唯一名、白名单、启停配额、缓存失效与试运行闭环</summary>
public class AgentToolCommandTests
{
    private static AgentToolUpsertDto Dto(
        string name = "query_device",
        string url = "https://erp.internal/api/device/{device_no}",
        bool enabled = true) => new(
        name, "设备状态", "按设备编号查询当前状态", "GET", url, null,
        "[{\"name\":\"device_no\",\"type\":\"string\",\"description\":\"设备编号\",\"required\":true,\"location\":\"path\"}]",
        null, null, null, null, 8, 4000, enabled, 0);

    // 创建和更新共用字段校验且失败不写入。
    [Fact]
    public async Task CreateAndUpdate_ShareValidationAndSkipInvalidWrites()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var invalid = Dto() with { DisplayName = " ", ParametersJson = new string('x', 8001), AllowedKbIds = [0] };
        var create = await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(invalid), ct));
        Assert.Contains(create.Errors, e => e.Identifier == "DisplayName");
        Assert.Contains(create.Errors, e => e.Identifier == "ParametersJson");
        Assert.Contains(create.Errors, e => e.Identifier == "AllowedKbIds");
        Assert.Empty(await scope.Sender.SendAsync(new ListAgentToolsQuery(), ct));

        var created = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);
        var update = await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new UpdateAgentToolCommand(created.Id, invalid), ct));
        Assert.Equal(create.Errors.ToArray(), update.Errors.ToArray());
        var saved = await scope.Sender.SendAsync(new GetAgentToolQuery(created.Id), ct);
        Assert.Equal(created.DisplayName, saved.DisplayName);
        Assert.Empty(saved.AllowedKbIds);
    }

    // 试运行拒绝缺失参数并复核数据库中的工具定义。
    [Fact]
    public async Task TrialRun_RejectsMissingArgumentsAndRechecksStoredDefinition()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var created = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);
        var error = await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new TestAgentToolCommand(new(created.Id, null!)), ct));
        Assert.Equal("Arguments", Assert.Single(error.Errors).Identifier);

        var entity = await scope.Db.AgentTools.FindAsync([created.Id], ct);
        entity!.UrlTemplate = "/relative";
        await scope.Db.SaveChangesAsync(ct);
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new TestAgentToolCommand(new(created.Id, [])), ct));
    }

    // 非法配置在保存时被拦住。
    [Fact]
    public async Task Save_RejectsInvalidToolConfiguration()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(url: "/relative/api/{device_no}")), ct));

        await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: "search_knowledge")), ct));

        await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: " query_ledger ")), ct));

        // 大小写变体同样撞保留名（OrdinalIgnoreCase，不能被大小写绕过）
        await Assert.ThrowsAsync<RequestValidationException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: "SEARCH_KNOWLEDGE")), ct));

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(url: "https://erp.internal/api/{undeclared}")), ct));
    }

    // 主机白名单由部署配置强制。
    [Fact]
    public async Task ToolHost_EnforcesConfiguredAllowlist()
    {
        using var scope = new CqrsTestScope("erp.internal");
        var ct = TestContext.Current.CancellationToken;
        var ok = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);
        Assert.Equal("query_device", ok.Name);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: "other_tool", url: "https://evil.example.com/api/{device_no}")), ct));
    }

    // 同名工具不可重复。
    [Fact]
    public async Task Create_RejectsDuplicateToolNames()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);
        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: "query_device")), ct));
    }

    // 保存后注册表立即生效，停用删除均失效缓存。
    [Fact]
    public async Task Registry_ReflectsSavesDisablesAndDeletesImmediately()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var created = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);

        var loaded = await scope.Registry.GetEnabledAsync(ct);
        Assert.Single(loaded);
        Assert.Equal("query_device", loaded[0].Name);

        await scope.Sender.SendAsync(new SetAgentToolEnabledCommand(created.Id, false), ct);
        Assert.Empty(await scope.Registry.GetEnabledAsync(ct));

        await scope.Sender.SendAsync(new SetAgentToolEnabledCommand(created.Id, true), ct);
        Assert.Single(await scope.Registry.GetEnabledAsync(ct));

        await scope.Sender.SendAsync(new DeleteAgentToolCommand(created.Id), ct);
        Assert.Empty(await scope.Registry.GetEnabledAsync(ct));
    }

    // 坏配置直接改库也只跳过该工具，不影响其他工具。
    [Fact]
    public async Task Registry_SkipsOnlyInvalidStoredDefinitions()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        scope.Db.AgentTools.Add(new AgentTool
        {
            Name = "bad_tool", DisplayName = "坏的", Description = "坏配置",
            HttpMethod = "GET", UrlTemplate = "https://erp.internal/api/{missing}",
            ParametersJson = "[]", Enabled = true
        });
        scope.Db.AgentTools.Add(new AgentTool
        {
            Name = "bad_parameters", DisplayName = "坏参数", Description = "数组元素不是对象",
            HttpMethod = "GET", UrlTemplate = "https://erp.internal/api/ping",
            ParametersJson = "[null]", Enabled = true
        });
        scope.Db.AgentTools.Add(new AgentTool
        {
            Name = "good_tool", DisplayName = "好的", Description = "正常配置",
            HttpMethod = "GET", UrlTemplate = "https://erp.internal/api/ping",
            ParametersJson = "[]", Enabled = true
        });
        await scope.Db.SaveChangesAsync(ct);

        var loaded = await scope.Registry.GetEnabledAsync(ct);
        Assert.Single(loaded);
        Assert.Equal("good_tool", loaded[0].Name);
    }

    // 启用数量有上限。
    [Fact]
    public async Task EnableTool_RejectsRequestsOverQuota()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        for (var i = 0; i < ToolPolicy.MaxEnabledTools; i++)
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: $"tool_{i}")), ct);

        await Assert.ThrowsAsync<BusinessRuleException>(async () =>
            await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto(name: "one_too_many")), ct));
    }

    // 试运行返回上游结果且能回读编辑。
    [Fact]
    public async Task TrialRun_ReturnsUpstreamResultAndReadsBackEdits()
    {
        using var scope = new CqrsTestScope();
        var ct = TestContext.Current.CancellationToken;
        var created = await scope.Sender.SendAsync(new CreateAgentToolCommand(Dto()), ct);

        var args = new Dictionary<string, JsonElement>
        {
            ["device_no"] = JsonSerializer.SerializeToElement("D-1")
        };
        var result = await scope.Sender.SendAsync(new TestAgentToolCommand(new AgentToolTestDto(created.Id, args)), ct);
        Assert.True(result.Success);
        Assert.Equal("模拟上游返回", result.Output);

        var updated = await scope.Sender.SendAsync(new UpdateAgentToolCommand(created.Id, Dto() with
        {
            DisplayName = "新名称", MaxResponseChars = 2000
        }), ct);
        Assert.Equal("新名称", updated.DisplayName);
        Assert.Equal(2000, updated.MaxResponseChars);
    }

    // 密钥状态只显示是否已配置，不回显值。
    [Fact]
    public async Task CredentialStatus_ReportsPresenceWithoutRevealingValue()
    {
        var env = $"SMARTKB_TEST_{Guid.NewGuid():N}";
        var marker = Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(env, marker);
        try
        {
            using var scope = new CqrsTestScope();
            var ct = TestContext.Current.CancellationToken;
            var dto = Dto() with { AuthHeaderName = "X-Api-Key", AuthEnvVar = env };
            var created = await scope.Sender.SendAsync(new CreateAgentToolCommand(dto), ct);

            Assert.True(created.SecretConfigured);
            Assert.DoesNotContain(marker, JsonSerializer.Serialize(created));
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
    }
}
