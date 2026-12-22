# Aspire 17 开发与部署

`SmartKB.AppHost` 统一编排 PostgreSQL 17（pgvector）、SmartKB.DbMigrator、SmartKB API 和 Vue/Vite 前端；`SmartKB.ServiceDefaults` 由 API 引用，统一日志、指标、链路、服务发现与基础健康检查。两者均使用 `net10.0`，NuGet 版本由根目录 `Directory.Packages.props` 管理。

## 环境要求

- .NET 10 SDK 与运行时。
- Aspire CLI `17.0.2`，运行 `aspire --version` 检查版本。
- 已启动的 Docker Desktop（Linux 容器）。
- Node.js 22 或 24，以及 PATH 中的 pnpm `12.29.0`。

AppHost 使用普通 `Microsoft.NET.Sdk` 和五个 `17.0.2` 的 Aspire 包：`Aspire.Hosting.AppHost`、`Aspire.Hosting.Dotnet`、`Aspire.Hosting.JavaScript`、`Aspire.Hosting.PostgreSQL`、`Aspire.Hosting.Docker`。宿主测试同样引用 `17.0.2` 的 `Aspire.Hosting.Testing`。无需已弃用的 `Aspire.AppHost.Sdk`。

## 启动

以下 PowerShell 命令从仓库根目录执行。先为本机配置密码及所用模型的密钥；请替换示例占位值：

```powershell
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:jwt-secret' '<至少 64 个字符的随机密钥>'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:admin-password' '<管理员初始强密码>'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:postgres-password' '<数据库强密码>'

# 只配置所用在线服务的密钥；模式、地址、模型名称由页面管理
aspire secret set 'Parameters:chat-api-key' '<对话服务密钥>'
aspire secret set 'Parameters:embedding-api-key' '<向量服务密钥>'

aspire run
```

根目录 `aspire.config.json` 指向 AppHost。也可以执行 `dotnet run --project hosting/SmartKB.AppHost`。Dashboard 的本地 HTTP 入口为 `http://localhost:15888`，登录令牌由启动输出提供；通过 Dashboard 的 `web` 入口访问前端。HTTP 启动配置仅供本机开发使用。

AppHost 自动执行 `pnpm install --frozen-lockfile` 后启动 Vite，并注入动态 API 地址。直接运行 `pnpm -C web run dev` 仍使用默认的 `localhost:5219`。`/api`、`/hubs`（包含 WebSocket）、`/v1`、`/health` 的开发代理使用同一 API 地址。

数据库健康后启动 `migrations`，成功退出再启动 `api` 和 `web`。若迁移退出码非零，先检查迁移日志及配置，修正后重新启动。管理员初始密码只注入迁移程序，JWT 和模型密钥只注入 API。

JWT 和管理员密码未设置时会生成随机值并持久化到 AppHost 的本机 User Secrets；数据库密码同样应保持稳定。修改管理员初始密码只影响空库初始化，不会重置已有账号。

登录管理后台 → RAG 配置 → 模型，分别配置对话和嵌入的 Local/Online、服务地址、模型名称。向量维度固定为 1024；页面只显示密钥是否已配置，不存储或回显密钥。Aspire 不再提供 `chat-mode`、`chat-base-url`、`chat-model`、`embedding-mode`、`embedding-base-url`、`embedding-model`、`embedding-dims` 七个参数资源。

升级时不要先删除旧持久参数。AppHost 仍读取这些旧 `Parameters:*` 值，作为一次性迁移输入传给 `migrations`；首次启动只导入数据库中缺失的模型字段，已有页面配置优先。迁移标记写入后，后续启动不再覆盖数据库配置。旧的直接 API 环境变量和 Compose 环境文件也只作为首次迁移输入。完成后可移除旧的七个持久参数，保留密钥。

已有向量时，修改嵌入配置先保存为“待应用”，点击“重建并应用”后后台按批生成暂存向量，完成后通过事务统一替换向量并激活模型；旧分块 ID、引用、授权不变。失败保留旧模型与向量，可从已完成批次重试；进程重启自动恢复 queued/running 任务。重建期间上传和删除会在最终切换前核对，正在进行的查询/入库与切换通过 PostgreSQL 锁协调。恢复默认值同样走重建检查。不要让旧版本 API 与新版本 API 混合运行。

模型密钥未配置时仍能启动管理界面和健康检查，调用模型或向量化时会失败。可选参数不会因缺少无关模型的密钥而阻断 Local 模式启动。Compose 发布时，Ollama 地址需从容器内可达，例如 Docker Desktop 下的 `http://host.docker.internal:11434`。

