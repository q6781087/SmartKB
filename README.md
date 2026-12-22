# SmartKB 企业知识库智能问答系统

![SmartKB](docs/assets/banner.svg)

可私有化交付的企业知识库智能问答系统：上传文档、配置字段与权限，提供带出处的智能问答与 Excel 台账查询。基于 .NET 10 + Microsoft Agent Framework + PostgreSQL（pgvector）构建，前端使用 Vue 3.5.47，包管理统一使用 pnpm 12.29.0。

> API 启动时自动应用 EF Core 迁移并初始化角色与管理员。部署细节见 [部署文档](deploy/部署文档.md)，更新部署见 [重新发布手册](deploy/重新发布手册.md)；测试结果以当前版本执行 `dotnet test SmartKB.slnx` 的输出为准。

## 功能特性

**智能问答（RAG）**
- MAF `ChatClientAgent` 编排 + SignalR 打字机流式输出，回答带引用出处（文档 / 片段 / 得分），检索片段带全局序号 `[n]`，提示模型在句尾标注同一序号，答案与出处可对应
- 多轮对话：按配置加载历史消息，支持将依赖上文的追问改写为独立检索问题；改写失败时回退原问题，历史条数与改写开关可在后台调整
- 混合检索（可开关）：pgvector 向量路（HNSW 余弦）+ PostgreSQL 全文关键词路（表达式 GIN 索引），RRF 融合
- 可选重排：零依赖启发式 / OpenAI 兼容 `/rerank` API，外部失败自动降级，绝不中断问答
- 元数据过滤：字段与操作符白名单校验，过滤条件在 SQL 层强制
- 运行时配置：提示词、topK、温度、检索开关在后台「RAG 配置」热更新；**对话与嵌入模型各自支持 Local / Online 运行时切换**，对话配置保存即生效，嵌入配置已有向量时需重建并应用

**检索与回答层评测（管理员）**
- 检索层评测：维护用例（知识库 + 应命中文档 + 期望关键词），按当前 TopK 跑 `HitRate@K` / `MRR`，不改写、不套普通用户的文档白名单
- 回答层评测：固定检索证据让模型作答（温度 0），先按关键词做确定性判定，再由裁判模型判分；裁判失败或输出不可解析一律记 `Error`（fail-closed）
- 指标口径：`AnswerPassRate` 只按有效判定计算（`Error` 不算答错也不算答对），`JudgeErrorCount` 单独计数；单题失败不中断整轮
- 成本提示：回答层每道用例最多两次模型调用（生成答案 + 裁判），仅管理员手动触发，历史落库便于对比

**文档接入**
- 上传后异步流水线：解析（docx / pdf / xlsx / txt / md）→ 切分（600 字 + 100 overlap）→ 向量化（1024 维，批 32）→ 入库，失败可重试
- Excel 台账额外逐行入结构化表，供 `query_ledger` 工具查询；支持多条件筛选，也支持计数 / 合计 / 平均 / 最值（由数据库计算）；日期单元格入库时统一为 ISO 格式
- 可选 OCR sidecar：扫描件 PDF（解析文本 < 120 字符）自动调客户自备 OCR 服务补文本
- 队列双模式：单实例 `Memory`（进程内 Channel）；多实例 `Database`（`FOR UPDATE SKIP LOCKED` 认领，不重复消费，崩溃自动恢复）

**权限与安全**
- 三层授权：角色粗筛（admin / kb_manager / user）→ 知识库对象级（服务层 `IKbAccessGuard` 强制，越权 403）→ 文档级白名单（无记录 = 跟随库权限，零迁移成本）
- `admin` 角色是管理员唯一真相源；建库与创建者授权同事务原子写入
- 检索、台账、文档列表全链路同源过滤，不依赖前端隐藏；密钥一律只走环境变量
- CORS 生产默认不开放任何跨域来源

**可扩展工具（不改代码接入内部接口）**
- 后台登记内部 HTTP 接口即成为模型可调用的工具，与内置检索 / 台账工具并列
- 四条运行时硬约束：host 固定防 SSRF、密钥只走环境变量（请求头或 Query 参数二选一）、响应限长 + 不跟随重定向、任何失败降级为可读文本
- 调用白名单（用户 / 角色）+ 知识库范围，过滤发生在注入模型之前

**集成与协议**
- OpenAI 兼容网关（`/v1/chat/completions`，非流式 + SSE）：已有 OpenAI SDK 的系统直接接入
- LDAP/AD 可选登录：search-then-bind 验证，通过自动开通本地账号
- AI 观测：每次问答落 token 用量、首字延迟（TTFT）、总耗时、工具调用、命中数
- 操作审计：组级端点过滤器自动记录所有 `/api` 写操作（只记元数据，不记请求/响应体）
- 分项健康检查：`GET /health` 四分项（database / pgvector / storage / llm），healthy / degraded / unhealthy 分级

