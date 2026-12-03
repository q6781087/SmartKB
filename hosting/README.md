# Aspire 17 开发与部署

`SmartKB.AppHost` 统一编排 PostgreSQL 17（pgvector）、SmartKB API 和 Vue/Vite 前端；`SmartKB.ServiceDefaults` 由 API 引用，统一日志、指标、链路、服务发现与基础健康检查。两者均使用 `net10.0`，NuGet 版本由根目录 `Directory.Packages.props` 管理。

## 环境要求

- .NET 10 SDK 与运行时。
- Aspire CLI `17.0.0`，运行 `aspire --version` 检查版本。
- 已启动的 Docker Desktop（Linux 容器）。
- Node.js 22 或 24，以及 PATH 中的 pnpm `12.23.0`。

AppHost 使用普通 `Microsoft.NET.Sdk` 和五个 `17.0.0` 的 Aspire 包：`Aspire.Hosting.AppHost`、`Aspire.Hosting.Dotnet`、`Aspire.Hosting.JavaScript`、`Aspire.Hosting.PostgreSQL`、`Aspire.Hosting.Docker`。宿主测试单独引用同版本的 `Aspire.Hosting.Testing`。无需已弃用的 `Aspire.AppHost.Sdk`。

## 启动

以下 PowerShell 命令从仓库根目录执行。先为本机配置密码及所用模型的密钥；请替换示例占位值：

```powershell
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:jwt-secret' '<至少 64 个字符的随机密钥>'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:admin-password' '<管理员初始强密码>'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:postgres-password' '<数据库强密码>'

# 默认 Agnes 模式：对话与向量化使用不同的密钥，两者均需配置
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:agnes-api-key' '<Agnes 对话密钥>'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:cloud-api-key' '<智谱向量化密钥>'

aspire run
```

根目录 `aspire.config.json` 指向 AppHost。也可以执行 `dotnet run --project hosting/SmartKB.AppHost`。Dashboard 的本地 HTTP 入口为 `http://localhost:15888`，登录令牌由启动输出提供；通过 Dashboard 的 `web` 入口访问前端。HTTP 启动配置仅供本机开发使用。

AppHost 自动执行 `pnpm install --frozen-lockfile` 后启动 Vite，并注入动态 API 地址。直接运行 `pnpm -C web run dev` 仍使用默认的 `localhost:5219`。`/api`、`/hubs`（包含 WebSocket）、`/v1`、`/health` 的开发代理使用同一 API 地址。

JWT 和管理员密码未设置时会生成随机值并持久化到 AppHost 的本机 User Secrets；数据库密码同样应保持稳定。修改管理员初始密码只影响空库初始化，不会重置已有账号。

模型参数：

| 参数 | 默认值 | 说明 |
|---|---|---|
| `Parameters:llm-mode` | `Agnes` | `Agnes` / `Cloud` / `Local` |
| `Parameters:agnes-api-key` | 未设置 | Agnes 对话密钥；Local/Cloud 模式可省略 |
| `Parameters:cloud-api-key` | 未设置 | Agnes/Cloud 模式向量化需要；Local 模式可省略 |
| `Parameters:ollama-url` | `http://localhost:11434` | Local 模式的 Ollama 地址 |

切换 Local 模式示例：

```powershell
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:llm-mode' 'Local'
dotnet user-secrets set --project hosting/SmartKB.AppHost 'Parameters:ollama-url' 'http://localhost:11434'
aspire run
```

模型密钥未配置时仍能启动管理界面和健康检查，调用模型或向量化时会失败。可选参数不会因缺少无关模型的密钥而阻断 Local 模式启动。Compose 发布时，Ollama 地址需从容器内可达，例如 Docker Desktop 下的 `http://host.docker.internal:11434`。

## 存储与可观测性

- PostgreSQL 固定为 `pgvector/pgvector:pg17`，显式挂载 `/var/lib/postgresql/data`，使用独立卷 `smartkb-aspire-pgdata`。
- 上传文件通过 Aspire 卷 API 管理：开发运行使用本机持久化目录，发布时挂载卷 `smartkb-aspire-files` 到 `/app/storage`。
- 标准 `OTEL_EXPORTER_OTLP_ENDPOINT` 配置优先；未配置时兼容旧的 `OpenTelemetry__OtlpEndpoint`。未设置任何导出地址时不启用 OTLP 导出。
- Serilog 控制台/文件输出保留，并向 OpenTelemetry 日志 provider 转发；Npgsql 链路采集由 API 注册。
- HTTP 客户端统一启用服务发现。重试和超时按业务客户端配置，避免改变 LLM 流式请求、OCR 和工具调用语义。

| API 路径 | 用途 |
|---|---|
| `/health` | 原有四分项诊断，保持响应格式与降级语义 |
| `/health/ready` | 就绪检查，数据库/文件存储故障返回 503，LLM 降级返回 200 |
| `/alive` | 进程存活检查 |

新增端点在 Development 环境或 `ServiceDefaults__ExposeHealthEndpoints=true` 时映射；AppHost 会显式启用。生产 Nginx 沿用现有 `/api/`、`/hubs/` 反代，诊断端点默认不经前端对外暴露。

## Docker Compose 发布

生成独立部署产物，不覆盖现有 `deploy/docker-compose.yaml`：

```powershell
aspire publish --output-path artifacts/aspire
```

生成的 `artifacts/aspire/docker-compose.yaml` 包含 PostgreSQL、API、Nginx 前端和 Dashboard；`.env` 包含参数及镜像占位项。`publish` 只生成配置，不构建镜像、不启动服务。

通过 Aspire 构建并部署到本机 Docker：

```powershell
aspire deploy --output-path artifacts/aspire
```

也可以自行构建镜像，再填写生成目录 `.env` 中的 `API_IMAGE`、`WEB_IMAGE`、`POSTGRES_PASSWORD`、`JWT_SECRET`、`ADMIN_PASSWORD`、`LLM_MODE` 及所用模型参数：

```powershell
docker build -f src/SmartKB.Api/Dockerfile -t smartkb-api:local .
docker build -t smartkb-web:local web
# 编辑 artifacts/aspire/.env：API_IMAGE=smartkb-api:local，WEB_IMAGE=smartkb-web:local 等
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

宿主测试使用随机端口、独立临时目录与无持久卷数据库，结束后释放资源。测试使用不可达的本地 Ollama 地址，验证模型降级时仍可启动，且不调用外部收费模型。覆盖数据库/pgvector 初始化、就绪与存活检查、前端静态入口、代理登录、鉴权接口及 SignalR 协商。
