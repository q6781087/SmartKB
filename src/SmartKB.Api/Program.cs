using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;
using Npgsql;
using OpenTelemetry.Trace;
using Serilog;
using SmartKB.Abstractions.Auth;
using SmartKB.Abstractions.Configuration;
using SmartKB.Abstractions.Persistence;
using SmartKB.AI;
using SmartKB.Api;
using SmartKB.Api.A2a;
using SmartKB.Api.ApiDocs;
using SmartKB.Api.Audit;
using SmartKB.Api.Endpoints;
using SmartKB.Api.Gateway;
using SmartKB.Api.Health;
using SmartKB.Api.Ldap;
using SmartKB.Api.Mcp;
using SmartKB.Api.Problems;
using SmartKB.Application;
using SmartKB.Application.Common;
using SmartKB.Application.Ldap;
using SmartKB.Application.Services;
using SmartKB.Infrastructure;
using SmartKB.ServiceDefaults;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.ClearProviders();
builder.AddServiceDefaults();
builder.Services.AddOpenTelemetry().WithTracing(tracing => tracing.AddNpgsql());

// ---------- Serilog 全链路日志 ----------
builder.Host.UseSerilog((ctx, cfg) => cfg
    .ReadFrom.Configuration(ctx.Configuration)
    .Enrich.FromLogContext()
    .Enrich.WithProperty("Application", "SmartKB"), writeToProviders: true);

// ---------- 分层注册 ----------
builder.Services.AddInfrastructure(builder.Configuration);
builder.Services.AddApplication();
builder.Services.AddApplicationCqrs();
builder.Services.AddAiInfrastructure(builder.Configuration);
// MCP Server：默认关闭，Mcp:ServerEnabled=true 时挂 /mcp（鉴权复用 Gateway）
builder.Services.AddSmartKmMcp();
// A2A Server：默认关闭，A2a:ServerEnabled=true 时挂公开卡片与 /a2a（鉴权复用 Gateway）
builder.Services.Configure<A2aOptions>(builder.Configuration.GetSection(A2aOptions.SectionName));
builder.Services.AddScoped<IA2aAgentRuntime, A2aAgentRuntime>();

// 当前用户抽象：让 Application 服务层能自己设防（对象级授权守卫依赖它）
builder.Services.AddHttpContextAccessor();
builder.Services.AddScoped<ICurrentUser, CurrentUser>();

// 分项健康检查（/health）；LLM 探活单独一个短超时客户端，不复用业务 LLM 客户端
builder.Services.AddHttpClient("health-llm", c => c.Timeout = TimeSpan.FromSeconds(4));
builder.Services.AddSingleton<HealthCheckCache>();
builder.Services.AddScoped<IHealthProbe, HealthProbe>();
builder.Services.AddHealthChecks().AddCheck<ApiReadinessCheck>("dependencies", tags: ["ready"]);

// OpenAI 兼容网关（/v1/*）：默认关闭；ApiKey 只从环境变量 Gateway__ApiKey 注入。
// 同一配置节按职责绑两次：鉴权凭据（契约层，应用服务消费）+ 协议策略（接入层）。
builder.Services.Configure<GatewayAuthOptions>(builder.Configuration.GetSection("Gateway"));
builder.Services.Configure<GatewayProtocolOptions>(builder.Configuration.GetSection("Gateway"));
// LDAP/AD 可选登录：默认关闭；绑定密码走环境变量（如 LDAP_BIND_PASSWORD）
builder.Services.Configure<LdapOptions>(builder.Configuration.GetSection("Ldap"));
builder.Services.AddSingleton<ILdapDirectory, LdapDirectoryService>();
builder.Services.AddSingleton<IBearerTokenReader, AuthorizationHeaderBearerReader>();
builder.Services.AddScoped<IGatewayAuthenticator, GatewayAuthenticator>();
builder.Services.AddScoped<GatewayEndpoints>();

// 审计：字段推导与落库各只有一份，MVC 过滤器与服务未迁移/已迁移的 Minimal API 端点共用
builder.Services.AddSingleton<IAuditLogWriter, AuditLogWriter>();
builder.Services.AddSingleton<AuditLogEndpointFilter>();