## 技术栈

| 层 | 选型 |
|---|---|
| 运行时 | .NET 10 (LTS) |
| Agent 框架 | Microsoft Agent Framework（Microsoft.Agents.AI 1.29.0）+ `Microsoft.Extensions.AI` |
| Web | ASP.NET Core WebApi + SignalR，JWT 认证 |
| 数据库 | PostgreSQL 17 + pgvector（vector(1024)，HNSW 余弦 + 全文表达式 GIN） |
| ORM | EF Core + Npgsql.EntityFrameworkCore.PostgreSQL |
| 文档解析 | OpenXML SDK (docx) / PdfPig (pdf) / ClosedXML (xlsx)，全托管无外部依赖 |
| 前端 | Vue 3.5.47 + Vite 8.4.2 + Element Plus + SignalR client + Pinia，Markdown 渲染经 DOMPurify 消毒 |
| 前端包管理 | pnpm 12.29.0，`packageManager` 与安装脚本检查版本，`pnpm-lock.yaml` 锁定依赖 |
| 日志/监控 | Serilog（结构化 + TraceId）+ OpenTelemetry（OTLP 可选导出） |
| 部署 | Docker Compose（db + api + web 三容器） |

**LLM 双模式**：Chat 与 Embedding 各自独立配置，模式只有 `Local`（本地 OpenAI 兼容服务，如 Ollama / Foundry Local）与 `Online`（在线 OpenAI 兼容接口，如智谱 / Agnes）。两块结构对称：`Mode` + `BaseUrl` + 模型名 + `ApiKey`；Local 的 Key 可留空，Online 必填。

默认组合为 **Chat = Online（智谱 glm-4.7）+ Embedding = Local（Ollama bge-m3）**。两者均在后台「RAG 配置 → 模型」管理，密钥仍由环境变量/Aspire 注入。嵌入维度固定 1024；已有向量时配置先保存为待应用值，重建成功后原子切换，失败保留原模型和向量并支持重试。

## 架构

```
浏览器 (Vue3) ──HTTP/WS──► web (Nginx :80) ──反代──► api (ASP.NET Core :8080)
                                                        │
                          ┌─────────────────────────────┼──────────────────┐
                          │ Application 层              │ AI 层             │
                          │ 业务服务 + IKbAccessGuard    │ ChatOrchestrator  │
                          │ 配置中心 + 审计 + 观测       │ RAG 检索 + 工具    │
                          └─────────────┬───────────────┴────────┬─────────┘
                                        ▼                         ▼
                              db (PostgreSQL 17)          外部 LLM / Embedding
                              pgvector + 业务表            (可选 Rerank / OCR)
```

分层原则：Clean Architecture 简化版。真实项目引用只有一个方向（取自各 `*.csproj` 的 `ProjectReference`）：`Domain`（零依赖）← `Abstractions` ← `Application` / `Infrastructure` / `AI`（三者互不引用）；`Api` 是唯一组合根，引用全部内层并负责装配。

- 端口与配置契约集中在 `Abstractions`：`IRagSettingsProvider` / `ILlmSettingsProvider`、各聚合 Store 接口、`IEmbeddingProvider`、`Citation`。AI 与 Application 都只依赖它，彼此不反向引用。
- EF Core 与 Pgvector 只在 `Infrastructure`：原生 SQL（向量检索、队列认领、台账查询）与 `Pgvector.Vector` 的构造都在 Store 实现内，向量以 `float[]` 过界；`Api` 只保留 `Microsoft.EntityFrameworkCore.Design` 供 `dotnet ef` 生成迁移，代码不触碰 `SmartKbDbContext`。
- 写操作权限在 Application 服务层强制，端点只做角色粗筛；审计与探活属于宿主能力，放在 Api 层，业务服务零侵入。

**问答数据流**：

```
SignalR Ask(sessionId, kbIds, question)
  → 会话归属校验 + 历史消息加载 + 权限解析（可访问库集合，管理员不过滤）
  → 推送 session（会话 ID）→ 追问改写（可关闭，失败回退原问题）
  → 预检索注入上下文（省一次工具往返）
  → 工具注入：内置 search_knowledge / query_ledger + 后台登记的 HTTP 工具
    （按 可访问库 ∩ 工具知识库范围 ∩ 调用白名单 逐层过滤后才进 ChatOptions.Tools）
  → MAF ChatClientAgent 流式生成 → token / citations / done / error
  → 消息落库 + AI 观测落库（token / TTFT / 耗时 / 工具调用）
```

**文档入库流水线**：

```
上传 → Manage 权限校验 → 落盘 + 状态 Uploaded
  → 队列（Memory / Database）→ BackgroundService 消费
  → 解析(可选 OCR) → 切分(600字+100 overlap) → Embedding(批 32)
  → kb_chunks 入库 + 状态 Indexed / Failed(可重试)；Excel 台账逐行入 kb_ledger_rows
```

