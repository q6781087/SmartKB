namespace SmartKB.Api.ApiDocs;

/// <summary>
/// API 文档（OpenAPI JSON + Scalar UI）配置。
///
/// 默认关闭；开启后必须同时配置用户名与密码，文档与 UI 一律走 HTTP Basic 鉴权——
/// 文档会暴露全部内部路由与 DTO 结构，不能像普通端点一样匿名暴露。
/// 密码只应来自环境变量或部署配置，不得写入 appsettings.json / 代码库。
/// </summary>
public sealed class ApiDocsOptions
{
    public const string SectionName = "ApiDocs";

    /// <summary>是否映射 /openapi/* 与 /scalar* 端点（默认 false）</summary>
    public bool Enabled { get; set; }

    /// <summary>Basic 鉴权用户名</summary>
    public string Username { get; set; } = string.Empty;

    /// <summary>Basic 鉴权密码（生产只走环境变量 ApiDocs__Password）</summary>
    public string Password { get; set; } = string.Empty;

    /// <summary>开启时必须同时具备用户名与密码，缺一即拒绝启动而非裸奔</summary>
    public bool Configured =>
        Enabled
        && !string.IsNullOrWhiteSpace(Username)
        && !string.IsNullOrWhiteSpace(Password);
}
