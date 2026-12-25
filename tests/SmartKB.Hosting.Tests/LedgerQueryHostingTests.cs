using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Client;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;
using SmartKB.Application.Dtos;
using SmartKB.DbMigrator;
using SmartKB.Infrastructure;
using SmartKB.Infrastructure.Persistence;
using TextContentBlock = ModelContextProtocol.Protocol.TextContentBlock;

namespace SmartKB.Hosting.Tests;

[Collection("Hosting")]
[Trait("Category", "Hosting")]
public sealed class LedgerQueryHostingTests(AppHostFixture fixture)
{
    // 实际执行明细和聚合 SQL，避免测试代码自行拼接过滤片段而掩盖服务中的参数错位。
    [Fact]
    public async Task RowsAndAggregates_RespectSourceStatusAndDocumentGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDbAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var kb = new KnowledgeBase { Name = "ledger-grants", EnableLedger = true };
        var role = new Role { Name = "ledger-reader" };
        var reader = new User { Id = 7001, Username = "ledger-reader", Roles = [role] };
        var other = new User { Id = 7002, Username = "ledger-other" };
        // 让授权目标 ID 与 Indexed 的数值相同，确保错用状态参数时会实际读到受限行。
        long collisionId = (int)DocumentStatus.Indexed;
        if (!await db.Users.AnyAsync(u => u.Id == collisionId, ct))
            db.Users.Add(new User { Id = collisionId, Username = "ledger-status-owner" });
        db.Users.AddRange(reader, other);
        db.KnowledgeBases.Add(kb);
        await db.SaveChangesAsync(ct);

        AddRow(db, kb.Id, "public", "1");
        var direct = AddRow(db, kb.Id, "direct", "2");
        var byRole = AddRow(db, kb.Id, "role", "4");
        var restricted = AddRow(db, kb.Id, "restricted", "8");
        AddRow(db, kb.Id, "disabled", "16", DocumentStatus.Disabled);
        AddRow(db, kb.Id, "failed", "32", DocumentStatus.Failed);
        await db.SaveChangesAsync(ct);
        db.DocumentGrants.AddRange(
            new KbDocumentGrant { DocumentId = direct.Id, UserId = reader.Id },
            new KbDocumentGrant { DocumentId = byRole.Id, RoleId = role.Id },
            new KbDocumentGrant { DocumentId = restricted.Id, UserId = collisionId });
        await db.SaveChangesAsync(ct);

        var service = new LedgerQueryService(new LedgerStore(db), new UserStore(db));
        await CheckAsync(new ToolCaller(other.Id, false), ["public"], 1m);
        await CheckAsync(new ToolCaller(reader.Id, false), ["direct", "public", "role"], 7m);
        await CheckAsync(new ToolCaller(other.Id, true), ["direct", "public", "restricted", "role"], 15m);
        await CheckAsync(null, ["direct", "public", "restricted", "role"], 15m);