## 快速开始

### Aspire 统一开发入口

`hosting/SmartKB.AppHost` 使用 Aspire `17.0.1` 统一启动 pgvector 数据库、API 和 Vue/Vite 前端；`hosting/SmartKB.ServiceDefaults` 为 API 提供日志、指标、链路、服务发现与基础健康检查。需要 .NET 10 SDK、Aspire CLI `17.0.1`、Docker、Node.js 和 pnpm `12.29.0`。

先按 [Aspire 开发与部署说明](hosting/README.md) 配置本机 User Secrets，再从仓库根目录执行：

```powershell
aspire run
```

前端依赖会自动通过 pnpm 冻结锁文件安装。通过 Dashboard 的 `web` 入口访问应用；`aspire publish --output-path artifacts/aspire` 可生成独立 Compose 配置。现有生产部署入口见下文。

### Docker 一键部署（生产 / 演示）

以下命令从仓库根目录执行。部署文件集中在 `deploy/`，实际 `.env` 保留在仓库根目录。

```bash
cp deploy/.env.example .env
# 编辑 .env：至少设置 POSTGRES_PASSWORD、JWT_SECRET_KEY(≥32字符)、
#            ADMIN_INITIAL_PASSWORD，并按 Chat / Embedding 的 Mode 设置：
# Online：LLM_CHAT_API_KEY / LLM_EMBEDDING_API_KEY 必填
# 启动后在 RAG 配置 → 模型设置模式、地址、模型名称；Local 的 Key 可留空
docker compose --env-file .env -f deploy/docker-compose.yaml config --quiet
docker compose --env-file .env -f deploy/docker-compose.yaml up -d --build
```

打开 `http://localhost`（或 `WEB_PORT` 指定端口）登录。空库首次启动会创建默认管理员 `admin`，初始密码为 `.env` 中的 `ADMIN_INITIAL_PASSWORD`；Compose 要求该变量非空，**登录后立即修改**。修改此变量不会重置已有账号密码。

前端镜像使用 pnpm `12.29.0` 执行冻结锁文件安装并构建静态资源，最终由 Nginx 托管。Nginx 反代四类路径：`/api/`、`/hubs/`（WebSocket 升级）、`/v1/`（关闭 `proxy_buffering` 与 gzip、读超时 300s，保证 SSE 逐块下发）、`/health`（精确匹配，避免被 SPA 回退成 index.html），以及可选的 API 文档前缀 `/openapi/` 与 `/scalar`（默认关闭，开启后强制 Basic 鉴权）。OpenAI 网关、健康检查与 API 文档因此可直接经前端端口访问。数据库与 API 端口默认不映射到宿主机。

### 本地开发

需要 .NET 10 SDK、Node.js 22 或 24、pnpm `12.29.0`，以及启用 pgvector 的 PostgreSQL 17。以下命令均从仓库根目录执行；API 与前端需在两个终端分别运行。

NuGet 包版本统一在根目录 `Directory.Packages.props` 中管理（CPM）；各项目的 `PackageReference` 只声明包名及引用属性，新增或调整版本时修改中央文件。

共享构建属性（目标框架、可空引用与隐式 using）统一在 `Directory.Build.props` 中配置。仓库级 `NuGet.Config` 显式使用 nuget.org，清除继承的包源；本地开发与 Docker 构建使用同一套配置。

前端仅维护 `web/pnpm-lock.yaml`。安装依赖使用 `pnpm -C web install --frozen-lockfile`，新增依赖使用 `pnpm -C web add <包名>` 并提交锁文件；安装检查会拒绝其他包管理器或 pnpm 版本。

```powershell
# 1. 启动本地开发数据库（密码仅用于本地开发）
docker run -d --name smartkb-pg -p 5432:5432 -e POSTGRES_DB=smartkb -e POSTGRES_USER=smartkb -e POSTGRES_PASSWORD=smartkb pgvector/pgvector:pg17
```

```powershell
# 2. 终端一：按 Chat / Embedding 各自的 Mode 注入密钥并运行 API（请替换占位值）
$env:Llm__Chat__ApiKey = '<对话模型密钥>'
$env:Llm__Embedding__ApiKey = '<嵌入模型密钥>'
dotnet run --project src/SmartKB.Api --launch-profile http
# 验证 API 文档：http://localhost:5219/scalar（开发环境已开启，Basic 账号 docs / SmartKB@2026）
# OpenAPI JSON：http://localhost:5219/openapi/v1.json（同一 Basic 凭据）
```

```powershell
# 3. 终端二：运行前端（Vite 代理 /api 与 /hubs 到 5219）
pnpm --version  # 应输出 12.29.0
pnpm -C web install --frozen-lockfile
pnpm -C web run dev
# 打开 http://localhost:5173
```

