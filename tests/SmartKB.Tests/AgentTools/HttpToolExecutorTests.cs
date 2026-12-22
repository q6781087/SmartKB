using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging.Abstractions;
using SmartKB.AI.Tools;

namespace SmartKB.Tests.AgentTools;

/// <summary>
/// 执行器安全边界回归：host 固定、密钥只从环境变量取且不回显、响应截断、失败降级。
/// 全部走内存 HttpMessageHandler，不需要真实网络或数据库。
/// </summary>
public class HttpToolExecutorTests
{
    private sealed record Captured(string Method, string Url, string Headers, string? Body);

    private sealed class RecordingHandler(
        Func<HttpRequestMessage, HttpResponseMessage> respond,
        TimeSpan? delay = null) : HttpMessageHandler
    {
        public Captured? Last { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = new Captured(
                request.Method.Method,
                request.RequestUri!.ToString(),
                string.Join(";", request.Headers.Select(h => $"{h.Key}={string.Join(",", h.Value)}")),
                request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken));
            if (delay is { } d) await Task.Delay(d, cancellationToken);
            return respond(request);
        }
    }

    private sealed class FakeFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private static AgentToolDefinition Def(
        string? authHeader = null, string? authEnv = null, string? prefix = null,
        string? authQueryParam = null,
        int maxChars = 4000, int timeout = 8, string method = "GET",
        IReadOnlyList<ToolParameter>? ps = null, string? body = null) => new(
            1, "query_device", "设备状态", "按编号查设备状态",
            method,
            method == "GET"
                ? "https://erp.internal/api/device/{device_no}?year={year}"
                : "https://erp.internal/api/query",
            body,
            ps ?? [new ToolParameter("device_no", "string", "设备编号", true, "path"),
                   new ToolParameter("year", "string", "年份", false, "query")],
            authHeader, authEnv, prefix, authQueryParam, timeout, maxChars);

    private static (HttpToolExecutor Executor, RecordingHandler Handler) New(
        Func<HttpRequestMessage, HttpResponseMessage> respond, TimeSpan? delay = null)
    {
        var handler = new RecordingHandler(respond, delay);
        var executor = new HttpToolExecutor(
            new FakeFactory(new HttpClient(handler)), NullLogger<HttpToolExecutor>.Instance);
        return (executor, handler);
    }

    private static HttpResponseMessage Json(string text, HttpStatusCode code = HttpStatusCode.OK) =>
        new(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] pairs) =>
        pairs.ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal);

    // 参数被 URL 编码且主机不被改写。
    [Fact]
    public async Task UrlEncoding_PreservesTargetHost()
    {
        var (executor, handler) = New(_ => Json("{\"status\":\"运行\"}"));
        var result = await executor.InvokeDetailedAsync(Def(), Args(
            ("device_no", "evil.example.com/../../admin?x=1"), ("year", "2025")), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("运行", result.Output);
        Assert.StartsWith("https://erp.internal/", handler.Last!.Url);
        Assert.DoesNotContain("evil.example.com", new Uri(handler.Last.Url).Host);
        Assert.Contains("year=2025", handler.Last.Url);
    }

    // 缺少必填参数直接返回可读错误且不发请求。
    [Fact]
    public async Task MissingRequiredArgument_ReturnsErrorWithoutSendingRequest()
    {
        var (executor, handler) = New(_ => Json("{}"));
        var result = await executor.InvokeDetailedAsync(Def(), Args(), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("device_no", result.Output);
        Assert.Contains("缺少必填参数", result.Output);
        Assert.Null(handler.Last);
    }

    // 类型不匹配时提示收到的值，并与缺少参数的错误区分。
    [Fact]
    public async Task TypeMismatch_ReportsReceivedValueInsteadOfMissingArgument()
    {
        var (executor, handler) = New(_ => Json("{}"));
        var ps = new[] { new ToolParameter("device_no", "integer", "设备编号", true, "path"),
                         new ToolParameter("year", "integer", "年份", false, "query") };
        var result = await executor.InvokeDetailedAsync(Def(ps: ps),
            Args(("device_no", JsonElement.Parse("3.14"))), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("类型不符", result.Output);
        Assert.Contains("整数", result.Output);
        Assert.Contains("3.14", result.Output);      // 回显收到的值，模型才知道给错了什么
        Assert.DoesNotContain("缺少必填参数", result.Output); // 不再和缺失混为一谈
        Assert.Null(handler.Last);                    // 没发请求
    }

    // 类型不符的非必填参数被忽略，不阻塞调用。
    [Fact]
    public async Task InvalidOptionalArgument_IsIgnoredWithoutBlockingExecution()
    {
        var (executor, handler) = New(_ => Json("{\"ok\":true}"));
        var ps = new[] { new ToolParameter("device_no", "string", "设备编号", true, "path"),
                         new ToolParameter("year", "integer", "年份", false, "query") };
        var result = await executor.InvokeDetailedAsync(Def(ps: ps),
            Args(("device_no", "D-1"), ("year", JsonElement.Parse("3.14"))), TestContext.Current.CancellationToken);

        Assert.True(result.Success);                  // 非必填给错类型：跳过该参数，调用照常
        Assert.DoesNotContain("3.14", handler.Last!.Url);
        Assert.EndsWith("year=", handler.Last.Url);   // 占位符替换为空值
    }

    // Query 凭据从环境变量取值追加到查询串，且不回显。
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task QueryCredentials_UseEnvironmentSecretWithoutEchoingIt(string? authHeader)
    {
        const string env = "SMARTKB_TEST_TOOL_QUERY_TOKEN";
        const string secret = "q-secret-42";
        Environment.SetEnvironmentVariable(env, secret);
        try
        {
            var (executor, handler) = New(_ => Json("{\"ok\":true}"));
            var result = await executor.InvokeDetailedAsync(Def(authHeader: authHeader, authEnv: env, authQueryParam: "token"),
                Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

            Assert.True(result.Success);
            Assert.Contains($"token={secret}", handler.Last!.Url);   // 密钥追加到了查询串
            Assert.Contains("/device/D-1", handler.Last.Url);        // path 参数走原位置
            Assert.DoesNotContain(secret, result.Output);            // 密钥绝不进返回文本
            Assert.DoesNotContain("Authorization", handler.Last.Headers); // query 凭据方式不带鉴权头
            Assert.DoesNotContain(secret, handler.Last.Headers);
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
    }

    // Query 凭据与未规范化的空白请求头同时配置，拒绝发送。
    [Fact]
    public async Task QueryCredentials_RejectUnnormalizedBlankHeaderBeforeSending()
    {
        var (executor, handler) = New(_ => Json("{}"));
        var definition = Def(authHeader: "  ", authEnv: "SMARTKB_TEST_TOOL_QUERY_TOKEN", authQueryParam: "token");
        var result = await executor.InvokeDetailedAsync(definition,
            Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("鉴权方式二选一", result.Output);
        Assert.Null(handler.Last);
    }

    // Query 凭据的值经过 URL 编码。
    [Fact]
    public async Task QueryCredentials_EncodeSecretInUrl()
    {
        const string env = "SMARTKB_TEST_TOOL_QUERY_TOKEN2";
        Environment.SetEnvironmentVariable(env, "a b&c=d");
        try
        {
            var (executor, handler) = New(_ => Json("{\"ok\":true}"));
            var result = await executor.InvokeDetailedAsync(Def(authEnv: env, authQueryParam: "token"),
                Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

            Assert.True(result.Success);
            // 用转义形式检查（Uri.ToString 会把 %20 显示成空格，不能直接比）
            var query = new Uri(handler.Last!.Url).GetComponents(UriComponents.Query, UriFormat.UriEscaped);
            Assert.Contains("token=a%20b%26c%3Dd", query); // 编码后不改变查询串结构
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
    }

    // Query 凭据环境变量缺失，明确报错且不发请求。
    [Fact]
    public async Task MissingQuerySecret_ReturnsErrorWithoutSendingRequest()
    {
        var (executor, handler) = New(_ => Json("{}"));
        var result = await executor.InvokeDetailedAsync(Def(authEnv: "SMARTKB_MISSING_QUERY_TOKEN_XYZ", authQueryParam: "token"),
            Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("SMARTKB_MISSING_QUERY_TOKEN_XYZ", result.Output); // 变量名可以提示，值永远不会
        Assert.Null(handler.Last);
    }

    // 密钥取自环境变量，请求头正确，但绝不回显到结果。
    [Fact]
    public async Task AuthHeader_UsesEnvironmentSecretWithoutEchoingIt()
    {
        const string env = "SMARTKB_TEST_TOOL_TOKEN";
        const string secret = "super-secret-42";
        Environment.SetEnvironmentVariable(env, secret);
        try
        {
            var (executor, handler) = New(_ => Json("{\"ok\":true}"));
            var result = await executor.InvokeDetailedAsync(Def(authHeader: "Authorization", authEnv: env, prefix: "Bearer "), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

            Assert.True(result.Success);
            Assert.Contains($"Bearer {secret}", handler.Last!.Headers);
            Assert.DoesNotContain(secret, result.Output);
        }
        finally
        {
            Environment.SetEnvironmentVariable(env, null);
        }
    }

    // 未配置环境变量时返回错误，不暴露异常堆栈。
    [Fact]
    public async Task MissingEnvironmentVariable_FailsWithoutExposingStackTrace()
    {
        const string env = "SMARTKB_TEST_MISSING_TOKEN";
        Environment.SetEnvironmentVariable(env, null);
        var (executor, handler) = New(_ => Json("{}"));
        var result = await executor.InvokeDetailedAsync(Def(authHeader: "X-Api-Key", authEnv: env), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains(env, result.Output);
        Assert.Null(handler.Last);
    }

    // 响应按字符截断。
    [Fact]
    public async Task Response_TruncatesByCharacterCount()
    {
        var (executor, _) = New(_ => Json(new string('x', 20000)));
        var result = await executor.InvokeDetailedAsync(Def(maxChars: 500), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        Assert.Contains("响应已截断", result.Output);
        Assert.True(result.Output.Length < 600);
    }

    // 非文本内容与非 2xx 都降级为可读文本。
    [Fact]
    public async Task NonTextOrUnsuccessfulResponse_ReturnsReadableMessage()
    {
        var binary = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent([1, 2, 3])
            {
                Headers = { ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/octet-stream") }
            }
        };
        var (e1, _) = New(_ => binary);
        var r1 = await e1.InvokeDetailedAsync(Def(), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);
        Assert.Contains("非文本内容", r1.Output);

        var (e2, _) = New(_ => Json("{\"err\":\"boom\"}", HttpStatusCode.InternalServerError));
        var r2 = await e2.InvokeDetailedAsync(Def(), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);
        Assert.False(r2.Success);
        Assert.Contains("500", r2.Output);
    }

    // 重定向不跟随。
    [Fact]
    public async Task Redirect_IsNotFollowed()
    {
        var resp = new HttpResponseMessage(HttpStatusCode.Found);
        resp.Headers.Location = new Uri("http://169.254.169.254/latest/meta-data");
        var (executor, _) = New(_ => resp);
        var result = await executor.InvokeDetailedAsync(Def(), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("不跟随", result.Output);
    }

    // 超时降级为文本，不影响主流程。
    [Fact]
    public async Task Timeout_ReturnsMessageWithoutInterruptingWorkflow()
    {
        var (executor, _) = New(_ => Json("{}"), TimeSpan.FromSeconds(5));
        var result = await executor.InvokeDetailedAsync(Def(timeout: 1), Args(("device_no", "D-1")), TestContext.Current.CancellationToken);

        Assert.False(result.Success);
        Assert.Contains("超时", result.Output);
    }

    // POST 请求体按 JSON 字面量替换。
    [Fact]
    public async Task PostBody_SubstitutesJsonLiterals()
    {
        var def = Def(
            method: "POST",
            ps: [new ToolParameter("device_no", "string", "", true, "body"),
                 new ToolParameter("year", "integer", "", true, "body")],
            body: "{\"deviceNo\":{device_no},\"year\":{year}}");
        var (executor, handler) = New(_ => Json("{\"ok\":true}"));
        var result = await executor.InvokeDetailedAsync(def, Args(
            ("device_no", "A\"B"), ("year", 2025)), TestContext.Current.CancellationToken);

        Assert.True(result.Success);
        using var doc = JsonDocument.Parse(handler.Last!.Body!);
        Assert.Equal("A\"B", doc.RootElement.GetProperty("deviceNo").GetString());
        Assert.Equal(2025, doc.RootElement.GetProperty("year").GetInt32());
        Assert.Equal("POST", handler.Last.Method);
    }

    // ---------- 动态 AIFunction ----------

    private sealed class FakeExecutor(string output) : IHttpToolExecutor
    {
        public int Calls { get; private set; }
        public IReadOnlyDictionary<string, object?>? LastArgs { get; private set; }

        public Task<string> InvokeAsync(AgentToolDefinition d,
            IReadOnlyDictionary<string, object?> a, CancellationToken ct = default)
        {
            Calls++;
            LastArgs = a;
            return Task.FromResult(output);
        }

        public Task<HttpToolResult> InvokeDetailedAsync(AgentToolDefinition d,
            IReadOnlyDictionary<string, object?> a, CancellationToken ct = default)
        {
            Calls++;
            LastArgs = a;
            return Task.FromResult(new HttpToolResult(true, output));
        }
    }

    // 动态函数的 Schema 来自配置，调用计数生效。
    [Fact]
    public async Task DynamicFunction_UsesConfiguredSchemaAndTracksCalls()
    {
        var executor = new FakeExecutor("设备正常");
        var calls = 0;
        var fn = new ConfiguredHttpToolFunction(Def(), executor, () => calls++);

        Assert.Equal("query_device", fn.Name);
        Assert.Equal("按编号查设备状态", fn.Description);
        Assert.Equal("object", fn.JsonSchema.GetProperty("type").GetString());
        Assert.True(fn.JsonSchema.GetProperty("properties").TryGetProperty("device_no", out _));

        var args = new AIFunctionArguments(new Dictionary<string, object?> { ["device_no"] = "D-1" });
        var result = await fn.InvokeAsync(args, TestContext.Current.CancellationToken);

        Assert.Equal("设备正常", result?.ToString());
        Assert.Equal(1, calls);
        Assert.Equal(1, executor.Calls);
        Assert.Equal("D-1", executor.LastArgs!["device_no"]?.ToString());
    }
}