        async Task CheckAsync(ToolCaller? caller, string[] expected, decimal sum)
        {
            LedgerFilter[] filters = [new("category", "eq", "sample")];
            var rows = await service.QueryAsync(kb.Id, filters, caller: caller, ct: ct);
            var result = await service.AggregateAsync(kb.Id, filters, "sum", "amount", caller, ct);
            Assert.Equal(expected, rows.Select(row => row["name"]).Order(StringComparer.Ordinal));
            Assert.Equal(expected.Length, result.Rows);
            Assert.Equal(sum, result.Sum);
        }
    }

    [Theory]
    [InlineData("gt", "10", 10)]
    [InlineData("gte", "0.5,10", 10.5)]
    [InlineData("lt", "-2", -2)]
    [InlineData("lte", "-2,0.5", -1.5)]
    public async Task NumericComparisons_FilterRowsAndAggregates(string op, string expected, double sum)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDbAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var kb = new KnowledgeBase { Name = "ledger-numeric", EnableLedger = true };
        db.KnowledgeBases.Add(kb);
        await db.SaveChangesAsync(ct);
        foreach (var amount in new[] { "-2", "0.5", "10", "待定" })
            AddRow(db, kb.Id, amount, amount);
        await db.SaveChangesAsync(ct);

        var service = new LedgerQueryService(new LedgerStore(db), new UserStore(db));
        LedgerFilter[] filters = [new("category", "eq", "sample"), new("amount", op, ".5")];
        var rows = await service.QueryAsync(kb.Id, filters, ct: ct);
        var result = await service.AggregateAsync(kb.Id, filters, "sum", "amount", ct: ct);
        Assert.Equal(expected.Split(','), rows.Select(row => row["amount"]).Order(StringComparer.Ordinal));
        Assert.Equal(rows.Count, result.Rows);
        Assert.Equal((decimal)sum, result.Sum);
    }

    // 同一 JWT 先被拒绝，授权后重新调用。验证 MCP 明细与合计使用相同的可见行和数值边界。
    [Fact]
    public async Task McpQueryLedger_EnforcesGrantsAndNumericFiltersForRowsAndSums()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await OpenDbAsync(ct);
        var name = $"ledger-{Guid.NewGuid():N}";
        var password = Guid.NewGuid().ToString("N");
        var role = await db.Roles.SingleAsync(r => r.Name == SystemRoles.NormalUser, ct);
        var reader = new User { Username = name, PasswordHash = BCrypt.Net.BCrypt.HashPassword(password), Roles = [role] };
        var kb = new KnowledgeBase { Name = name, EnableLedger = true };
        db.Users.Add(reader);
        db.KnowledgeBases.Add(kb);
        await db.SaveChangesAsync(ct);
        try
        {
            AddRow(db, kb.Id, "public", "-2");
            var direct = AddRow(db, kb.Id, "direct", "0.5");
            var byRole = AddRow(db, kb.Id, "role", "10");
            var restricted = AddRow(db, kb.Id, "restricted", "100");
            AddRow(db, kb.Id, "disabled", "200", DocumentStatus.Disabled);
            AddRow(db, kb.Id, "failed", "300", DocumentStatus.Failed);
            AddRow(db, kb.Id, "pending", "待定");
            await db.SaveChangesAsync(ct);
            var adminRoleId = await db.Roles.Where(r => r.Name == SystemRoles.Admin).Select(r => r.Id).SingleAsync(ct);
            db.DocumentGrants.AddRange(
                new KbDocumentGrant { DocumentId = direct.Id, UserId = reader.Id },
                new KbDocumentGrant { DocumentId = byRole.Id, RoleId = role.Id },
                new KbDocumentGrant { DocumentId = restricted.Id, RoleId = adminRoleId });
            await db.SaveChangesAsync(ct);

            using var api = fixture.App.CreateHttpClient("api", "http");
            using var login = await api.PostAsJsonAsync("/api/auth/login", new { username = name, password }, ct);
            login.EnsureSuccessStatusCode();
            var auth = await login.Content.ReadFromJsonAsync<LoginResponse>(ct);
            var transport = new HttpClientTransport(new HttpClientTransportOptions
            {
                Endpoint = new Uri(api.BaseAddress!, "/mcp"),
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = $"Bearer {auth!.Token}" }
            });
            await using var client = await McpClient.CreateAsync(transport, cancellationToken: ct);
            Assert.Equal($"错误：无权访问知识库 {kb.Id}", await QueryAsync("gte"));
            Assert.Equal($"错误：无权访问知识库 {kb.Id}", await QueryAsync("gte", sum: true));
            db.Permissions.Add(new KbPermission { KbId = kb.Id, UserId = reader.Id, Level = PermissionLevel.Read });
            await db.SaveChangesAsync(ct);

            await CheckAsync("gt", ["role"], "10");
            await CheckAsync("gte", ["direct", "role"], "10.5");
            await CheckAsync("lt", ["public"], "-2");
            await CheckAsync("lte", ["direct", "public"], "-1.5");

            async Task CheckAsync(string op, string[] names, string total)
            {
                var rows = await QueryAsync(op);
                Assert.StartsWith($"共 {names.Length} 行", rows);
                foreach (var expected in names) Assert.Contains(expected, rows);
                Assert.Equal($"字段「amount」在 {names.Length} 行上的合计为 {total}", await QueryAsync(op, sum: true));
            }

            async Task<string> QueryAsync(string op, bool sum = false)
            {
                var arguments = new Dictionary<string, object?>
                {
                    ["kb_id"] = kb.Id,
                    ["filters"] = JsonSerializer.Serialize(new[] { new { field = "amount", op, value = 0.5m } })
                };
                if (sum)
                {
                    arguments["aggregate"] = "sum";
                    arguments["aggregate_field"] = "amount";
                }
                var result = await client.CallToolAsync("query_ledger", arguments, cancellationToken: ct);
                Assert.NotEqual(true, result.IsError);
                return Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
            }
        }
        finally
        {
            // API 使用独立连接，需要提交样本。只清理本次生成的知识库和用户。
            await db.Documents.Where(d => d.KbId == kb.Id).ExecuteDeleteAsync(CancellationToken.None);
            await db.KnowledgeBases.Where(k => k.Id == kb.Id).ExecuteDeleteAsync(CancellationToken.None);
            await db.Users.Where(u => u.Id == reader.Id).ExecuteDeleteAsync(CancellationToken.None);
        }
    }

    private async Task<SmartKbDbContext> OpenDbAsync(CancellationToken ct)
    {
        var connection = await fixture.App.GetConnectionStringAsync("smartkb", ct);
        return new SmartKbDbContext(DatabaseMigrator.Options(connection!));
    }

    private static KbDocument AddRow(SmartKbDbContext db, long kbId, string name, string amount,
        DocumentStatus status = DocumentStatus.Indexed)
    {
        var document = new KbDocument { KbId = kbId, FileName = name + ".xlsx", Status = status };
        db.LedgerRows.Add(new KbLedgerRow
        {
            KbId = kbId, SourceDocument = document,
            RowDataJson = JsonSerializer.Serialize(new { category = "sample", name, amount })
        });
        return document;
    }
}