`http` 启动配置使用 `Development` 环境，本地数据库连接与管理员初始密码来自 `appsettings.Development.json`（空库管理员为 `admin` / `SmartKB@2026`）。仓库根目录 `.env` 由 Docker Compose 读取，`dotnet run` 不会自动加载；直接运行 API 时用 `ConnectionStrings__Default`、`Llm__Chat__ApiKey`、`Llm__Embedding__ApiKey` 注入连接串和密钥。模式、地址及模型名称统一在 RAG 配置页面管理；旧的非密钥模型环境变量只用于首次导入。Aspire 托管时管理员密码由 `admin-password` 参数提供，并覆盖上述开发默认密码。

前端生产构建验证：`pnpm -C web run build`，产物位于 `web/dist/`。

### 重新发布（Windows 开发机 → Linux 服务器）

原生 .NET 10 file-based 单文件入口，无需额外脚本运行器。正式发布前使用 `--host user@server` 或 `SMARTKB_HOST` 指定自己的服务器，并确保 SSH 密钥登录可用；服务器需已部署到 `~/smartkb`，具备根目录 `.env` 和 Docker Compose：

```powershell
dotnet run --file deploy/publish.cs --          # 全量发布
dotnet run --file deploy/publish.cs -- api      # 只重建 API
dotnet run --file deploy/publish.cs -- web      # 只重建 Web
dotnet run --file deploy/publish.cs -- api --dry-run  # 仅预览，不部署
dotnet run --file deploy/publish.cs -- --package-only # 仅生成源码包，不连接服务器
```

脚本从自身所在的 `deploy/` 目录定位仓库根目录；从其他目录运行时，请传入 `publish.cs` 的实际路径。`SMARTKB_PROJECT` 可覆盖源码根目录，`SMARTKB_PKG` 可覆盖部署包路径，默认输出到系统临时目录中的 `SmartKB-deploy.tar.gz`。命令行支持 `--project-root`、`--package` 和 `--host` 覆盖配置，且无需按键退出。

正式发布会先构建 Release 解决方案，再打包、上传、备份远端 `.env` 与数据库、替换源码并重建指定服务。部署包排除实际 `.env`、测试、文档及构建产物，保留 `deploy/.env.example` 与构建配置。`--dry-run` 仅预览，不构建解决方案或连接服务器（.NET CLI 仍会编译发布工具本身）；`--package-only` 仅生成源码包。支持 `DRYRUN=1` 预览、`--skip-db-backup` 或 `SKIP_DB_BACKUP=1` 跳过数据库备份。详见 [重新发布手册](deploy/重新发布手册.md)。

## 核心设计

### 权限模型

- **角色粗筛**：Minimal API 端点上的授权策略（`Program.cs` 与各 `*Endpoints.cs` 的 `RequireAuthorization`），内置 admin / kb_manager / user。
- **知识库对象级**：所有针对具体库的写操作先过 `IKbAccessGuard.AssertManageAsync`（用户本人或所属角色有 `Manage` 授权，管理员短路）；`documentId` 与 `kbId` 强制绑定查询，杜绝跨库删改；授权入口防"给自己授权到无权库"。
- **文档级白名单**：`kb_document_grants`，无记录 = 跟随库权限；有记录 = 仅白名单用户/角色 + 库管理员可检索到（Manage 不受限）。过滤在向量路、关键词路、台账查询、文档列表四处同源下推。
- **管理员单一真相源**：`admin` 角色 ≡ 系统管理员，`sys_users.IsAdmin` 只是角色派生的冗余列；创建/更新用户、JWT 签发、检索权限、网关身份、后台菜单全部走同一判定，启动时自愈存量错配。

### 台账查询（非 Text2SQL）

`query_ledger` 只接受"字段 + 操作符 + 值"的结构化过滤参数（由 LLM 抽取，最多 8 个条件），服务端做字段白名单 + 6 种操作符校验后拼参数化查询——杜绝 LLM 直接生成 SQL 的注入与越权风险。需要总数、合计、平均值、最值时由模型传 `aggregate`，数据库一条聚合语句算出，不让模型自己把明细加起来。数值比较只在该字段为数字的行上进行，列里混有"待定"这类非数字不会让查询失败；筛选值里的日期统一成 ISO 格式再比较。

### 工具安全边界

