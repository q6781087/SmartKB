# AGENTS.md — SmartKB 项目协作约定

本文件面向 AI Agent（智能体）：在动手前先读它，按“任务类型 → 修改入口 → 验证方式”定位，不要凭记忆或旧文档猜测当前实现。

> 优先级：**本文件的“当前状态”与源码/锁文件优先于 README 中的版本号描述**。README 的业务语义仍然有效，但部分版本数字滞后（见 §1.3）。

---

## 0. AI Agent 工作准则

1. **先确认工作区**：执行 `git status --short --branch`，不要覆盖用户未提交改动；不要主动切分支、重置或强制推送。
2. **先定位再修改**：用目录/文件搜索找到真实入口，不臆造类名、接口名、路由或配置项。
3. **前后端分开验证**：后端改动跑 `dotnet test`/`dotnet build`；前端改动跑 `pnpm -C web run build`；依赖改动还要跑审计与 peer 检查。
4. **密钥绝不入库**：ApiKey、JWT Secret、LDAP Bind Password、数据库密码等只能来自环境变量 / User Secrets / 部署配置；不要写进 `appsettings.json`、`sys_settings`、前端或日志。
5. **只在用户明确要求时提交/推送**：默认只修改文件并报告。提交说明用中文，沿用 `chore(deps):` / `fix(deps):` / `docs:` / `feat:` 等前缀。
6. **变更后同步文档要克制**：只有用户要求时才新建文档；若改动改变了配置键、路由或部署变量，优先更新已有 README / 部署文档，不新建平行文档。

---

## 1. 项目定位与当前状态

### 1.1 项目是什么

SmartKB 是可私有化交付的企业知识库智能问答系统：上传文档 → 解析/切分/向量化 → 带出处的 RAG 问答；另含 Excel 台账结构化查询、配置化 HTTP 工具、OpenAI 兼容网关、LDAP/OCR 可选集成、审计与 AI 观测。

默认交付形态是 Docker Compose 三容器：`db`（pgvector/pg17）+ `api`（ASP.NET Core :8080）+ `web`（Nginx :80）。Nginx 同源反代 `/api/`、`/hubs/`（WS 升级）、`/v1/`（SSE 不缓冲）、`/health`（精确匹配），以及可选的 API 文档前缀 `/openapi/` 与 `/scalar`（默认关闭，开启后强制 Basic 鉴权）；**当前继续用 Nginx，不做 YARP 迁移**。

### 1.2 当前工作分支

编写本文件时的工作分支为 `refactor/clean-architecture`，远程为 `https://github.com/sugarst/SmartKB.git`。近期改动主线是“架构重构 + 依赖升级”：后端 NuGet 收敛升级、MAF 升级、前端 Vue/Vite 大版本升级、pnpm 工具升级。

### 1.3 当前真实版本（以源码/锁文件为准）

| 类别 | 当前版本 |
|---|---|
| .NET | `net10.0`，Nullable + ImplicitUsings 由 `Directory.Build.props` 统一 |
| Microsoft Agent Framework | `Microsoft.Agents.AI` / `.OpenAI` / `.Abstractions` = `1.29.0` |
| EF Core / Npgsql | EF Core `10.0.16`，Npgsql.EntityFrameworkCore.PostgreSQL `10.0.4`，Pgvector.EntityFrameworkCore `0.3.0` |
| Aspire | `17.0.1`（AppHost / ServiceDefaults / Testing） |
| 安全固定 | `Microsoft.Bcl.Cryptography` 固定 `10.0.16`（CVE-2026-128145） |
| Vue 前端 | Vue `3.5.47`，Vite `8.4.2`，`@vitejs/plugin-vue` `6.1.1`，Pinia `4.1.0`，Vue Router `5.7.1` |
| 前端运行依赖 | `@microsoft/signalr` `10.0.11`（精确固定），Element Plus `2.14.9`，axios `1.22.0`，DOMPurify `3.5.1`，Marked `18.4.1` |
| 包管理器 | `pnpm 12.29.0`，`packageManager` 与 `engines.pnpm` 双固定，`preinstall` 校验精确版本 |
| 测试 | xUnit v3（`xunit.v3.mtp-off 4.0.4`）+ VSTest runner |

README 已按上述版本同步；若后续文档再次滞后，以本文件、源码与锁文件为准。当前 API 已全部迁移到 **Minimal API 端点**，不再注册 MVC 控制器管道。

