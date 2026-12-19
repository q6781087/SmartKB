# SmartKB 项目协作指南

SmartKB 是可私有化部署的企业知识库问答系统。后端采用 Clean Architecture，管理用例按需使用 CQRS，业务 REST API、SignalR 和 OpenAI 兼容网关共用应用服务与授权规则。

## 1. 开工与交付

1. **先确认工作区。** 在仓库根目录执行 `git status --short --branch`，核对实际分支、跟踪关系、已暂存和未提交的改动。需要核对目标仓库时执行 `git remote -v`。不预设分支名或远程地址。
2. **保护已有改动。** 先看相关文件的 `git diff` 和 `git diff --cached`，区分用户修改与本次任务。未经明确授权，不切换分支、重置、丢弃改动或强制推送。
3. **先定位再修改。** 核对入口、调用方、契约、实现及相关测试。根目录存在 `.codegraph/` 时优先用 CodeGraph 定位，否则直接搜索源码。按用户要求区分评估与实施，避免顺带重构或升级。
4. **同步维护。** 变更公共接口、配置、部署、项目结构或命名空间时，同步检查调用方、测试及已有文档。只在用户要求时新建文档。
5. **按范围验证。** 参照第 6 节，说明实际执行的检查、结果、未验证项及原因。遇到失败先定位原因，禁止删除断言、跳过失败用例或隐瞒错误来获得通过结果。
6. **提交与推送分别以用户授权为准。** 提交前复核分支和暂存差异，只包含此次授权的文件，不提交密钥或构建产物。提交说明使用中文，沿用 `feat:`、`fix:`、`refactor:`、`chore(deps):`、`docs:` 等前缀。推送后核对远端目标分支与本地提交。

## 2. 项目依赖铁律

**所有项目引用必须构成有向无环图（DAG）。禁止自引用、双向引用和经过任意多个项目形成的间接循环。无环只是必要条件，依赖方向也必须符合下表。**

### 直接项目引用白名单

每行左侧项目只允许直接引用右侧项目。省略统一前缀 `SmartKB.`，表中列出可选上限，无需补齐每条引用。范围包括 `.csproj` 和导入的 `.props`、`.targets` 中声明的 `ProjectReference`。

| 引用方 | 允许直接引用 | 职责 |
|---|---|---|
| `Abstractions` | 无 | 领域实体与枚举、端口接口、配置契约 |
| `Application` | `Abstractions` | 应用服务、命令与查询、业务规则、对象级授权 |
| `AI` | `Abstractions` | 解析、切分、向量化、检索、评测、Agent 与工具执行 |
| `Infrastructure` | `Abstractions` | EF Core 映射、PostgreSQL、pgvector、Store 实现 |
| `ServiceDefaults` | 无 | 可观测性、服务发现与基础健康检查 |
| `Api` | `Application`、`AI`、`Infrastructure`、`ServiceDefaults` | API 宿主、依赖装配、认证、审计、网关与 SignalR |
| `DbMigrator` | `Application`、`Infrastructure` | 独立执行迁移、种子初始化与旧配置导入 |
| `AppHost` | 无 | Aspire 按项目路径编排服务与发布 |
| `Tests` | `Api`、`Abstractions`、`Application`、`Infrastructure`、`AI` | 单元与回归测试 |
| `Hosting.Tests` | `AppHost`、`Api`、`DbMigrator` | 宿主、迁移与集成测试 |

### 变更引用前后的检查

1. 增加 `A → B` 前，先查白名单，再从 B 沿引用方向追踪。若 B 已能到达 A，禁止添加该边。检查所有相关目标框架、构建配置和条件引用。
2. `Application`、`AI`、`Infrastructure` 彼此隔离。跨层协作时，先复用或在 `Abstractions` 定义最小契约，由相应项目实现，在宿主装配。例如 AI 通过 `ILlmSettingsProvider` 读取配置，具体实现是 Application 的 `SettingsService`。
3. `Api` 与 `DbMigrator` 两个入口互不引用。Aspire 的启动顺序通过资源编排表达。生产代码不得依赖测试项目。禁止借助传递依赖、手工引用 DLL、链接其他项目源码或反射加载实现绕过边界。
4. `Abstractions` 保持零项目引用、零 NuGet 包引用。`Domain/` 中的实体和枚举仅依赖 .NET 基础库与领域类型，不依赖同程序集的端口和配置契约，也不引入 ORM 或宿主类型。
5. 项目增删、更名或调整分层时，先明确职责与依赖方向，同步修改解决方案、本表、README 依赖图和相关架构说明。不要为解决编译错误随意放宽白名单。
6. 修改引用后，逐项比对白名单并执行下列命令。静态图构建可以发现项目引用环，但不会替你检查分层规则。发现环时列出完整路径，调整依赖后重新验证。

