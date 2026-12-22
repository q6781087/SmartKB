using System.Text.Json;
using SmartKB.AI.Tools;

namespace SmartKB.Tests.AgentTools;

/// <summary>
/// 配置化工具的"保存时校验"与纯函数：URL 域名固定、占位符声明、参数 DSL、JSON Schema。
/// 这些是防 LLM 越权打内网/外网的最后一道静态防线。
/// </summary>
public class AgentToolValidatorTests
{
    private static readonly IReadOnlyList<ToolParameter> OneParam =
        [new ToolParameter("device_no", "string", "设备编号", true, "path")];

    private static AgentToolDefinition Def(
        string url = "https://erp.internal/api/device/{device_no}",
        IReadOnlyList<ToolParameter>? parameters = null,
        string method = "GET",
        string? body = null,
        IReadOnlyList<string>? hosts = null) => new(
            1, "query_device", "设备状态", "按编号查设备状态",
            method, url, body, parameters ?? OneParam,
            TimeoutSeconds: 8, MaxResponseChars: 4000, AllowedHosts: hosts);

    // 合法配置通过校验。
    [Fact]
    public void Validation_AcceptsValidDefinition()
    {
        AgentToolValidator.Validate(Def());
    }

    // URL 查询串写死疑似凭据被拒。
    [Theory]
    [InlineData("https://erp.internal/api/device?token=abc123&no={device_no}")]
    [InlineData("https://erp.internal/api/device?no={device_no}&token={token}")]
    [InlineData("https://erp.internal/api/device?no={device_no}&apikey=xyz")]
    [InlineData("https://erp.internal/api/device?no={device_no}&password=hunter2")]
    public void QueryString_RejectsHardcodedCredentials(string url)
    {
        // 写死的值会明文进库；{token} 占位符形式则意味着凭据由模型提供——两种都不行
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(Def(url)));
        Assert.Contains("疑似凭据", ex.Message);
    }

    // 业务查询参数与凭据相似名不误报。
    [Fact]
    public void QueryString_AllowsSimilarBusinessParameterNames()
    {
        // monkey 里含 key 的字样，但 [?&] 锚定了参数名边界，不应误报
        AgentToolValidator.Validate(Def("https://erp.internal/api/device/{device_no}?monkey=1&year=2025"));
    }

    // 合法的 Query 凭据配置通过校验。
    [Fact]
    public void QueryCredentials_AcceptValidConfiguration()
    {
        var d = Def() with { AuthQueryParam = "token", AuthEnvVar = "ERP_API_TOKEN" };
        AgentToolValidator.Validate(d);
    }

    // 请求头与 Query 凭据同时配置被拒。
    [Fact]
    public void Authentication_RejectsCombinedHeaderAndQueryCredentials()
    {
        var d = Def() with { AuthHeaderName = "Authorization", AuthEnvVar = "ERP_API_TOKEN", AuthQueryParam = "token" };
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(d));
        Assert.Contains("二选一", ex.Message);
    }

    // Query 凭据参数与声明参数重名被拒。
    [Fact]
    public void QueryCredentials_RejectDeclaredParameterNameCollision()
    {
        var d = Def() with { AuthQueryParam = "device_no", AuthEnvVar = "ERP_API_TOKEN" };
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(d));
        Assert.Contains("不能由模型提供", ex.Message);
    }

    // Query 凭据配置了但 URL 里手写了参数被拒。
    [Fact]
    public void QueryCredentials_RejectParametersAlreadyInUrl()
    {
        // sig 不在凭据名单里（能走到这一步），但配置为凭据参数后 URL 里不能手写它
        var d = Def("https://erp.internal/api/device/{device_no}?sig=") with
            { AuthQueryParam = "sig", AuthEnvVar = "ERP_API_TOKEN" };
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(d));
        Assert.Contains("自动从环境变量取值追加", ex.Message);
    }

    // Query 凭据缺环境变量名被拒。
    [Fact]
    public void QueryCredentials_RequireEnvironmentVariableName()
    {
        var d = Def() with { AuthQueryParam = "token" };
        var ex = Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(d));
        Assert.Contains("环境变量", ex.Message);
    }

    // 工具名不合规范被拒。
    [Theory]
    [InlineData("query-device")]      // 含连字符
    [InlineData("1_tool")]            // 数字开头
    [InlineData("a")]                 // 太短
    public void ToolName_RejectsInvalidFormat(string name)
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def() with { Name = name }));
        Assert.Contains("工具名", ex.Message);
    }

    // 相对地址与非法 scheme 被拒。
    [Fact]
    public void Url_RejectsRelativePathsAndInvalidSchemes()
    {
        Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(Def("/api/device/{device_no}")));
        Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(Def("file:///etc/passwd")));
    }

    // URL 中 userinfo 被拒。
    [Fact]
    public void Url_RejectsUserInfo()
    {
        Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def("https://user:pwd@erp.internal/api/{device_no}")));
    }

    // 未声明的占位符被拒。
    [Fact]
    public void Template_RejectsUndeclaredPlaceholders()
    {
        var ex = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def("https://erp.internal/api/{device_no}?region={region_code}")));
        Assert.Contains("region_code", ex.Message);
    }

    // 声明了参数但模板没有占位符被拒。
    [Fact]
    public void Template_RejectsUnusedParameters()
    {
        // query 参数忘了写进 URL 模板：值会被静默丢弃，工具永远查错数据还不报错
        var ex = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def(
                "https://erp.internal/api/device/{device_no}",
                [new ToolParameter("device_no", "string", "设备编号", true, "path"),
                 new ToolParameter("year", "integer", "年份", false, "query")])));
        Assert.Contains("year", ex.Message);

        // body 参数忘了写进请求体模板：同样拒绝
        var ex2 = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def(
                "https://erp.internal/api/query",
                [new ToolParameter("device_no", "string", "设备编号", true, "body"),
                 new ToolParameter("deep", "boolean", "是否深查", true, "body")],
                method: "POST",
                body: "{\"deviceNo\":{device_no}}")));
        Assert.Contains("deep", ex2.Message);
    }

    // Coerce 对 integer 类型拒绝小数，对 number 类型保留小数。
    [Fact]
    public void Coercion_RejectsFractionsForIntegersAndPreservesNumbers()
    {
        Assert.Null(AgentToolValidator.Coerce(JsonSerializer.SerializeToElement(3.14), "integer"));
        Assert.Equal("3", AgentToolValidator.Coerce(JsonSerializer.SerializeToElement(3), "integer"));
        Assert.Equal("-5", AgentToolValidator.Coerce(JsonSerializer.SerializeToElement(-5), "integer"));
        Assert.Null(AgentToolValidator.Coerce("3.14", "integer"));
        Assert.Equal("3.14", AgentToolValidator.Coerce("3.14", "number"));
    }

    // 主机白名单外的地址被拒。
    [Fact]
    public void HostAllowlist_RejectsUnknownHosts()
    {
        // 同主机（含显式端口）通过
        AgentToolValidator.Validate(Def(hosts: ["erp.internal"]));
        AgentToolValidator.Validate(Def("https://erp.internal:8443/api/{device_no}", hosts: ["erp.internal"]));

        var blocked = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def("https://evil.example.com/api/{device_no}", hosts: ["erp.internal"])));
        Assert.Contains("白名单", blocked.Message);
    }

    // 参数类型与位置白名单生效。
    [Fact]
    public void Parameters_EnforceAllowedTypesAndLocations()
    {
        var badType = Def() with
        {
            Parameters = [new ToolParameter("x", "object", "", true, "query")]
        };
        Assert.Contains("type", Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(badType)).Message);

        var badLocation = Def() with
        {
            Parameters = [new ToolParameter("x", "string", "", true, "header")]
        };
        Assert.Contains("location", Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(badLocation)).Message);
    }

    // GET 工具不允许 body 参数与请求体模板。
    [Fact]
    public void GetRequest_RejectsBodyParametersAndTemplates()
    {
        var withBodyParam = Def() with
        {
            Parameters = [new ToolParameter("x", "string", "", true, "body")]
        };
        Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(withBodyParam));
        Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.Validate(Def(body: "{\"x\":{device_no}}")));
    }

    // 鉴权头必须配环境变量名，且禁止改写 Host。
    [Fact]
    public void AuthHeader_RequiresEnvironmentVariableAndForbidsHostOverride()
    {
        var noEnv = Def() with { AuthHeaderName = "Authorization", AuthEnvVar = null };
        Assert.Contains("环境变量", Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(noEnv)).Message);

        var hostHeader = Def() with
        {
            AuthHeaderName = "Host", AuthEnvVar = "SOME_TOKEN"
        };
        Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(hostHeader));

        // 只填变量名会静默不带鉴权，必须拦住
        var envOnly = Def() with { AuthEnvVar = "SOME_TOKEN" };
        Assert.Contains("请求头名",
            Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(envOnly)).Message);
    }

    // 超时范围钳制。
    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    public void Timeout_EnforcesAllowedRange(int seconds) =>
        Assert.Throws<ArgumentException>(() => AgentToolValidator.Validate(Def() with { TimeoutSeconds = seconds }));

    // Schema 来自配置且不泄露鉴权信息。
    [Fact]
    public void Schema_UsesConfigurationWithoutExposingCredentials()
    {
        var schema = AgentToolValidator.BuildJsonSchema(Def() with
        {
            AuthHeaderName = "Authorization", AuthEnvVar = "ERP_TOKEN",
            Parameters = OneParam.Concat([
                new ToolParameter("year", "integer", "年份", false, "query")
            ]).ToArray()
        });

        var root = schema.GetProperty("properties");
        Assert.Equal("string", root.GetProperty("device_no").GetProperty("type").GetString());
        Assert.Equal("integer", root.GetProperty("year").GetProperty("type").GetString());
        Assert.Equal("device_no", schema.GetProperty("required")[0].GetString());
        Assert.Single(schema.GetProperty("required").EnumerateArray());
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.DoesNotContain("ERP_TOKEN", schema.GetRawText());
    }

    // 参数值不改变目标主机，且被 URL 编码。
    [Fact]
    public void ParameterValues_AreUrlEncodedWithoutChangingHost()
    {
        var values = new Dictionary<string, string>
        {
            ["device_no"] = "evil.example.com/../../admin?x=1&y=2"
        };
        var uri = HttpToolExecutor.BuildRequestUri(
            "https://erp.internal:8443/api/device/{device_no}?year={year}", values);

        Assert.Equal("https", uri.Scheme);
        Assert.Equal("erp.internal", uri.Host);
        Assert.Equal(8443, uri.Port);
        Assert.DoesNotContain("evil.example.com", uri.Host);
        Assert.Contains("evil.example.com%2F..%2F..%2Fadmin", uri.AbsolutePath + uri.Query);
        Assert.EndsWith("year=", uri.Query); // 未提供的可选参数替换为空串
    }

    // 请求体占位符替换为 JSON 字面量，字符串自动转义。
    [Fact]
    public void BodyTemplate_InsertsJsonLiteralsAndEscapesStrings()
    {
        var def = Def(
            "https://erp.internal/api/query",
            [new ToolParameter("device_no", "string", "", true, "body"),
             new ToolParameter("deep", "boolean", "", true, "body")],
            method: "POST",
            body: "{\"deviceNo\":{device_no},\"deep\":{deep}}");

        var body = HttpToolExecutor.BuildJsonBody(def, new Dictionary<string, string>
        {
            ["device_no"] = "A\"B\\C",
            ["deep"] = "true"
        });

        using var doc = JsonDocument.Parse(body!);
        Assert.Equal("A\"B\\C", doc.RootElement.GetProperty("deviceNo").GetString());
        Assert.True(doc.RootElement.GetProperty("deep").GetBoolean());
    }

    // 参数数组中的非对象返回具体位置。
    [Theory]
    [InlineData("1")]
    [InlineData("null")]
    [InlineData("false")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    public void ParameterArray_ReportsIndexOfNonObjectEntry(string item)
    {
        var error = Assert.Throws<ArgumentException>(() =>
            AgentToolValidator.ParseParameters("[{\"name\":\"valid\"}," + item + "]"));
        Assert.Equal("参数定义第 2 项必须是 JSON 对象", error.Message);
    }

    // 参数 DSL 解析与白名单主机解析。
    [Fact]
    public void Parsing_ReadsParameterDefinitionsAndAllowedHosts()
    {
        var ps = AgentToolValidator.ParseParameters(
            "[{\"name\":\"a\",\"type\":\"integer\",\"required\":true,\"location\":\"query\",\"description\":\"年份\"}]");
        Assert.Single(ps);
        Assert.True(ps[0].Required);
        Assert.Equal("integer", ps[0].Type);

        Assert.ThrowsAny<JsonException>(() => AgentToolValidator.ParseParameters("[{bad"));
        Assert.Throws<ArgumentException>(() => AgentToolValidator.ParseParameters("{\"name\":\"a\"}"));

        var hosts = ToolPolicy.ParseAllowedHosts("erp.internal; crm.internal, erp.internal\n");
        Assert.Equal(2, hosts.Count);
        Assert.Empty(ToolPolicy.ParseAllowedHosts(null));
    }
}
