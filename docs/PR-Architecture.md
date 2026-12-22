# refactor: 为 29 个管理端点引入 CQRS，整合领域模型并独立执行数据库迁移

## 变更概览

在 [PR #3](https://github.com/q6781087/SmartKB/pull/3) 中整合管理端点重构与数据库部署调整。系统采用 **Clean Architecture + CQRS + 业务 REST API + AI/RAG + Aspire**。读写共用 PostgreSQL 与请求作用域内的数据库上下文，HandlerR 在进程内分发命令和查询。

> [!IMPORTANT]
> **上传接口的元数据字段已更名。** 调用 `POST /api/kbs/{kbId}/documents` 时，文件字段仍为 `file`，可选 JSON 字符串请使用 `metadataJson`。仅传旧字段 `metadata` 时文件仍可上传，但元数据将按缺省值 `{}` 保存。仅上传文件的客户端无需调整。

**部署方需要调整启动顺序。** 使用仓库内的 Aspire 或 Docker Compose 配置时，编排已包含迁移步骤。自行托管 API 的环境需要在每次部署前运行同版本的 `SmartKB.DbMigrator`，确认退出码为 0 后再启动 API。

## 建议审查顺序

1. 对照 [CQRS 用例清单](PR-CQRS.md) 与 [交互式架构图](design/architecture.html)，检查六个模块的 21 个命令和 8 个查询。工具 9 个端点、文档 7 个、知识库 4 个、权限 3 个、配置和模型各 3 个。另有 1 个内部权限查询，由 SignalR 与 OpenAI 兼容网关复用。
2. 检查对象级授权、建库与授权原子提交、配置与重建任务一致性，以及文档保存后入队。认证、用户、角色、会话、审计、AI 用量与检索和回答评测继续使用应用服务。
3. 检查迁移执行器、领域模型归属、依赖方向和 [部署手册](../deploy/部署文档.md)。重点核对旧库升级和迁移失败时的启动顺序。

## 上游同步与审核修复

- 保留上游回答评测、文档生命周期和健康检查变更。文档启停通过 `SetEnabledDocumentCommand` 校验管理权限与库归属。下线保留向量，向量与关键词检索仅召回已入库文档。入库失败会尝试清理残留分块。
- 对应[维护者反馈](https://github.com/q6781087/SmartKB/pull/3#issuecomment-7933168547)，工具使用 Query 鉴权时只向查询串追加凭据。上传表单与 API 统一使用 `metadataJson`，回归覆盖新字段、旧字段和省略字段。
- 针对[启用配额的并发竞态](https://github.com/q6781087/SmartKB/pull/3#issuecomment-7935815008)，创建、编辑及单独启用使用同一把 PostgreSQL 事务级咨询锁。取得锁后再统计启用数量，写入提交成功后才使缓存失效。所有写入实例需使用相同的锁协议。
- 匿名 `/health` 只返回摘要，管理员通过 `/api/health/report` 查看详情。Compose 为 API 增加健康检查和 `kblogs` 日志卷。
- Aspire 升至 17.0.2。Scalar 与 OpenAPI 默认关闭，启用时需要 Basic 鉴权并重建 Nginx 前端镜像。统一对话和嵌入模型的 Local 选项、SmartKB 品牌标识、登录页布局与后台提示样式。

## 主要改动

### 1. 独立执行数据库迁移与初始化

```text
PostgreSQL 就绪 → migrations（SmartKB.DbMigrator）→ 成功退出 → 启动 API
                             └─ 失败 → 停止启动流程，检查迁移日志
```

- `SmartKB.Infrastructure` 保留 `SmartKbDbContext`、实体映射、Store 和 pgvector 配置。API 与迁移程序共用数据库映射，两个入口互不引用。
- `SmartKB.DbMigrator` 管理 EF Core 设计时工厂、历史迁移、模型快照和种子。独立 PostgreSQL 会话锁覆盖迁移、初始化与旧模型配置导入，避免多个迁移进程同时执行。
- API 启动时只读检查配置初始化标记。该标记不能证明数据库已应用最新迁移，版本升级由部署流程保证。
- 同步 Aspire 编排、Dockerfile、Compose 服务依赖、发布脚本与部署手册。保留 `db`、`api`、`web` 三个常驻服务，新增一次性服务 `migrations`。

### 2. 统一领域模型与项目边界

- 将独立的 `SmartKB.Domain` 合并至 `SmartKB.Abstractions/Domain`。抽象层保持零项目引用和零 NuGet 包引用，领域实体与枚举仅依赖基础库和领域类型。
- `Application`、`AI`、`Infrastructure` 通过抽象层契约协作，彼此不直接引用。API 装配业务服务、AI、基础设施和共享宿主配置。
- 统一领域类型、应用层公共类型、LDAP、AppHost 和 ServiceDefaults 的命名空间。加强领域边界测试，确保扫描结果包含代表性实体和枚举，防止命名空间变化导致漏检。
- 在 README 补充项目依赖图和运行部署图，同步交互式架构图。在 AGENTS.md 中列出直接引用白名单及循环依赖检查步骤。

### 3. 精简依赖与整理测试

- 通过中央版本管理将 Infrastructure 的 EF Core 依赖统一至 `10.0.16`。精简重复的项目和 NuGet 引用，保留加密包安全版本固定、测试项目的 EF Core 显式引用以及迁移项目的设计时依赖隔离。
- 将 `SmartKB.Tests` 按功能分目录，文档生命周期与健康摘要回归分别归入 `Documents` 和 `Observability`。测试命名空间与目录一致，公共辅助代码放在 `Support`。

## 兼容性与升级注意事项

| 范围 | 影响及处理方式 |
|---|---|
| 现有数据库 | 本次重构未新增表结构迁移。14 条历史迁移（含 `AddAnswerEval`）及其设计器归入 DbMigrator，迁移 ID 不变。当前快照同步实体完整类型名，无需重建数据库。 |
| 自定义部署 | 先备份数据库，确保迁移程序和 API 连接到同一数据库。即使已由 DBA 执行 SQL，也需要运行迁移程序完成种子和配置初始化。 |
| 配置与密钥 | 初始管理员密码仅注入迁移程序，JWT 和模型密钥仅注入 API。Compose 要求提供 `ADMIN_INITIAL_PASSWORD`，重复运行不会重置已有管理员密码或覆盖已保存的模型配置。 |
| 外部 .NET 调用方 | 原先引用 `SmartKB.Domain.dll` 的项目需改为引用 `SmartKB.Abstractions`，更新为 `SmartKB.Abstractions.Domain.Entities` 和 `SmartKB.Abstractions.Domain.Enums` 后重新编译。 |
| 自动化脚本 | 更新 EF CLI 的目标项目和按完整测试名称筛选的规则。新增迁移继续使用 `SmartKB.Infrastructure.Migrations` 命名空间。 |

若迁移失败，保留数据库卷，检查 `migrations` 日志并修正配置后重试。需要回退时先核对已执行的迁移与数据变更，切换旧版镜像不会自动撤销数据库操作。

## 验证记录

架构合并基线为 `010e88a`，相对上游 `c7df83b` 未新增数据库迁移。配额修复后重新执行全量回归和前端构建，数据库升级、镜像和依赖审计记录来自合并阶段。

| 检查项 | 结果 |
|---|---|
| 全量回归 | 468 项业务测试、114 项接口与宿主测试、2 项前端表单测试，共 584 项通过，0 失败、0 跳过 |
| [工具配额并发测试](../tests/SmartKB.Hosting.Tests/AgentToolQuotaTests.cs) | PostgreSQL 中已有 19 个启用工具。并发发起创建、编辑和两次启用请求，修复前达到 23 个，修复后只有 1 个成功，3 个返回 400，最终为 20 个。已验证重复启用自身和停用后复用名额。 |
| 数据库升级 | 隔离 PostgreSQL 17 + pgvector。空库缺少初始密码时失败，补齐后重试成功，再次运行保留管理员密码。两个迁移进程并发升级 13 条迁移的旧库至第 14 条，保留原文、1024 维向量与已有模型设置，GIN 和 HNSW 索引存在 |
| EF Core | 无待迁移模型差异。生成幂等 SQL，在升级后的库上连续执行两次，迁移记录保持 14 条 |
| 部署 | Compose 配置校验、API 与 DbMigrator 镜像构建通过。验证匿名健康摘要与未登录访问管理员报告返回 401 |
| 项目依赖 | 10 个项目的 17 条直接项目引用符合白名单，静态图构建通过，无循环依赖。针对 [GHSA-r5w3-c3gf-w53h](https://github.com/advisories/GHSA-r5w3-c3gf-w53h) 将宿主依赖链中的 YamlDotNet 固定至 18.1.2，NuGet 直接与传递依赖复审未发现已知漏洞 |
| 前端 | 生产构建通过，pnpm audit 无已知漏洞，peer 检查通过 |

宿主测试使用模拟模型服务，未调用真实厂商账号。数据库升级使用由历史迁移脚本构造的样本库。EF CLI 10.0.13 低于运行时 10.0.16，前端构建有分包体积提示。

两个镜像首次均按仓库 Dockerfile 构建成功。更新宿主依赖后的复验中，微软镜像仓库超时，DbMigrator 复用了首次构建的本地运行层并重新发布应用。迁移与 API 探活再次通过。迁移容器提示缺少 `libgssapi_krb5.so.2`，本次验证使用 PostgreSQL 密码认证，未验证 Kerberos。

### 复验命令

从仓库根目录执行。全量测试需要 Docker、Node.js、项目指定版本的 pnpm 和 Aspire 环境。

```bash
dotnet restore SmartKB.slnx --force -p:NuGetAuditMode=all
dotnet msbuild SmartKB.slnx -graphBuild -target:Build -verbosity:minimal
dotnet test SmartKB.slnx --no-build
dotnet package list --project SmartKB.slnx --vulnerable --include-transitive --no-restore
dotnet ef migrations list --no-connect --no-build --project src/SmartKB.DbMigrator
dotnet ef migrations has-pending-model-changes --no-build --project src/SmartKB.DbMigrator
dotnet ef migrations script --idempotent --no-build --project src/SmartKB.DbMigrator --output src/SmartKB.DbMigrator/obj/review.sql
node --test web/tests/documentUpload.test.js
pnpm -C web run build
pnpm -C web peers check
pnpm --registry=https://registry.npmjs.org -C web audit
docker build -f src/SmartKB.Api/Dockerfile -t smartkb-api:review .
docker compose --env-file deploy/.env.example -f deploy/docker-compose.yaml config --quiet
docker build -f src/SmartKB.DbMigrator/Dockerfile -t smartkb-dbmigrator:review .
```