后台「工具注册表」登记的 HTTP 工具受四条运行时硬约束：① 参数只替换 URL 的 path/query 并 URL 编码，拼完断言主机未变（LLM 无法把请求打到别的机器）；② 密钥只存环境变量名，值运行时读取、不进日志与前端——注入位置支持请求头（`AuthHeaderName`）或查询参数（`AuthQueryParam`），两者二选一，Query 凭据在主机断言之后追加并对值做 URL 编码，`AuthValuePrefix`（如 `Bearer `）仅对请求头生效；③ 响应按字符限长、不跟随 3xx；④ 任何失败降级为可读文本，问答不中断。保存时与加载时双重静态校验：除主机白名单外，URL 模板里写死的 `token=` / `apikey=` / `secret=` 等疑似凭据参数会被直接拒绝（这些值会明文进库、进后台列表），只能改走「鉴权」配置；部署可用 `Tools__AllowedHosts` 锁死目标主机。建议只登记只读接口。需要下发或修改类接口时，打开工具的「人工确认」开关：问答中每次调用前都会在对话页弹窗，用户点"允许执行"才会真正请求上游，拒绝、超时、断开一律不执行。

> 升级提示：若已有工具的 URL 模板里带着上述凭据参数，新校验会在加载时跳过该工具（日志 `工具 xxx 配置不合法，已跳过加载`），问答主流程不受影响但该工具会失效。请先查出并改为「鉴权」配置：
>
> ```sql
> SELECT id, name, url_template FROM sys_agent_tools
> WHERE url_template ~* '[?&](token|access_token|apikey|api_key|key|secret|password|passwd|sign)=';
> ```

### 检索与回答层评测（管理员）

后台「检索评测」面板只对管理员展示，检索层与回答层共用同一批用例（`sys_eval_cases`），但分端点触发、分开落库：

- **检索层**（`POST|GET /api/eval/runs`）：按当前 TopK 快照检索，按期望文档 ID 计算 `HitRate@K` 与 `MRR`，只落 `sys_eval_runs`。
- **回答层**（`POST|GET /api/eval/answer-runs`）：每题按当前 TopK 检索一次，把片段原文固定拼进提示词生成答案（温度 0、超时 60s、最多 1024 tokens），再经两层判分——关键词确定性判定（大小写不敏感，空关键词视为通过）与 LLM 裁判（温度 0、超时 15s、最多 200 tokens，只接受 `{"verdict":"pass|fail"}`）。结果落 `sys_eval_answer_runs`。
- **fail-closed**：检索失败、答案生成失败、裁判调用失败或输出不可解析一律记 `Error`，不当通过；`AnswerPassRate` 分母只算有效判定（`CaseCount - JudgeErrorCount`），空评测集指标为 0 而不是满分。
- 关键词在入库时清洗：Trim、去空串、去重，最多 10 个、单个不超过 50 字符；评测证据拼装与线上共用 `EvidenceFormatter`。
- 成本：回答层每题最多两次模型调用，在请求内同步执行，用例多时分批触发。

### OpenAI 兼容网关（默认关闭）

Compose 部署时，在 `.env` 中设置 `GATEWAY_ENABLED=true`、`GATEWAY_API_KEY` 和 `GATEWAY_SERVICE_USERNAME` 后重建 API。直接运行 API 时，启动前设置对应环境变量 `Gateway__Enabled=true`、`Gateway__ApiKey` 和 `Gateway__ServiceUsername`。服务账号需已创建、启用并获知识库授权。

以下为 Bash 下直连本地 API 的示例；生产环境应使用已配置 `/v1/` 反代的实际地址：

```bash
export GATEWAY_API_KEY='<与服务端配置一致的网关密钥>'
curl http://localhost:5219/v1/chat/completions \
  -H "Authorization: Bearer $GATEWAY_API_KEY" -H 'Content-Type: application/json' \
  -d '{"model":"smartkb","messages":[{"role":"user","content":"保修期多久？"}]}'
# 流式加 "stream":true（标准 SSE + data: [DONE]）；引用走扩展字段 smartkb_citations
```

Key 绑定真实服务账号（权限完全按该账号计算，**切勿绑 admin**），SHA256 + 定长比较；也接受现有用户 JWT。权限不因协议放宽：`kb_ids` / `model=smartkb:1,2` 只是请求范围，仍与账号可访问库求交；system 消息默认忽略（`Gateway__AllowSystemPrompt=true` 才允许覆盖）。每次调用落会话、消息与 AI 观测，与 SignalR 共用面板。

### 企业集成（均可选，默认关闭）

- **LDAP/AD**：本地密码优先，本地失败且启用时走 search-then-bind 域控验证；通过自动开通本地账号（随机哈希，本地密码路径不可登录）并挂 `LDAP_DEFAULT_ROLE`。登录名 RFC 4515 转义防过滤器注入；绑定密码只走环境变量。
- **OCR sidecar**：`OCR_ENDPOINT` 指向客户自备 HTTP OCR 服务，扫描件 PDF 自动补文本；未启用或失败维持原行为。

## 数据库核心表

