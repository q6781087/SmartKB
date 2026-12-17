# refactor: 独立数据库迁移执行器，整合领域模型并规范项目依赖

<!--
提交前检查（仅供维护者使用）
- 等待 https://github.com/q6781087/SmartKB/pull/3 合并，再以 q6781087/SmartKB 的最新 main 为目标。
- 本稿核对范围为 a732d10..9a1e7c4，共 7 个实现与文档提交，不含本说明文件。
- 若上游保留了原提交历史，核对合并基点和三点差异。若采用 squash 或 rebase 导致提交历史分叉，
  以实际补丁为准，必要时只重放本次增量。确认 PR #3 的 CQRS、Aspire 升级和前端改动未重复出现。
- 同步基线后重新验证，按实际结果更新下方验证记录，再提交审核。
-->

## 变更目的

本次重构将数据库升级从 API 启动流程中移出，统一领域模型与共享契约的归属，并明确各项目的依赖方向。变更范围以 [PR #3](https://github.com/q6781087/SmartKB/pull/3) 的代码为起点，保留已有业务接口、授权规则和前端交互。

**部署方需要调整启动顺序。** 使用仓库内的 Aspire 或 Docker Compose 配置时，编排已包含迁移步骤。自行托管 API 的环境需要在每次部署前运行同版本的 `SmartKB.DbMigrator`，确认退出码为 0 后再启动 API。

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
- 将 `SmartKB.Tests` 中的 37 个测试类和 2 个辅助文件按功能分入 10 个目录。测试命名空间与目录一致，公共辅助代码放在 `Support`。

## 兼容性与升级注意事项

| 范围 | 影响及处理方式 |
|---|---|
| 现有数据库 | 本次重构未新增表结构迁移。13 条历史迁移及其设计器只移动路径，迁移 ID 不变。当前快照同步实体完整类型名，无需重建数据库。 |
| 自定义部署 | 先备份数据库，确保迁移程序和 API 连接到同一数据库。即使已由 DBA 执行 SQL，也需要运行迁移程序完成种子和配置初始化。 |
| 配置与密钥 | 初始管理员密码仅注入迁移程序，JWT 和模型密钥仅注入 API。Compose 要求提供 `ADMIN_INITIAL_PASSWORD`，重复运行不会重置已有管理员密码或覆盖已保存的模型配置。 |
| 外部 .NET 调用方 | 原先引用 `SmartKB.Domain.dll` 的项目需改为引用 `SmartKB.Abstractions`，更新为 `SmartKB.Abstractions.Domain.Entities` 和 `SmartKB.Abstractions.Domain.Enums` 后重新编译。 |
| 自动化脚本 | 更新 EF CLI 的目标项目和按完整测试名称筛选的规则。新增迁移继续使用 `SmartKB.Infrastructure.Migrations` 命名空间。 |

若迁移失败，保留数据库卷，检查 `migrations` 日志并修正配置后重试。需要回退时先核对已执行的迁移与数据变更，切换旧版镜像不会自动撤销数据库操作。

## 验证记录

以下为分支开发阶段的验证结果。同步上游基线后需重新确认。

| 检查项 | 已验证结果 |
|---|---|
| 全量回归 | 常规测试 422 项、宿主项目测试 104 项，共 526 项通过，0 失败、0 跳过 |
| 用例完整性 | 排除测试命名空间前缀差异后，422 项用例名称与参数逐项一致 |
| 数据库升级 | 覆盖旧库升级、缺少初始密码后重试、并发执行、已有密码和模型配置保留、原文与 1024 维向量保留 |
| EF Core | 识别全部 13 条历史迁移，模型无待迁移差异，幂等 SQL 生成成功 |
| 部署 | Compose 配置校验与 DbMigrator 镜像构建通过 |
| 项目依赖 | 10 个项目、17 条直接引用与白名单一致，静态图构建通过，未发现循环依赖 |
| NuGet | 依赖治理阶段审计了直接与传递依赖，未发现已知漏洞 |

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
docker compose --env-file deploy/.env.example -f deploy/docker-compose.yaml config --quiet
docker build -f src/SmartKB.DbMigrator/Dockerfile -t smartkb-dbmigrator:review .
```