// ---------- JWT 认证 ----------
var jwt = builder.Configuration.GetSection("Jwt").Get<JwtSettings>()
    ?? throw new InvalidOperationException("缺少 Jwt 配置节");

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(opt =>
    {
        opt.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwt.Issuer,
            ValidAudience = jwt.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwt.SecretKey))
        };
        opt.MapInboundClaims = true; // sub -> ClaimTypes.NameIdentifier

        // SignalR 走 query string 传 token（WebSocket 不支持自定义 header）
        opt.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                var token = context.Request.Query["access_token"];
                if (!string.IsNullOrEmpty(token) &&
                    context.Request.Path.StartsWithSegments("/hubs/chat"))
                {
                    context.Token = token;
                }
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

// ---------- Web ----------
// 全部端点已迁至 Minimal API（见文件末尾 Map*Endpoints），不再注册 MVC 控制器管道。
// 审计改由 AuditLogEndpointFilter 按端点组统一挂载，字段推导与落库仍是同一份实现。
builder.Services.AddSignalR();
builder.Services.AddOpenApi();

// 统一错误信封：异常与端点内主动拒绝都输出 RFC 9110/7807 ProblemDetails。
// ThrowOnBadRequest 必须开启，否则参数绑定失败时框架会直接短路成 400 空体（不抛异常，
// 中间件与端点过滤器都够不着），外部拿不到任何诊断信息。
builder.Services.AddProblemDetails();
builder.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);

// CORS：生产由 Nginx 同源反代，默认不开放任何跨域来源；
// 开发环境（Vite :5173）在 appsettings.Development.json 配白名单。
var corsOrigins = builder.Configuration.GetSection("SmartKB:CorsAllowedOrigins").Get<string[]>() ?? [];
builder.Services.AddCors(opt => opt.AddDefaultPolicy(p =>
{
    p.AllowAnyHeader().AllowAnyMethod();
    if (corsOrigins.Length > 0)
        p.WithOrigins(corsOrigins).AllowCredentials();
    else
        p.SetIsOriginAllowed(_ => false);
}));

var app = builder.Build();

// 直接运行 API 时也在后台任务启动前检查首次初始化标记。版本升级由部署编排负责。
await using (var scope = app.Services.CreateAsyncScope())
{
    var settings = scope.ServiceProvider.GetRequiredService<ISettingsStore>();
    if (!await ModelConfiguration.IsInitializedAsync(settings))
        throw new InvalidOperationException("数据库尚未初始化，请先运行 SmartKB.DbMigrator。");
}

// ---------- 中间件 ----------
app.UseSerilogRequestLogging();
app.UseCors();

// 统一错误信封：异常 → ProblemDetails（detail / message 的取值见 ExceptionProblemMiddleware 注释）
app.UseMiddleware<ExceptionProblemMiddleware>();

app.UseAuthentication();
app.UseAuthorization();
app.UseSmartKmMcp(builder.Configuration);
app.UseSmartKmA2a(builder.Configuration);

// API 文档（Scalar UI + OpenAPI JSON）：默认关闭，由 ApiDocs 配置节控制（不再硬编码环境）；
// 开启后强制 Basic 鉴权——文档会暴露全部内部路由结构。
var apiDocs = builder.Configuration.GetSection(ApiDocsOptions.SectionName).Get<ApiDocsOptions>() ?? new ApiDocsOptions();
app.MapApiDocs(apiDocs);

app.MapDefaultEndpoints();

// ---------- Minimal API 端点 ----------
// 路由、鉴权策略、审计过滤器均在各 Map*Endpoints 内声明；此处只做装配顺序。
app.MapAuditLogEndpoints();
app.MapAuthEndpoints();
app.MapGatewayEndpoints();
app.MapChatEndpoints();
app.MapUserEndpoints();
app.MapRoleEndpoints();
app.MapAiUsageEndpoints();
app.MapCostEndpoints();
app.MapEvalEndpoints();
app.MapDocumentEndpoints();
app.MapKnowledgeBaseEndpoints();
app.MapAgentToolEndpoints();
app.MapSettingsEndpoints();
app.MapSmartKmMcp(builder.Configuration);
app.MapSmartKmA2a(builder.Configuration);

// 问答流式 Hub（SignalR 打字机输出）
app.MapHub<SmartKB.Api.Hubs.ChatHub>("/hubs/chat");

// 分项健康检查：DB / pgvector 扩展与索引 / 文件存储可写 / LLM 连通性
// 匿名 /health 只回精简版（无 Detail），完整报告走 /api/health/report（仅管理员），见 HealthEndpoints
app.MapHealthEndpoints();

app.Run();