| 表 | 说明 |
|---|---|
| `kb_knowledge_bases` | 知识库，`field_schema`(jsonb) 定义客户自定义元数据字段（含 `filterable` 标记） |
| `kb_documents` / `kb_chunks` | 文档（status: Uploaded/Parsing/Indexed/Failed）与分块（`embedding vector(1024)` + metadata jsonb） |
| `kb_ledger_rows` | 台账结构化数据（`RowDataJson` text，每行一个 JSON 对象；查询时转 jsonb 取键） |
| `kb_permissions` | 库级 ACL（user_id \| role_id 二选一，Read / Manage），KbId 外键级联删除 |
| `kb_document_grants` | 文档级白名单（无记录 = 跟随库权限） |
| `sys_users` / `sys_roles` / `sys_user_roles` | 标准 RBAC，`IsAdmin` 为角色派生冗余列 |
| `chat_sessions` / `chat_messages` | 会话与消息，messages 含 citations (jsonb) |
| `sys_settings` | `rag.*` / `llm.*` 运行时配置覆盖 |
| `ai_invocation_logs` | 每次问答一条：token / TTFT / 耗时 / 工具调用 / 成败 |
| `sys_audit_logs` | 每次 HTTP 写操作一条（只记元数据；SignalR 审批走审批表） |
| `sys_tool_approval_logs` | 工具调用审批的结算记录（批准 / 拒绝 / 超时 / 断开 / 撤销），摘要不含密钥与接口地址 |
| `sys_agent_tools` / `sys_agent_tool_grants` | 配置化 HTTP 工具（只存密钥变量名与鉴权方式）与调用白名单 |
| `sys_embedding_rebuild_jobs` / `sys_embedding_rebuild_vectors` | 嵌入模型重建任务与重建期临时向量，成功后原子切换、失败保留旧向量 |
| `sys_eval_cases` / `sys_eval_runs` / `sys_eval_answer_runs` | 评测用例（应命中文档 + 期望关键词）与检索层 / 回答层运行记录（TopK 快照、汇总指标、逐题明细 jsonb） |

## 配置（生产环境密钥只走环境变量）

| 配置 | 环境变量 | 说明 |
|------|----------|------|
| 数据库 | `POSTGRES_PASSWORD`（compose） | 连接串由 compose 组装；本地开发用 `ConnectionStrings__Default` |
| JWT 密钥 | `JWT_SECRET_KEY`（Compose）/ `Jwt__SecretKey`（直接运行 API） | ≥32 字符；生产环境用环境变量注入 |
| 管理员初始密码 | `ADMIN_INITIAL_PASSWORD`（Compose）/ `SmartKB__AdminInitialPassword`（直接运行 API） | 仅用于空库初始化，首次部署后必须修改 |
| LLM Chat | 页面「RAG 配置 → 模型」；密钥 `LLM_CHAT_API_KEY`（Compose） | Aspire 用 `chat-api-key`；对话参数保存后对新请求生效 |
| LLM Embedding | 页面「RAG 配置 → 模型」；密钥 `LLM_EMBEDDING_API_KEY`（Compose） | Aspire 用 `embedding-api-key`；固定 1024 维，已有向量时需重建并应用 |
| 外部 Rerank | `RERANK_API_KEY` 等 | 选填；未配置或失败自动降级启发式 |
| 文件存储 | `SmartKB__FileStoragePath` | Docker 固定 `/app/storage`（`kbstorage` 卷） |
| CORS 白名单 | `SmartKB__CorsAllowedOrigins__0`、`__1` 等 | 对应配置数组 `SmartKB:CorsAllowedOrigins`；生产默认不开放（Nginx 同源反代），开发允许 `http://localhost:5173`；Compose 需显式追加环境变量映射 |
| 工具主机白名单 | `TOOLS_ALLOWED_HOSTS` | 选填；填了之后后台只能登记这些主机 |
| 业务系统密钥 | 按后台登记的变量名（如 `ERP_API_TOKEN`） | 库里只存变量名，`.env` 配置后还需在 compose `api.environment` 列出 |
| OpenAI 网关 | `GATEWAY_ENABLED` 等 | 默认关闭；Key 仅环境变量 |
| LDAP/AD | `LDAP_ENABLED` / `LDAP_SERVER` 等 | 默认关闭；绑定密码仅环境变量 |
| OCR | `OCR_ENABLED` / `OCR_ENDPOINT` 等 | 默认关闭 |
| API 文档 | `API_DOCS_ENABLED` / `API_DOCS_USERNAME` / `API_DOCS_PASSWORD` | 默认关闭；开启后 `/scalar` 与 `/openapi/v1.json` 可用，强制 HTTP Basic 鉴权；文档会暴露全部内部路由与 DTO 结构 |
| 队列模式 | `QUEUE_MODE`（Compose）/ `SmartKB__QueueMode`（直接运行 API） | `Memory`（默认）/ `Database`；api 多实例部署需切 `Database`，并调整固定容器名、共享存储与负载均衡配置 |