## 存储与可观测性

- PostgreSQL 固定为 `pgvector/pgvector:pg17`，显式挂载 `/var/lib/postgresql/data`，使用独立卷 `smartkb-aspire-pgdata`。
- 上传文件通过 Aspire 卷 API 管理：开发运行使用本机持久化目录，发布时挂载卷 `smartkb-aspire-files` 到 `/app/storage`。
- 标准 `OTEL_EXPORTER_OTLP_ENDPOINT` 配置优先；未配置时兼容旧的 `OpenTelemetry__OtlpEndpoint`。未设置任何导出地址时不启用 OTLP 导出。
- Serilog 控制台/文件输出保留，并向 OpenTelemetry 日志 provider 转发；Npgsql 链路采集由 API 注册。
- HTTP 客户端统一启用服务发现。重试和超时按业务客户端配置，避免改变 LLM 流式请求、OCR 和工具调用语义。

| API 路径 | 用途 |
|---|---|
| `/health` | 匿名四分项摘要，隐藏诊断详情。`unhealthy` 返回 503，`degraded` 返回 200 |
| `/api/health/report` | 管理员查看完整诊断报告，含存储路径与连通性错误详情 |
| `/health/ready` | 就绪检查，数据库/文件存储故障返回 503，LLM 降级返回 200 |
| `/alive` | 进程存活检查 |

`/health/ready` 与 `/alive` 在 Development 环境或 `ServiceDefaults__ExposeHealthEndpoints=true` 时映射；AppHost 会显式启用。生产 Nginx 反代 `/api/`、`/hubs/`、`/v1/`、`/health` 四类路径，以及可选的 API 文档前缀 `/openapi/` 与 `/scalar`（API 端默认关闭，开启后需 Basic 鉴权）；`/health/ready` 与 `/alive` 这两个诊断端点仅在该条件下映射，默认不经前端对外暴露。

## Docker Compose 发布

生成独立部署产物，不覆盖现有 `deploy/docker-compose.yaml`：

```powershell
aspire publish --output-path artifacts/aspire
```

生成的 `artifacts/aspire/docker-compose.yaml` 包含 PostgreSQL、一次性迁移服务、API、Nginx 前端和 Dashboard；`.env` 包含参数及镜像占位项。`publish` 只生成配置，不构建镜像、不启动服务。

通过 Aspire 构建并部署到本机 Docker：

```powershell
aspire deploy --output-path artifacts/aspire
```

也可以自行构建镜像，再填写生成目录 `.env` 中的镜像、数据库、JWT、管理员及模型密钥占位项。模式、端点、模型名称在启动后的 RAG 配置页面管理：

```powershell
docker build -f src/SmartKB.DbMigrator/Dockerfile -t smartkb-migrations:local .
docker build -f src/SmartKB.Api/Dockerfile -t smartkb-api:local .
docker build -t smartkb-web:local web
# 编辑 artifacts/aspire/.env：MIGRATIONS_IMAGE=smartkb-migrations:local，API_IMAGE=smartkb-api:local，WEB_IMAGE=smartkb-web:local 等
docker compose --env-file artifacts/aspire/.env -f artifacts/aspire/docker-compose.yaml config --quiet
docker compose --env-file artifacts/aspire/.env -f artifacts/aspire/docker-compose.yaml up -d
docker compose --env-file artifacts/aspire/.env -f artifacts/aspire/docker-compose.yaml port web 80
```

最后一条命令显示前端映射端口。数据库有 Compose 健康检查，API 等待数据库健康后启动。输出目录已加入忽略规则，不应提交包含实际密钥的生成文件。现有 `deploy/publish.cs` 仍用于原生产部署流程。

## 测试

```powershell
# 全部测试；需要 Docker、Node.js、pnpm 与 Aspire CLI
dotnet test SmartKB.slnx

# 快速回归，排除启动容器和前端的宿主测试
dotnet test SmartKB.slnx --filter 'Category!=Hosting'

# 仅宿主项目测试
dotnet test tests/SmartKB.Hosting.Tests/SmartKB.Hosting.Tests.csproj
```

宿主测试使用随机端口、独立临时目录与无持久卷数据库，结束后释放资源。使用不可达地址验证模型降级，并用本地假模型服务验证 1024 维向量重建，不调用外部收费模型。覆盖数据库/pgvector 初始化、旧参数迁移、模型参数资源移除、失败重试、向量切换与引用/授权保留，以及就绪与存活检查、前端入口、代理登录及 SignalR 协商。