```bash
dotnet restore SmartKB.slnx
dotnet msbuild SmartKB.slnx -graphBuild -target:Build -verbosity:minimal
dotnet test tests/SmartKB.Tests --filter 'FullyQualifiedName~DomainBoundaryTests'
```

### 运行时依赖与生命周期

- 构造函数依赖也要无环。出现服务互相注入时，拆分职责或提取上层编排，避免用延迟解析掩盖循环。
- Store 与 `SmartKbDbContext` 使用同一 Scoped 工作单元。Singleton 和后台任务不得持有 Scoped 服务，需要时通过 `IServiceScopeFactory` 创建并释放作用域。
- 在 `Api/Program.cs` 中先注册 Application 的配置提供者，再注册 AI 的 `TryAddSingleton` 静态回退。保留 `IRagSettingsProvider`、`ILlmSettingsProvider` 的运行时配置行为。

## 3. 任务入口与用例选择

后端路径以 `src/SmartKB.<项目名>/` 为基准，编排与共享宿主配置在 `hosting/`。命名空间与项目、目录一致，历史迁移保留原有命名空间。

| 任务 | 优先检查 | 需要联动的部分 |
|---|---|---|
| HTTP 接口 | `Api/Endpoints/`、`Api/Program.cs` | Minimal API 路由、认证与角色、审计过滤器、`ProblemDetails`、前端调用 |
| CQRS | `Api/ApplicationCqrsRegistration.cs`、`Application/Features/` | 统一使用 `AddApplicationCqrs()` 注册 HandlerR 与 FluentValidation，测试复用相同入口 |
| 认证与授权 | `Application/Services/KbAccessGuard.cs`、`Application/Features/Permissions/`、`Application/Features/KnowledgeBases/` | 用户、角色、文档授权、网关、`KbPanel.vue` 与存储层过滤 |
| 问答与网关 | `Api/Hubs/ChatHub.cs`、`Api/Endpoints/GatewayEndpoints.cs`、`AI/Agent/ChatOrchestrator.cs` | 会话归属、追问改写、引用顺序、流式协议、观测与持久化 |
| 文档与向量 | `Application/Features/Documents/`、`AI/Ingestion/`、`AI/Parsing/`、`AI/Chunking/` | 文件归属、队列、重试、模型独占锁、分块与 Excel 台账 |
| 模型与配置 | `Application/Features/Settings/`、`Application/Services/`、`AI/Chat/`、`AI/Embedding/` | `LlmSettings`、`ModelConnectionTester`、重建任务、`SettingsPanel.vue` |
| 工具与审批 | `Application/Features/AgentTools/`、`AI/Tools/` | 工具契约、校验、调用范围、密钥、SignalR 审批与审计 |
| 检索与评测 | `AI/Retrieval/`、`AI/Evaluation/`、`Api/Endpoints/EvalEndpoints.cs` | 检索过滤、重排降级、HitRate@K、MRR、回答层判分（KeywordJudge / LlmAnswerJudge）、`EvalPanel.vue` |
| 数据库 | `Infrastructure/SmartKbDbContext.cs`、`Infrastructure/Persistence/`、`DbMigrator/` | 映射、事务、迁移、模型快照、种子与并发升级 |
| 前端 | `web/src/views/`、`web/src/components/`、`web/src/api/` | 路由、状态、权限、错误和空状态、接口兼容 |
| 编排与部署 | `hosting/SmartKB.AppHost/AppHost.cs`、`deploy/docker-compose.yaml`、`deploy/publish.cs` | Dockerfile、环境变量、启动顺序、`web/nginx.conf` |

工具、文档、知识库、权限以及配置和模型管理沿用现有 CQRS 用例。认证、用户、角色、会话和评测等接口可直接调用应用服务。新增功能先看同模块的实现，不为统一形式强制迁移。端点负责协议转换和接入校验，业务规则留在应用层。

## 4. 业务与安全约束

### 权限与数据一致性