---

## 2. 仓库地图

```text
SmartKB/
├─ AGENTS.md                         本文件：AI Agent 协作约定
├─ SmartKB.slnx                      .NET 解决方案入口
├─ Directory.Build.props             net10.0 / Nullable / ImplicitUsings
├─ Directory.Packages.props          NuGet CPM 中央版本（唯一改版本的位置）
├─ NuGet.Config                      仓库级 NuGet 源（nuget.org）
├─ aspire.config.json                Aspire CLI 的 AppHost 入口
├─ hosting/
│  ├─ SmartKB.AppHost                Aspire 编排：pgvector / API / Vite / Compose 发布
│  └─ SmartKB.ServiceDefaults        API 共享日志、指标、链路、服务发现、健康端点
├─ src/
│  ├─ SmartKB.Abstractions           端口、配置契约、DTO 依赖的最小抽象层
│  ├─ SmartKB.Domain                 实体与枚举（无框架依赖优先）
│  ├─ SmartKB.Application            业务服务、权限守卫、配置中心、网关鉴权抽象
│  ├─ SmartKB.Infrastructure         EF Core/Npgsql/pgvector、Store 实现、迁移、种子
│  ├─ SmartKB.AI                     解析/切分/Embedding/RAG/追问改写/MAF 编排/工具执行
│  └─ SmartKB.Api                    宿主：Minimal API 端点、SignalR Hub、JWT、审计、网关、健康
├─ tests/
│  ├─ SmartKB.Tests                  单元与回归测试（xUnit v3）
│  └─ SmartKB.Hosting.Tests          Aspire 真实服务/前端代理/健康端点测试
├─ web/
│  ├─ package.json                   前端依赖与 pnpm 版本固定
│  ├─ pnpm-lock.yaml                 唯一锁文件（含 packageManagerDependencies）
│  ├─ pnpm-workspace.yaml            allowBuilds（esbuild / vue-demi）+ supportedArchitectures.cpu=[x64, arm64]
│  ├─ vite.config.js                 Vite 8 + /api /hubs /v1 /health 开发代理
│  └─ src/                           Vue 3 应用：api / router / stores / views / components
├─ deploy/
│  ├─ docker-compose.yaml            生产 Compose（db + api + web）
│  ├─ .env.example                   环境变量模板
│  ├─ publish.cs                     .NET 10 file-based 发布工具
│  ├─ 部署文档.md / 重新发布手册.md    部署说明
└─ docs/
   ├─ design/architecture.html       交互式多视图架构图（总览/问答/入库/部署拓扑）
   └─ assets/banner.svg              项目横幅
```

---

## 3. 架构与依赖方向

### 3.1 分层原则

Clean Architecture 简化版：

```text
Api ──► Application ──► Abstractions ◄── Infrastructure
 │            │                 ▲             │
 │            └──► Domain       │             └──► EF Core / PostgreSQL
 └──► AI ───────────────────────┘
          └──► OpenAI 兼容 Chat / Embedding / Rerank / OCR / HTTP 工具
```

- `SmartKB.Abstractions`：放端口接口与配置契约，例如 `ILlmSettingsProvider`、`IRagSettingsProvider`、`IEmbeddingProvider`、各类 Store 接口。AI 层不反向引用 Application。
- `SmartKB.Domain`：实体与枚举，尽量保持无基础设施依赖。
- `SmartKB.Application`：业务服务与对象级授权（`IKbAccessGuard`），Scoped 生命周期跟随请求。
- `SmartKB.Infrastructure`：Store 实现全部 Scoped，与 `SmartKbDbContext` 共享同一工作单元。
- `SmartKB.AI`：算法与外部协议适配，单例/Scoped 混用见 `DependencyInjection.cs`。
- `SmartKB.Api`：只做装配与接入，不写业务规则；所有业务路由在 `src/SmartKB.Api/Endpoints/*Endpoints.cs`，由 `Program.cs` 调用 `Map*Endpoints()` 统一挂载。

### 3.2 关键依赖倒置

- `IRagSettingsProvider` / `ILlmSettingsProvider` 定义在 Abstractions，实现是 Application 的 `SettingsService`（读 `sys_settings`）。
- AI 层用 `TryAddSingleton` 注册静态回退实现；Application 先注册时不会被覆盖，保证 AI 层可独立单测。
- 单例消费者（如 `SwitchableChatClient`、`ConfiguredEmbeddingProvider`）通过 `IServiceScopeFactory` 解析 Scoped 配置提供者。

