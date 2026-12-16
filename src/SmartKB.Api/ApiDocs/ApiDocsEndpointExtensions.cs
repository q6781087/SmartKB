using Scalar.AspNetCore;

namespace SmartKB.Api.ApiDocs;

/// <summary>
/// API 文档端点装配：默认不映射（生产零暴露面）；启用后挂 Basic 鉴权再映射
/// OpenAPI JSON 与 Scalar UI。开启但凭据不全时启动即失败，宁可起不来也不裸奔。
/// </summary>
public static class ApiDocsEndpointExtensions
{
    public static WebApplication MapApiDocs(this WebApplication app, ApiDocsOptions options)
    {
        if (!options.Enabled) return app;

        if (!options.Configured)
            throw new InvalidOperationException(
                "ApiDocs:Enabled 为 true 时必须同时配置 ApiDocs:Username 与 ApiDocs:Password");

        app.UseMiddleware<ApiDocsBasicAuthMiddleware>(options);
        app.MapOpenApi();            // /openapi/v1.json
        app.MapScalarApiReference(); // /scalar
        return app;
    }
}