表中其他 `LLM_*`、`RERANK_*`、`TOOLS_*`、`GATEWAY_*`、`API_DOCS_*`、`LDAP_*`、`OCR_*` 变量由 `deploy/docker-compose.yaml` 映射为 .NET 配置键；直接运行 API 时请使用该文件 `api.environment` 左侧的名称。

## API 一览

业务 API 使用 JWT Bearer（SignalR 走 query string `?access_token=`）；登录与健康检查允许匿名访问，OpenAI 网关支持专用 API Key 或已有 JWT。标注（admin）的仅管理员可用。

- `POST /api/auth/login` · `GET /api/auth/me` · `POST /api/auth/change-password`
- `GET/POST /api/users` · `PUT /api/users/{id}` · `PUT /api/users/{id}/password` 重置密码（均为 admin）
- `GET/POST /api/roles` · `DELETE /api/roles/{id}`（均为 admin）
- `GET/POST /api/kbs` · `PUT/DELETE /api/kbs/{id}` 知识库 CRUD（非管理员仅见被授权库）
- `GET /api/kbs/{kbId}/permissions` · `POST /api/kbs/permissions` · `DELETE /api/kbs/permissions/{permissionId}` 授权管理
- `POST /api/kbs/{kbId}/documents`（multipart，文件字段 `file`，可选 JSON 字符串字段 `metadataJson`，旧字段 `metadata` 将被忽略）上传 → 异步入库 · `GET` 列表 · `POST {id}/retry` · `DELETE {id}` · `GET/PUT {id}/grants` 文档级授权
- `GET/POST /api/chats` · `DELETE /api/chats/{id}` · `GET /api/chats/{id}/messages` 会话与历史
- `GET /api/ai-usage/summary|daily|recent`（admin）AI 观测
- `GET/PUT /api/settings` · `POST /api/settings/reset`（admin）RAG 与模型运行时配置
- `POST /api/settings/models/rebuild|cancel|test`（admin）嵌入模型重建、取消重建、连通性测试
- `GET /api/audit-logs` · `GET /api/audit-logs/approvals`（admin）审计日志与工具审批记录
- `GET/POST /api/eval/cases` · `DELETE /api/eval/cases/{id}` · `POST/GET /api/eval/runs` · `POST/GET /api/eval/answer-runs`（均为 admin）评测用例、检索层评测与回答层评测（回答层每题最多两次模型调用）
- `GET/POST /api/agent-tools` · `GET/PUT/DELETE /api/agent-tools/{id}` · `PATCH /api/agent-tools/{id}/enabled` · `POST /api/agent-tools/test` · `GET/PUT /api/agent-tools/{id}/grants`（admin）工具管理
- `GET /v1/models` · `POST /v1/chat/completions` OpenAI 兼容网关（默认关闭）
- `GET /health`（匿名）分项健康检查；`unhealthy` 503 / `degraded` 200
- `GET /openapi/v1.json` · `GET /scalar` API 文档（默认关闭；开启后需 Basic 鉴权，`/scalar` 302 到 `/scalar/`）

**SignalR 协议**（`/hubs/chat?access_token=<JWT>`）：客户端调用 `Ask(sessionId, kbIds, question)`（sessionId 传 null 自动建会话，kbIds 传空数组检索全部有权限的库）；服务端事件 `session`（会话 ID，开始生成前推送）、`token`（增量文本）、`citations`（引用数组，按序号顺序）、`done`（`{sessionId, answer}`）、`error`。工具开启「人工确认」时，调用前服务端先推 `approval_request`（`{id, toolName, summary}`），客户端用 `Approve(requestId, approved)` 放行或拒绝；未响应、拒绝、断开一律不执行。复用 sessionId 会加载该会话历史；未正常完成的回答会写入占位消息。

## 项目结构