### 3.3 DI 生命周期速查

| 类型 | 生命周期 | 注意 |
|---|---|---|
| `IUserStore` / `IDocumentStore` / `IRetrievalStore` 等 Store | Scoped | 与 DbContext 同一 UoW |
| 绝大多数 Application Service、`IKbAccessGuard` | Scoped | 不要注入到 Singleton 构造函数 |
| `SettingsCache`、`AgentToolCache`、`ApprovalBroker`、`SwitchableChatClient` | Singleton | 需要 Scoped 依赖时用 `IServiceScopeFactory` |
| `IChatClient` | Singleton 包装器 | `SwitchableChatClient` 按运行时配置缓存内部客户端 |
| `IEmbeddingProvider` | Singleton 包装器 | `ConfiguredEmbeddingProvider` 每次取当前已激活配置快照 |

---

## 4. 关键业务链路（改动前先看这里）

### 4.1 RAG 问答

```text
SignalR Ask(sessionId, kbIds, question)
  → 会话归属校验 + 历史加载 + 可访问库解析（admin 不过滤）
  → 推送 session
  → 追问改写（可关闭，失败回退原问题）
  → 预检索注入上下文
  → 工具注入：内置 search_knowledge / query_ledger + 后台 HTTP 工具
    （可访问库 ∩ 工具范围 ∩ 调用白名单，过滤发生在注入模型之前）
  → MAF ChatClientAgent 流式生成
  → token / citations / done / error
  → 消息落库 + AI 观测落库（token / TTFT / 耗时 / 工具调用）
```

主入口：`src/SmartKB.AI/Agent/ChatOrchestrator.cs`、`src/SmartKB.Api/Hubs/ChatHub.cs`、`src/SmartKB.Api/Endpoints/ChatEndpoints.cs`。

### 4.2 文档入库

```text
上传 → Manage 权限校验 → 落盘 + status=Uploaded
  → 队列（Memory 单实例 / Database 多实例 SKIP LOCKED）
  → DocumentProcessingHost 消费
  → 解析（docx/pdf/xlsx/txt/md，可选 OCR）→ 切分（600 + 100 overlap）
  → Embedding（批 32，1024 维）→ kb_chunks 入库
  → status=Indexed / Failed(可重试)；Excel 另入 kb_ledger_rows
```

主入口：`src/SmartKB.AI/Ingestion/*`、`src/SmartKB.AI/Parsing/*`、`src/SmartKB.AI/Chunking/TextChunker.cs`。

### 4.3 权限模型

- 角色粗筛在接入层；**对象级写权限必须在 Application 服务层通过 `IKbAccessGuard.AssertManageAsync` 强制**，端点只做粗筛。
- `Read = 1`、`Manage = 2`，`Manage` 隐含 `Read`；用户直接授权 ∪ 角色授权。
- `admin` 是管理员唯一真相源：聊天与网关共用 `GetAccessibleKbIdsQuery`，对 admin 返回 `null` 表示不过滤，无授权的普通用户返回空列表。`IsAdmin` 是角色派生的冗余列，启动时自愈。
- 文档级白名单 `kb_document_grants`：无记录 = 跟随库权限；有记录 = 仅白名单用户/角色 + 库管理员可检索。过滤在向量路、关键词路、台账、文档列表同源下推。
- JWT `ExpireMinutes = 720`；撤销角色后已签发令牌仍可能有效，需要重新登录或等待过期。

### 4.4 LLM 配置（已解耦）

```text
Llm:Chat      { Mode, BaseUrl, ChatModel, ApiKey }
Llm:Embedding { Mode, BaseUrl, EmbeddingModel, EmbeddingDims, ApiKey }
```

- `Mode` 只有 `Local` / `Online`；具体厂商由 BaseUrl + 模型名决定。
- `Local`：Ollama、Foundry Local 等 OpenAI 兼容端点；ApiKey 可空，SDK 空串用 `ollama` 占位。
- `Online`：智谱、Agnes 等 OpenAI 兼容端点；ApiKey 必填。
- 非密钥参数可在后台「RAG 配置 → 模型」热更新；**ApiKey 永远只来自环境变量**。
- 嵌入维度固定 `vector(1024)`。更换嵌入模型/端点必须走“重建并应用”，不能只改配置。

