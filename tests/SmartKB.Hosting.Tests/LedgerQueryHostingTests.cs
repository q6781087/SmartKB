using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Domain.Enums;
using SmartKB.AI.Retrieval;
using SmartKB.AI.Tools;
using SmartKB.DbMigrator;
using SmartKB.Infrastructure;
using SmartKB.Infrastructure.Persistence;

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