- 接入层做角色检查。需要知识库管理权限的写操作在应用层调用 `IKbAccessGuard.AssertManageAsync`，先校验库权限和文档归属，再修改文档或授权。创建知识库与授予创建者 Manage 权限必须在同一事务完成。
- 用户直接授权与角色授权取并集，Manage 包含 Read。管理员身份以 `admin` 角色为准，`IsAdmin` 是派生列。聊天与网关共用 `GetAccessibleKbIdsQuery`，管理员返回 `null` 表示不过滤，无授权用户返回空集合。不得混用两者。变更角色时考虑已签发 JWT 的有效期。
- 文档没有白名单时继承库权限。有白名单时，仅允许名单内的用户、角色及库管理员访问。向量、关键词、台账、文档列表都在存储层执行相同的授权过滤。
- 上传和重试先持久化状态再入队，多实例使用 `Database` 队列。文档删除遵守模型锁约束。嵌入列固定为 `vector(1024)`，已有向量时更换模型或端点须走重建流程。成功后原子切换，失败保留旧向量，验证重启恢复。

### 问答、工具与观测

- 检索前检查会话归属和可访问库。工具注入模型前取可访问库、工具知识库范围与调用白名单的交集。需要人工确认的调用仅在明确批准后执行，拒绝、超时和断线都要阻止执行并记录结果。
- HTTP 工具固定目标主机，禁止模型参数改写主机、自动跟随重定向或无限读取响应。密钥仅保存环境变量名 `AuthEnvVar`，请求头和查询参数二选一。拒绝 URL 模板中的明文凭据，错误信息不得回显密钥。
- 引用统一由 `CitationAccumulator` 编号。重复片段复用编号，返回序号与输入逐项等长。并行调用在同一锁内分配编号并更新映射，读取返回快照。推送、落库、前端渲染保持同一顺序，模型未标注序号时仍显示引用。
- `InvocationTracker.Truncate` 按 Unicode 码点截断观测字段，`Question` 最多 200，`ErrorMessage` 最多 500。保留含 emoji 的边界测试。审计只记录必要元数据。

### 评测（检索与回答层）

- 评测端点和 `IEvalService` 双重校验管理员。关键词入库前清洗（Trim、去空串、去重，最多 10 个、单个 50 字符），上限常量在 `EvalService`。
- 回答层固定检索证据生成答案（温度 0、超时 60s、最多 1024 tokens），先做 `KeywordJudge` 确定性判定（大小写不敏感，空关键词视为通过），再由 `LlmAnswerJudge` 裁判（温度 0、超时 15s、最多 200 tokens，仅接受 `{"verdict":"pass|fail"}`）。
- 判分 fail-closed：检索失败、答案生成失败、裁判调用失败或输出不可解析（含 verdict 不在白名单）统一记 `AnswerVerdict.Error`，不得当通过；单题失败不中断整轮。
- `AnswerPassRate` 分母只算有效判定（`CaseCount - JudgeErrorCount`），`KeywordPassRate` 分母为 `CaseCount`，空评测集指标为 0。回答层每题最多两次模型调用，与检索层分端点。
- 评测证据拼装复用 `EvidenceFormatter`，不走追问改写、多轮历史和工具，`caller=null`（管理员视角，不套用户文档白名单）。

### 配置、迁移与部署

- 密钥仅通过环境变量、User Secrets、Aspire 参数或部署配置注入。禁止写入源码、`appsettings*.json`、`sys_settings`、前端、日志、文档示例或提交信息。环境变量模板仅放占位符。
- `Llm:Chat` 与 `Llm:Embedding` 独立配置。Local 使用 OpenAI 兼容接口，Online 需要 API Key。新增配置时同步检查配置绑定、`deploy/.env.example`、Compose 服务映射及 Aspire 注入。仅向需要的进程提供密钥。
- Compose 中 `db`、`api`、`web` 常驻。数据库健康后由 `migrations` 一次性运行 `SmartKB.DbMigrator`，成功退出后再启动 API。两个进程连接同一数据库。初始管理员密码只传给迁移程序，JWT 与模型密钥只传给 API。旧模型配置完成首次导入前保留原持久参数。
- EF 设计时工厂、迁移和快照归 `DbMigrator`，映射归 `Infrastructure`。保留已发布迁移的 ID、历史命名空间 `SmartKB.Infrastructure.Migrations` 和 PostgreSQL 锁键 `SmartKB.Migrations`，避免新旧进程并发升级。新增迁移检查生成的 SQL，勿将数据库升级放回 API 启动流程。
- Nginx 保留 `/api/` 反代、`/hubs/` 的 WebSocket 升级、`/v1/` 的 SSE 无缓冲与精确路径 `/health`。生产默认同源。API 文档默认关闭，启用时 `/openapi/` 和 `/scalar` 须保护在 Basic 鉴权下。修改 Nginx 配置后重建 web 镜像。
- OpenAI 网关、LDAP、OCR、外部重排按配置启用。网关密钥绑定最小权限的服务账号，禁止绑定管理员。

## 5. 依赖与版本管理

