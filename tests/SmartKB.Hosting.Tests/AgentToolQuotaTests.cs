using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.Testing;
using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using SmartKB.Abstractions.Domain.Entities;
using SmartKB.Abstractions.Tools;
using SmartKB.Application.Dtos;
using SmartKB.Infrastructure;

namespace SmartKB.Hosting.Tests;

[Collection("Hosting")]
[Trait("Category", "Hosting")]
public sealed class AgentToolQuotaTests(AppHostFixture fixture)
{
    // 仅剩一个名额时，并发创建、编辑和启用工具的请求中只能有一个成功。
    [Fact]
    public async Task ConcurrentToolWrites_AllowOnlyOneRequestForLastSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.App.CreateHttpClient("api", "http");
        using var login = await client.PostAsJsonAsync("/api/auth/login",
            new { username = "admin", password = AppHostFixture.AdminPassword }, ct);
        login.EnsureSuccessStatusCode();
        var auth = await login.Content.ReadFromJsonAsync<LoginResponse>(ct);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auth!.Token);

        var connection = await fixture.App.GetConnectionStringAsync("smartkb", ct);
        var options = new DbContextOptionsBuilder<SmartKbDbContext>()
            .UseNpgsql(connection, o => o.UseVector()).Options;
        await using var db = new SmartKbDbContext(options);
        const string path = "/api/agent-tools";
        const int limit = ToolPolicy.MaxEnabledTools;
        var prefix = $"quota_{Guid.NewGuid():N}_";
        var seed = Enumerable.Range(0, limit + 2).Select(i => new AgentTool
        {
            Name = prefix + i, DisplayName = "配额测试", Description = "查询设备", Enabled = i < limit - 1,
            UrlTemplate = "https://erp.internal/api/ping", ParametersJson = "[]"
        }).ToArray();
        var candidates = seed.TakeLast(3).ToArray();
        var create = new AgentToolUpsertDto(prefix + "new", "查询设备", "查询设备详情", "GET",
            "https://erp.internal/api/ping", null, "[]", null, null, null, null, 8, 4000, true, 0);
        var enabled = new { enabled = true };
        var tools = db.AgentTools.Where(t => t.Name.StartsWith(prefix));
        try
        {
            db.AgentTools.AddRange(seed);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
            Assert.Equal(limit - 1, await db.AgentTools.CountAsync(t => t.Enabled, ct));

            // SHARE 允许读配额，阻塞 INSERT/UPDATE。等全部请求到达数据库再放行，
            // 避免仅靠 Task.WhenAll 时请求恰好串行而漏掉竞态。
            await using var gate = await db.Database.BeginTransactionAsync(ct);
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE sys_agent_tools IN SHARE MODE", ct);
            var writes = new[]
            {
                client.PostAsJsonAsync(path, create, ct),
                client.PutAsJsonAsync($"{path}/{candidates[0].Id}", create with { Name = candidates[0].Name }, ct),
                client.PatchAsJsonAsync($"{path}/{candidates[1].Id}/enabled", enabled, ct),
                client.PatchAsJsonAsync($"{path}/{candidates[2].Id}/enabled", enabled, ct)
            };
            var waiting = 0;
            try
            {
                var elapsed = Stopwatch.StartNew();
                while (elapsed.Elapsed < TimeSpan.FromSeconds(15) && !writes.Any(task => task.IsCompleted))
                {
                    waiting = await db.Database.SqlQueryRaw<int>("""
                        SELECT count(DISTINCT pid)::int AS "Value" FROM pg_locks
                        WHERE database = (SELECT oid FROM pg_database WHERE datname = current_database())
                          AND NOT granted AND (relation = 'sys_agent_tools'::regclass OR locktype = 'advisory')
                        """).SingleAsync(ct);
                    if (waiting == writes.Length) break;
                    await Task.Delay(25, ct);
                }
            }
            finally
            {
                await gate.RollbackAsync(CancellationToken.None);
            }

            var responses = await Task.WhenAll(writes);
            try
            {
                Assert.Equal(writes.Length, waiting);
                Assert.Equal(limit, await db.AgentTools.CountAsync(t => t.Enabled, ct));
                Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
                // 被拒绝的创建不能留下新行，编辑也不能只改了名称而未启用。
                Assert.Equal(responses[0].IsSuccessStatusCode, await tools.AnyAsync(t => t.Name == create.Name, ct));
                var edited = await tools.AsNoTracking().SingleAsync(t => t.Id == candidates[0].Id, ct);
                Assert.Equal(responses[1].IsSuccessStatusCode, edited.Enabled);
                Assert.Equal(edited.Enabled ? create.DisplayName : candidates[0].DisplayName, edited.DisplayName);
                foreach (var rejected in responses.Where(r => r.StatusCode != HttpStatusCode.OK))
                {
                    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
                    var problem = await rejected.Content.ReadFromJsonAsync<JsonElement>(ct);
                    Assert.Contains($"同时启用的工具最多 {limit} 个", problem.GetProperty("message").GetString());
                }
            }
            finally
            {
                foreach (var response in responses) response.Dispose();
            }

            // 满额时允许重复启用自己，停用后可立即复用释放的名额。
            using var repeat = await client.PatchAsJsonAsync($"{path}/{seed[0].Id}/enabled", enabled, ct);
            repeat.EnsureSuccessStatusCode();
            using var disable = await client.PatchAsJsonAsync($"{path}/{seed[0].Id}/enabled", new { enabled = false }, ct);
            disable.EnsureSuccessStatusCode();
            var next = await tools.FirstAsync(t => !t.Enabled && t.Id != seed[0].Id, ct);
            using var retry = await client.PatchAsJsonAsync($"{path}/{next.Id}/enabled", enabled, ct);
            retry.EnsureSuccessStatusCode();
            Assert.Equal(limit, await tools.CountAsync(t => t.Enabled, ct));
        }
        finally
        {
            await tools.ExecuteDeleteAsync(CancellationToken.None);
        }
    }
}