关键文件：`src/SmartKB.Abstractions/Configuration/LlmSettings.cs`、`src/SmartKB.AI/Chat/*`、`src/SmartKB.AI/Embedding/*`、`src/SmartKB.Application/Services/ModelConfiguration.cs`、`EmbeddingRebuildService.cs`。

### 4.5 工具安全边界

后台登记的 HTTP 工具有四条硬约束：主机固定防 SSRF；密钥只存环境变量名；响应限长且不跟随重定向；任何失败降级为可读文本。调用白名单与知识库范围在注入模型前过滤。需要写操作时打开“人工确认”，由 SignalR 审批流程放行。

密钥注入支持请求头（`AuthHeaderName`）或查询参数（`AuthQueryParam`），两者**二选一**，值一律从 `AuthEnvVar` 指定的环境变量读取，不入库、不回显、不进日志。URL 模板里写死的 `token=` / `apikey=` / `secret=` 等会被 `AgentToolValidator` 的 `CredentialParamRegex` 直接拒绝——这是“密钥不入库”在配置入口的把关。

### 4.6 可选集成

默认关闭：OpenAI 兼容 `/v1` 网关、LDAP/AD、OCR sidecar、外部 Rerank API、API 文档（`/scalar` 与 `/openapi/v1.json`，`ApiDocs` 配置节开启并需 Basic 鉴权）。网关 Key 绑定真实服务账号，**不要绑 admin**。队列模式 `Memory` / `Database`，多实例必须 `Database`。

### 4.7 引用溯源（答案与片段对应）

```text
检索命中 → CitationAccumulator.Add(chunks) 编全局序号 [n]（1 起）
  → 片段以 "[n] 正文" 注入提示词，并要求模型在句尾标注 [n]
  → citations 累积，随 Done 落库 → 前端按数组顺序渲染 "[n] 文件名 · 第x段"
```

编号统一由 `CitationAccumulator`（`src/SmartKB.AI/Agent/ChatOrchestrator.cs`）维护，三条不变量在改动时必须保持：

1. **序号稳定**：重复命中的片段回填既有序号，不重新编号。
2. **返回等长**：`Add` 的返回值与入参逐个对应，即使整批都是重复命中也要逐个给号——调用方 `FormatResults` 是按 `chunks` 下标取号的，缺号会错位、越界直接抛 `ArgumentOutOfRangeException`。
3. **并发安全**：并行工具调用会同时进 `Add`，编号分配与 `chunkId` 字典必须在 `_gate` 内成对更新；`Citations` 返回锁内快照，不要改回直接暴露内部 list。

- 引用与答案的对应是**尽力而为**：模型不标注 `[n]` 时引用列表照常展示，不回退、不报错。
- 前端序号取 `v-for` 的 index（`web/src/views/Chat.vue`），所以后端 `citations` 的顺序就是展示序号，**落库前不要重排或去重**。
- 回归用例：`tests/SmartKB.Tests/CitationNumberingTests.cs`（跨调用重复命中、整批重复、混合错位、并发一致、摘要按码点截断）。

### 4.8 检索评测与回答层评测（仅管理员）

```text
管理后台「检索评测」面板（EvalPanel.vue）
  → EvalEndpoints：/api/eval/cases（增删查）· /runs（检索层）· /answer-runs（回答层）
    组级：RequireAuthorization + 管理员过滤器 + 审计过滤器；IEvalService 内再 RequireAdmin 复核
  → IEvalService：关键词清洗入库（Trim / 去空 / 去重 / ≤10 个 / 单个 ≤50 字符）
  ├─ 检索层：EvalRunner → 按当前 TopK 检索，HitRate@K / MRR，落 sys_eval_runs
  └─ 回答层：AnswerEvalRunner → 每条用例按 TopK 检索一次，固定证据生成答案（温度 0，60s / 1024 tokens）
        → KeywordJudge 确定性判定（大小写不敏感，空关键词视为通过）
        → LlmAnswerJudge 裁判（温度 0，15s / 200 tokens，仅接受 JSON pass|fail）
        → 落 sys_eval_answer_runs
```

回答层判分口径（改动必须保持）：