版本从项目配置和实际还原结果读取，避免在此维护易过期的版本清单。

- **.NET** 目标框架与公共编译属性看 `Directory.Build.props`，解决方案看 `SmartKB.slnx`。NuGet 源由 `NuGet.Config` 管理，版本统一放在 `Directory.Packages.props`，项目的 `PackageReference` 不写版本号。
- **传递依赖** 调整前后对比各项目 `obj/project.assets.json` 中实际解析的包与版本，检查编译和发布结果。保留必要的安全版本固定、EF Core 版本对齐和设计时包的 `PrivateAssets`。不要为减少声明把包上移到抽象层或全局打开传递版本固定。
- **前端** 以 `web/package.json`、`web/pnpm-lock.yaml` 为准。pnpm 版本须与 `packageManager`、`engines.pnpm`、预安装检查及 `web/Dockerfile` 一致。升级时用目标版本刷新锁文件，再验证冻结安装和镜像构建。保留 `web/pnpm-workspace.yaml` 的构建白名单及 x64、arm64 支持。原生模块加载失败先核对安装和运行时的 Node 架构。

## 6. 验证与交付检查

从仓库根目录运行，按改动范围组合检查。纯文档改动核对相关源码、路径、命令及图表。提交前运行 `git diff --check`，已暂存内容另跑 `git diff --cached --check`。

| 改动范围 | 验证要求 |
|---|---|
| 后端逻辑 | 运行快速回归，补充受影响的正常、失败和边界用例 |
| 项目引用、分层或 DI | 执行第 2 节的白名单、静态图和领域边界检查，再跑全量回归 |
| 宿主、端点、授权或跨层流程 | 全量回归，覆盖受影响的角色、对象归属、异常与事务回滚 |
| 数据库或迁移 | 检查模型差异和幂等 SQL，在隔离数据库验证空库、旧库升级、种子重试、并发锁、索引及向量保留 |
| NuGet 依赖 | 强制还原、核对版本、审计直接与传递依赖，执行相关构建和测试 |
| 前端 | 构建并检查受影响页面及交互。依赖变更增加冻结安装、审计和 peer 检查 |
| 部署或编排 | 校验 Compose，构建受影响镜像，核对启动顺序、健康检查、反向代理与变量映射。Aspire 变更跑宿主测试 |

### 后端与数据库

按需选择命令。依赖变更先还原再测试，生成 SQL 前确认输出目录存在且不会覆盖需要保留的脚本。

```bash
dotnet test SmartKB.slnx --filter 'Category!=Hosting'
dotnet test SmartKB.slnx
dotnet restore SmartKB.slnx --force -p:NuGetAuditMode=all
dotnet package list --project SmartKB.slnx --vulnerable --include-transitive
dotnet ef migrations list --no-connect --project src/SmartKB.DbMigrator
dotnet ef migrations has-pending-model-changes --project src/SmartKB.DbMigrator
dotnet ef migrations script --idempotent --project src/SmartKB.DbMigrator --output artifacts/migration.sql
```

`tests/SmartKB.Tests` 按功能分目录，命名空间与目录对应，共用辅助代码放在 `Support/`。修改引用溯源、观测和评测时分别关注 `Retrieval/CitationNumberingTests.cs`、`Observability/InvocationTrackerTests.cs`、`Evaluation/AnswerJudgeTests.cs` 与 `Evaluation/EvalServiceKeywordTests.cs`。全量测试包含 `tests/SmartKB.Hosting.Tests`，需准备 Docker、Node.js、pnpm 和 Aspire。遇到 DLL 占用时可指定临时输出路径，不擅自结束用户进程。

### 前端与部署

```bash
pnpm -C web install --frozen-lockfile
pnpm -C web run build
pnpm --registry=https://registry.npmjs.org -C web audit --json
pnpm -C web peers check
docker compose --env-file deploy/.env.example -f deploy/docker-compose.yaml config --quiet
```

模板校验只覆盖 Compose 配置结构。验证实际部署时使用目标环境配置，不输出机密值。开发运行用 `aspire run`，生成 Compose 发布配置用 `aspire publish --output-path artifacts/aspire`。

## 7. 维护入口

- [README](README.md) 汇总功能、启动方式、项目依赖图、运行拓扑及 API。
- [交互式架构图](docs/design/architecture.html) 维护总览、问答、入库与部署视图，避免新建平行版本。
- [Aspire 指南](hosting/README.md) 说明本地编排、参数与宿主测试。
- [部署文档](deploy/部署文档.md) 与 [重新发布手册](deploy/重新发布手册.md) 说明环境配置、备份和升级流程。
