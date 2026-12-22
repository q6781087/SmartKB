# CQRS 设计与审查指南

[架构重构 PR 说明及合并验证](PR-Architecture.md) 汇总部署变化、兼容性和全量测试结果。

## 变更目的

CQRS 改造基于上游 `main` 合并 [Clean Architecture 重构 #2](https://github.com/q6781087/SmartKB/pull/2) 后的[提交 `a366463`](https://github.com/q6781087/SmartKB/commit/a366463d74b49f6db9d6e9f1c6f12a93f19b00c4)，将工具、文档、知识库、权限、配置与模型管理拆成按用例组织的命令和查询。各用例集中处理输入校验和对象级授权，明确数据库提交、缓存失效和后台入队的先后顺序。

HTTP 层保留 Minimal API、现有路由、请求与响应 DTO、角色策略和写操作审计。应用层按用例决定授权和事务边界，读写继续共享 PostgreSQL 和请求作用域内的 `SmartKbDbContext`。CQRS 处理器无需单独部署。数据库迁移及种子初始化由独立的 `SmartKB.DbMigrator` 执行。

## 迁移范围

| 阶段 | 模块及路由 | 命令 | 查询 | 接口 |
| --- | --- | --- | --- | ---: |
| 1 · `c8b9556` | 工具管理 `/api/agent-tools` | 创建、更新、删除、启停、试运行、覆盖授权 | 列表、详情、授权 | 9 |
| 2 · `3158fac`、`0f2773e` | 文档管理 `/api/kbs/{kbId}/documents` | 上传、重试、启停、删除、覆盖授权 | 列表、授权 | 7 |
| 3 · `a80b963` | 知识库管理 `/api/kbs` | 创建、修改、删除 | 列表 | 4 |
| 3 · `a80b963` | 权限管理 `/api/kbs/{kbId}/permissions`、`/api/kbs/permissions` | 授予、回收 | 库授权列表 | 3 |
| 4 · `aec2aa7` | 配置管理 `/api/settings` | 保存、恢复默认 | 配置、来源与重建任务快照 | 3 |
| 4 · `aec2aa7` | 模型管理 `/api/settings/models` | 测试连接、排队重建、放弃待应用配置 | — | 3 |
| **合计** | | **21** | **8** | **29** |

另有 1 个内部查询 `GetAccessibleKbIdsQuery`，由 `ChatHub` 和兼容网关的 `/v1/models`、`/v1/chat/completions` 复用，不增加 HTTP 接口。

共 57 个业务端点。55 个 `/api` 业务端点中，29 个通过 HandlerR 分发，26 个直接调用应用服务，涵盖认证、用户、角色、会话、审计、AI 用量和检索/回答层评测。两个 `/v1` 端点保留协议适配职责。健康检查与 SignalR 不计入端点总数。

上游的 [7 个检索评测接口](../src/SmartKB.Api/Endpoints/EvalEndpoints.cs) 继续通过 `IEvalService` 管理用例、发起检索层/回答层评测和读取历史。重放第二阶段时，在 [Minimal API 测试宿主](../tests/SmartKB.Hosting.Tests/MinimalApiEndpointTests.cs) 中保留评测服务注册和管理员权限用例，文档管理改用实际的 HandlerR 管线。SignalR 流式事件、AI 编排、文档后台处理和向量重建继续使用原有执行方式。

## 设计与审查重点

### 请求分发和输入校验

- [统一注册入口](../src/SmartKB.Api/ApplicationCqrsRegistration.cs) 由 `Program.cs` 调用，一次扫描 Application 程序集。Application 直接引用 HandlerR.FluentValidation `1.0.1`，由它传递引入 HandlerR 和 FluentValidation。适配器允许 HandlerR 从 `1.0.0` 起解析，因此在 Application、Api、DbMigrator 和两个测试项目启用中央传递版本固定，保持 HandlerR `1.0.1`。FluentValidation 当前解析为 `12.2.0`。
- 端点通过 `ISender.SendAsync` 传递命令或查询及取消令牌。工具创建、修改、试运行和配置保存注册了请求校验器。依赖数据库状态的校验留在处理器内。
- [异常中间件](../src/SmartKB.Api/Problems/ExceptionProblemMiddleware.cs) 将请求校验异常映射为 HTTP 400 ProblemDetails，保留 `message`，并在 `errors` 中按字段返回详细信息。

### 对象级授权和事务

- **工具启用配额**　创建、编辑或单独启用工具时，若目标状态为启用，[工具命令](../src/SmartKB.Application/Features/AgentTools/AgentToolCommands.cs) 先通过 [AgentToolStore](../src/SmartKB.Infrastructure/Persistence/ChatStore.cs) 获取全局配额的 PostgreSQL 事务级咨询锁。在锁内重新计数（排除当前工具）并保存，提交后才使缓存失效。超限仍返回 HTTP 400。停用和删除不占用启用配额锁。
- **建库与授权**　[创建知识库](../src/SmartKB.Application/Features/KnowledgeBases/KnowledgeBaseCommands.cs) 与创建者的 Manage 授权一次保存。[授予权限](../src/SmartKB.Application/Features/Permissions/PermissionCommands.cs) 时先锁定目标库并验证 Manage，再查询授权主体和检查重复记录。撤权按授权记录的实际归属加锁，锁内再次核对归属。
- **可见范围**　[权限查询](../src/SmartKB.Application/Features/Permissions/PermissionQueries.cs) 使用已认证身份，合并用户直接授权和角色授权。管理员返回 `null`，无授权用户返回空列表。文档列表继续按文档级白名单过滤。
- **上传与删除**　[上传处理器](../src/SmartKB.Application/Features/Documents/UploadDocumentCommand.cs) 在复制文件之前和建档事务中分别验证管理权与库状态，失败时尝试清理文件。上传和重试在保存后入队。[删除处理器](../src/SmartKB.Application/Features/Documents/DocumentCommands.cs) 将分块、台账行、授权及文档记录放在同一事务内删除，提交后清理文件。文件系统和队列不参与数据库事务。
- **文档启停**　`SetEnabledDocumentCommand` 校验管理权和文档归属，仅允许 `Indexed` 与 `Disabled` 互转，保留已有向量。向量与关键词检索均排除未入库或已下线的文档。
- **配置与缓存**　[保存与恢复默认](../src/SmartKB.Application/Features/Settings/SettingsCommands.cs) 共用独占模型锁和嵌入配置暂存规则。配置和重建任务一次提交，成功后才使缓存失效，缓存版本防止旧读回填。运行时仍由 `SettingsService` 提供生效配置。

### 兼容性与有意收紧的输入边界

- 上传表单仅接受 `metadataJson` 作为元数据字段。仅传旧字段 `metadata` 时，文件仍可上传，元数据为 `{}`。
- 工具凭据通过请求头或 Query 参数发送。使用 Query 鉴权时不再尝试向空名称的请求头写入密钥。
- 工具参数 JSON 数组含非对象元素时，返回带位置的 400 错误。工具注册表跳过异常配置，其他工具仍可加载。拒绝非正数知识库 ID、去除首尾空格后与内置工具重名的名称。
- 配置更新拒绝大小写不同的重复键，空对象保留原有 400 提示。知识库名称按 PostgreSQL 的字符计数规则限制为 128 个字符。
- [模型探测](../src/SmartKB.AI/ModelConnectionTester.cs) 通过 `IModelConnectionTester` 执行，保持 20 秒超时与 1024 维校验，不保存测试配置。表单错误返回 400，远程模型调用失败仍以 200 返回测试结果。
- [重建命令](../src/SmartKB.Application/Features/Settings/EmbeddingRebuildCommands.cs) 仅接受 `pending` 或 `failed` 任务。成功排队返回 202，放弃待应用配置不会中断运行中的任务。重建成功前继续使用旧模型和向量。

## 最初四阶段验证记录（历史基线）

2026 年 12 月 16 日在 `codex/cqrs-management` 的业务代码提交 `aec2aa7` 上执行。已逐项比对上游 `a366463` 的路由声明，54 个业务端点的 HTTP 方法与路径均一致。全量测试已包含非宿主测试。

| 验证 | 结果 |
| --- | --- |
| `dotnet restore SmartKB.slnx` 及 `dotnet build SmartKB.slnx --no-restore` | 构建成功，0 警告，0 错误 |
| `dotnet test SmartKB.slnx --no-build --no-restore --filter "Category!=Hosting"` | 505 项通过 |
| `dotnet test SmartKB.slnx --no-build --no-restore` | 515 项通过，0 失败，0 跳过。业务测试 420 项，接口及宿主测试 95 项 |
| `dotnet ef migrations has-pending-model-changes --project src/SmartKB.Infrastructure --no-build` | 未发现模型差异。EF CLI 10.0.13 提示低于运行时 10.0.16 |
| `dotnet list SmartKB.slnx package --vulnerable --include-transitive --no-restore` | 10 个项目的直接及传递依赖均未发现已知漏洞 |
| `pnpm --registry=https://registry.npmjs.org -C web audit` 和 `pnpm -C web peers check` | 未发现已知漏洞或 peer 依赖问题 |
| `pnpm -C web run build` | 构建成功，保留既有的 JS 分包大小提示 |

回归覆盖 HandlerR 实际分发、无效输入不写库、跨库越权、并发重复授权、真实 PostgreSQL 事务回滚、文档清理、缓存竞争、审计和 HTTP 响应格式。Aspire 宿主测试还验证了向量重建失败与重试、模型切换后的评测用例维护、命中指标和历史回读。模型连接与向量服务使用模拟上游，未覆盖各厂商真实账号与网络环境。

## 审查入口

在本地打开[交互式架构图](design/architecture.html)，从「架构总览」对照「修改知识库」和「检索评测」两种调用路径。从「CQRS 业务接口」查看校验与提交边界，从「问答链路」和「文档入库」核对权限传播及入队顺序。