1. **fail-closed**：检索失败、答案生成失败、裁判调用失败或输出不可解析/verdict 不在白名单，一律 `AnswerVerdict.Error`；单题失败记 Error 不中断整轮，也不得把 Error 当 pass。
2. **分母口径**：`AnswerPassRate = Pass / (CaseCount - JudgeErrorCount)`；`KeywordPassRate = 关键词全命中数 / CaseCount`；空评测集指标为 0，不是满分。
3. **证据口径**：评测证据拼装复用 `EvidenceFormatter`（与线上同源）；评测不带追问改写/多轮/工具，`caller=null`（管理员视角，不套用户文档白名单）。
4. **成本与边界**：回答层每题最多两次模型调用，与检索层分端点；关键词上限常量在 `EvalService`，写入必须经过 `EvalService` 清洗。
5. **测试**：`AnswerJudgeTests`（关键词与裁判解析）、`EvalServiceKeywordTests`（关键词校验与运行器降级）；调用带 `CancellationToken` 的异步方法要传 `TestContext.Current.CancellationToken`（xUnit1051）。

---

## 5. 修改入口速查

| 需求 | 优先修改 | 不要遗漏 |
|---|---|---|
| 新增/修改 API | `src/SmartKB.Api/Endpoints/<X>Endpoints.cs`，`Program.cs` 的 `Map*Endpoints()` | 鉴权策略、审计过滤器、`ProblemDetails` 错误信封、Application Service 与 Abstractions 接口、测试 |
| 改权限 | `KbAccessGuard.cs`、`Application/Features/Permissions/*`、`Application/Features/KnowledgeBases/*` | `RetrievalStore` / `DocumentStore` / `LedgerStore` 同源过滤；`KbPanel.vue` 授权 UI；建库和创建者 Manage 授权原子提交，文档计数按 `KbId` |
| 改 LLM 配置 | `Application/Features/Settings/*`、`Abstractions/Configuration/LlmSettings.cs`、`AI/ModelConnectionTester.cs` | `SettingValues.cs`、`SettingsService.cs`、`AI/Chat/*`、`AI/Embedding/*`、`SettingsPanel.vue`、`.env.example`、`docker-compose.yaml`；密钥不入库 |
| 改切分/解析 | `AI/Chunking/TextChunker.cs`、`AI/Parsing/*` | `HistoryAndParsingTests.cs`、`TextChunkerTests.cs`、文档状态流转 |
| 改向量/重建 | `EmbeddingRebuildService.cs`、`EmbeddingModelLock.cs`、相关 Store/迁移 | 1024 维约束、引用与授权不变、失败保留旧向量、进程重启恢复 |
| 改 CQRS 注册 | `Api/ApplicationCqrsRegistration.cs` 统一注册 HandlerR 与 FluentValidation，处理器位于 `Application/Features/*` | 工具、文档、知识库、权限、配置和模型管理共用同一管线，测试使用相同的 `AddApplicationCqrs()` |
| 改文档管理 | `Api/Endpoints/DocumentEndpoints.cs`、`Application/Features/Documents/*` | 先校验库权限与文档归属，再处理授权名单；上传和重试先建档或更新状态再入队，删除需持有模型独占锁 |
| 改工具注册/执行 | `AI/Tools/*`、`Application/Features/AgentTools/*`（HandlerR 命令、查询与校验）、`Abstractions/Tools/AgentToolDefinition.cs` | host 白名单、密钥变量名、响应截断、审批日志、`ToolsPanel.vue` |
| 改评测（检索 / 回答层） | `src/SmartKB.AI/Evaluation/*`、`Application/Services/EvalService.cs`、`Api/Endpoints/EvalEndpoints.cs`、`Infrastructure/Persistence/EvalStore.cs` | 端点组与 Service 双重管理员校验、关键词清洗与上限（≤10 个 / 单个 ≤50 字符）、Error fail-closed 与分母口径、单题失败不中断整轮、回答层每题最多两次模型调用、`EvalPanel.vue`、`sys_eval_cases` / `sys_eval_runs` / `sys_eval_answer_runs` 迁移、`AnswerJudgeTests` / `EvalServiceKeywordTests` |
| 改 NuGet 版本 | `Directory.Packages.props` | CPM 下 `csproj` 禁止写 `Version`（NU1008）；测试工程如出现 EF Core 程序集混用，显式引用 EF Core 三件套 |
| 改前端依赖 | `web/package.json` + `web/pnpm-lock.yaml` | 用 pnpm 12.29.0；`pnpm audit`、`pnpm peers check`、`pnpm build` |
| 改架构图 | `docs/design/architecture.html` | 只保留这一份；不要恢复 `architecture-archify.html` 或 YARP 迁移文档 |
| 改 API 文档 | `src/SmartKB.Api/ApiDocs/*`、`appsettings*.json` 的 `ApiDocs` 节、`web/nginx.conf` | 默认关闭；开启必须同时配 `Username`/`Password`（Basic 鉴权，缺一拒绝启动）；`/openapi/`、`/scalar` 前缀需 nginx 反代；改 `nginx.conf` 后重建 web 镜像 |
| 改部署 | `deploy/docker-compose.yaml`、`deploy/.env.example`、`web/nginx.conf`、`hosting/*` | Nginx 反代四类前缀（`/api/` `/hubs/` `/v1/` `/health`）+ 可选 API 文档（`/openapi/` `/scalar`）；改 `nginx.conf` 后必须重建 web 镜像（`restart` 不生效）；密钥映射是否遗漏；`docker compose config --quiet` |