```
SmartKB/
├─ SmartKB.slnx                .NET 解决方案入口
├─ Directory.Build.props       共享目标框架与编译属性
├─ Directory.Packages.props    NuGet 包版本集中管理（CPM）
├─ NuGet.Config                仓库级 NuGet 包源
├─ aspire.config.json          Aspire CLI 的 AppHost 入口
├─ hosting/SmartKB.AppHost     Aspire 17 编排：pgvector / API / Vite 与 Compose 发布
├─ hosting/SmartKB.ServiceDefaults  API 共享的日志、指标、链路、服务发现与健康检查配置
├─ src/SmartKB.Domain          用户/角色/知识库/文档/会话/观测/审计/工具/授权等实体与枚举
├─ src/SmartKB.Abstractions    端口与配置契约（Store / Embedding / 设置提供者 / Citation），零第三方包依赖
├─ src/SmartKB.Infrastructure  EF Core + Npgsql + pgvector、14 个迁移、种子（含启动自愈）
├─ src/SmartKB.Application     业务服务（认证/用户/角色/知识库/文档/会话/观测/配置中心/审计/工具管理）
│                              + IKbAccessGuard 对象级授权守卫 + ILdapDirectory 抽象
├─ src/SmartKB.AI              AI 层：解析(docx/pdf/xlsx/txt/md + OCR) / 切分 / Embedding / RAG 检索（元数据过滤、
│                              RRF 融合、重排）/ 追问改写 / MAF 编排器 / 配置化工具（定义校验、HTTP 执行器、
│                              动态 AIFunction、注册表）/ 运行时模型切换（SwitchableChatClient）
│                              / 检索层与回答层评测（EvalRunner、AnswerEvalRunner、关键词判定与裁判）
├─ src/SmartKB.Api             宿主：JWT、11 组 Minimal API 端点、SignalR Hub、审计端点过滤器（组级挂载）、
│                              Health/ 分项探活、Gateway/ OpenAI 网关、Ldap/ 目录服务
├─ tests/SmartKB.Tests         xUnit v3 单元测试与回归测试
├─ tests/SmartKB.Hosting.Tests Aspire 真实服务启动、前端代理及健康检查测试
├─ web/                        Vue 3.5.47 前端：Chat（问答）/ Admin（管理后台 8 个面板）/ Login
│  ├─ package.json             pnpm 12.29.0 版本声明与安装检查
│  ├─ pnpm-lock.yaml           前端依赖锁文件
│  └─ pnpm-workspace.yaml      esbuild / vue-demi 构建脚本白名单 + 双架构原生依赖声明
├─ deploy/                     docker-compose.yaml / .env.example / publish.cs / 部署文档 / 重新发布手册
└─ docs/                       文档
   ├─ design/                  架构图 architecture.html
   └─ assets/                  项目横幅 banner.svg
```

前端管理后台（`web/src/components/`）：`UsersPanel` 用户 · `RolesPanel` 角色 · `KbPanel` 知识库（文档上传/状态/字段 schema/库授权/文档授权）· `ToolsPanel` 工具注册表（参数/模板/试运行/调用授权/知识库范围）· `SettingsPanel` RAG 与模型配置 · `UsagePanel` AI 观测 · `AuditPanel` 审计日志 · `ApprovalPanel` 工具审批记录（批准/拒绝/超时/断开/撤销的结算结果）。后五个入口仅管理员可见（服务端同样强制）。

## 测试

使用 xUnit v3（`xunit.v3.mtp-off`，版本由 CPM 管理），目标框架保持 `net10.0`。选择官方无 MTP 变体以保留 VSTest、Visual Studio 测试发现和 Coverlet 覆盖率采集；测试项目按 v3 要求编译为可执行程序。

```bash
dotnet test SmartKB.slnx
dotnet test SmartKB.slnx --filter 'Category!=Hosting' # 不启动 Docker 与前端的快速回归
dotnet test SmartKB.slnx --collect:"XPlat Code Coverage"
```

完整测试需要 Docker、Node.js、pnpm 与 Aspire CLI；宿主测试使用独立测试数据库与临时存储，不调用外部收费模型。详见 [Aspire 测试说明](hosting/README.md#测试)。

覆盖：权限守卫与文档/工具授权闭环、切分边界、文档归属、检索增强（元数据白名单/操作符/RRF 融合/重排降级）、多轮历史与追问改写、台账筛选与数据库聚合、配置中心与模型运行时切换、审计与容错、健康分级、工具安全边界（host 固定/密钥不回显/响应截断/失败降级/Query 凭据注入与 URL 写死凭据拦截）、引用溯源（编号稳定/重复命中回填/并发一致/摘要按码点截断）、网关协议（SSE/usage/错误格式/权限闭包）、LDAP 开通与转义、OCR 门槛、队列双模式语义、admin 角色统一、AI 观测聚合（含 PostgreSQL 方言翻译回归）。

## 文档与边界

- [Aspire 开发与部署](hosting/README.md) — 统一启动、参数、存储、Compose 发布与宿主测试
- [部署文档](deploy/部署文档.md) — 生产部署、配置项、常见问题
- [重新发布手册](deploy/重新发布手册.md) + [发布工具](deploy/publish.cs) — 重新发布流程与命令
- [部署环境变量示例](deploy/.env.example) + [Compose 配置](deploy/docker-compose.yaml) — 环境变量与容器配置
- [前端依赖声明](web/package.json) + [NuGet 中央版本](Directory.Packages.props) — 依赖版本依据

**明确不做**：字段级权限（用文档拆分满足）、自由 Text2SQL、审计请求体记录、HA 编排（Database 队列已支持多实例扩容，负载均衡与告警编排按单机 Compose 交付定位）、LDAP 密码双向同步。