---

## 6. 常用命令

```bash
# 后端
dotnet test SmartKB.slnx
dotnet test SmartKB.slnx --filter 'Category!=Hosting'   # 快速回归，不启动 Docker/前端
dotnet test SmartKB.slnx --collect:"XPlat Code Coverage"

# 前端（所有命令从仓库根目录）
pnpm -C web install --frozen-lockfile
pnpm -C web run dev
pnpm -C web run build
pnpm --registry=https://registry.npmjs.org -C web audit --json
pnpm -C web peers check

# Aspire / Docker
aspire run
aspire publish --output-path artifacts/aspire
docker compose --env-file .env -f deploy/docker-compose.yaml config --quiet
docker compose --env-file .env -f deploy/docker-compose.yaml up -d --build

# Git
git status --short --branch
```

`pnpm audit` 使用默认镜像源时可能报 `ERR_PNPM_AUDIT_ENDPOINT_NOT_EXISTS`，改用 `--registry=https://registry.npmjs.org`。构建时若 DLL 被运行中的进程锁定，不要结束用户进程，可用临时 `BaseOutputPath` 验证。

---

## 7. 配置与密钥约定

- **ApiKey 只走环境变量 / Aspire 参数 / 部署配置**，禁止写入 `appsettings.json`、`sys_settings`、前端、日志或提交信息。
- Compose 环境变量映射见 `deploy/docker-compose.yaml`；新增业务系统密钥时，必须同时在 `.env.example` 和 `api.environment` 添加，否则 `.env` 中的值不会进入容器。
- 本地直连 API 用双下划线配置键：`ConnectionStrings__Default`、`Jwt__SecretKey`、`SmartKB__AdminInitialPassword`、`Llm__Chat__ApiKey`、`Llm__Embedding__ApiKey`。
- 生产 CORS 默认空数组（同源 Nginx 反代）；开发环境白名单在 `appsettings.Development.json`。
- `EmbeddingDims` 固定 1024；`sys_settings` 中 `llm.*` / `rag.*` 只存非密钥参数。
- Aspire 仍一次性读取旧的七个模型参数做迁移，但不再创建这些参数资源；升级时不要先删除旧持久参数。

---

## 8. 验证与验收标准

| 改动范围 | 最低验证 |
|---|---|
| 任一后端改动 | `dotnet test SmartKB.slnx --filter 'Category!=Hosting'`；涉及启动/端点再加全量测试 |
| 任一前端改动 | `pnpm -C web run build`；依赖改动再加 `pnpm audit` + `pnpm peers check` |
| 配置/部署改动 | `docker compose ... config --quiet`；Aspire 改动跑宿主测试 |
| 数据库/迁移改动 | 确认迁移可应用、种子可执行、pgvector 索引与 1024 维列不受破坏 |
| 权限改动 | 覆盖 admin / kb_manager / user、直接授权 ∪ 角色授权、文档白名单、工具范围 |
| 引用/观测改动 | `CitationNumberingTests` + `InvocationTrackerTests`；确认编号连续、重复命中回填、前端序号与 `citations` 顺序一致 |
| 文档改动 | 只改已有文档；不新增平行文档；检查版本号是否与源码一致 |

提交前至少做到：工作区只含预期文件；构建/测试通过；无密钥或密钥值进入 diff；中文提交说明。

---

## 9. 已知陷阱

1. **README 版本号滞后**：见 §1.3。判断当前版本看 `Directory.Packages.props`、`web/package.json`、`pnpm-lock.yaml`。
2. **CPM 约束**：`Directory.Packages.props` 管版本，`csproj` 只写 `PackageReference Include=...`。全局 `CentralPackageTransitivePinningEnabled` 曾因 MAF 11.x / Aspire 依赖线冲突而撤销，不要无评估重开。
3. **EF Core 测试工程**：曾因 10.0.15/10.0.16 混用报 `CS1705` / `FileNotFoundException`，两个测试工程显式引用 EF Core / Abstractions / Relational，勿随意删除。
4. **pnpm 锁文件**：`web/pnpm-lock.yaml` 记录 `packageManagerDependencies.pnpm`。改 `packageManager` 后必须先 `pnpm install --no-frozen-lockfile` 刷新，否则 `--frozen-lockfile` 报 `ERR_PNPM_FROZEN_LOCKFILE_WITH_OUTDATED_LOCKFILE`。
5. **pnpm 预安装校验**：`web/scripts/check-package-manager.mjs` 要求本机 pnpm 版本与 `packageManager` 完全一致。
6. **前端构建警告**：SignalR 的 `/*#__PURE__*/` 注释位置提示、Vite/Rolldown 的 chunk >500 kB 提示都是既有现象，不是回归。
7. **Foundry Local**：CLI 版本线与 SDK release 独立；QNN NPU 变体曾报 `seqlens_k[0] = 63 is out of range`，可用 `qwen2.5-0.5b-instruct-generic-gpu:4` 等 WebGPU 变体验证。SmartKB 只走 OpenAI 兼容 HTTP，不引用 `Microsoft.AI.Foundry.Local`。
8. **向量维度**：不要单独把 `EmbeddingDims` 改成非 1024；数据库列是 `vector(1024)`，必须走重建流程。
9. **admin 短路**：撤销普通角色授权后，admin 仍能访问所有知识库，这是设计行为，不是权限失效。
10. **架构图**：`docs/design` 只保留 `architecture.html`；不要再生成 YARP 迁移方案，项目继续使用 Nginx。
11. **引用编号**：不要绕开 `CitationAccumulator` 自己维护 `List<Citation>` 与序号。`FormatResults` 按 `chunks` 下标取号，编号一旦缺失（重复命中未回填）就会错位，尾部越界抛 `ArgumentOutOfRangeException`；并行工具调用下还必须保持 `_gate` 内成对更新，否则同一片段被编多个号。预检索命中后模型再检索一次即可触发，属于必现路径而非边角场景。
12. **观测列宽**：`ai_invocation_logs` 的 `Question`（200）与 `ErrorMessage`（500）必须走 `InvocationTracker.Truncate`。它按完整码点截断，与 PG `varchar` 的字符口径一致；直接用 `[..200]` 会切坏 emoji 代理对，漏截断则整条观测落库失败并被 `catch` 吞掉——观测恰好在你最需要它的时候消失。
13. **双架构 Node**：本机可能同时存在 x64 与 arm64 的 Node（WorkBuddy 内置 x64、nvm 托管 arm64）。原生依赖（rolldown / esbuild / sharp）按 CPU 架构分包，安装与运行若用了不同架构，会报 `Cannot find native binding` 或 `Cannot find module '@rolldown/binding-*'`，`vite dev` 直接起不来。`web/pnpm-workspace.yaml` 已声明 `supportedArchitectures.cpu = [x64, arm64]`，**不要删除**；新增原生依赖遇到同类报错时，先对比两侧 `node -p process.arch`，而不是改代码。
14. **镜像内 pnpm 版本**：`web/Dockerfile` 的 `ghcr.io/pnpm/pnpm:<version>-alpine` 必须与 `web/package.json` 的 `packageManager` **完全一致**，否则 `preinstall` 的严格相等校验会让容器内 `pnpm install` 直接 `exit 1`，生产镜像构建中断。升级 pnpm 时 Dockerfile 是必改项，改完用 `docker build` 实跑一次验证。

---

## 10. 参考文档

- `README.md` — 业务功能、API 列表、权限模型、数据库表、配置说明（版本号以本文件为准）
- `hosting/README.md` — Aspire 启动、User Secrets、Compose 发布、宿主测试
- `deploy/部署文档.md` / `deploy/重新发布手册.md` — 生产部署与 Windows → Linux 发布
- `docs/design/architecture.html` — 交互式架构图
