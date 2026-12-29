using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;
using SmartKB.Abstractions.Domain.Entities;

namespace SmartKB.Infrastructure;

/// <summary>EF Core 数据上下文（PostgreSQL + pgvector）</summary>
public class SmartKbDbContext(DbContextOptions<SmartKbDbContext> options) : DbContext(options)
{
    /// <summary>
    /// 实体层用 float[] 表达向量，列上是 pgvector 的 vector 类型。
    /// 转换放在数据层，领域模型因此不依赖 pgvector 包；空向量按 null 列存。
    /// </summary>
    private static readonly ValueConverter<float[]?, Vector?> VectorConverter = new(
        v => v == null ? null : new Vector(v),
        v => v == null ? null : v.ToArray());

    public DbSet<User> Users => Set<User>();
    public DbSet<Role> Roles => Set<Role>();
    public DbSet<KnowledgeBase> KnowledgeBases => Set<KnowledgeBase>();
    public DbSet<KbDocument> Documents => Set<KbDocument>();
    public DbSet<KbChunk> Chunks => Set<KbChunk>();
    public DbSet<KbLedgerRow> LedgerRows => Set<KbLedgerRow>();
    public DbSet<KbPermission> Permissions => Set<KbPermission>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<SysSetting> Settings => Set<SysSetting>();
    public DbSet<AiInvocationLog> AiInvocationLogs => Set<AiInvocationLog>();
    public DbSet<AiCostEntry> AiCostEntries => Set<AiCostEntry>();

    public DbSet<AgentTool> AgentTools => Set<AgentTool>();
    public DbSet<AgentToolGrant> AgentToolGrants => Set<AgentToolGrant>();
    public DbSet<KbDocumentGrant> DocumentGrants => Set<KbDocumentGrant>();
    public DbSet<SysAuditLog> AuditLogs => Set<SysAuditLog>();
    public DbSet<ToolApprovalLog> ApprovalLogs => Set<ToolApprovalLog>();
    public DbSet<EmbeddingRebuildJob> EmbeddingRebuildJobs => Set<EmbeddingRebuildJob>();
    public DbSet<EmbeddingRebuildVector> EmbeddingRebuildVectors => Set<EmbeddingRebuildVector>();
    public DbSet<EvalCase> EvalCases => Set<EvalCase>();
    public DbSet<EvalRun> EvalRuns => Set<EvalRun>();
    public DbSet<EvalAnswerRun> EvalAnswerRuns => Set<EvalAnswerRun>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EmbeddingRebuildJob>(e =>
        {
            e.ToTable("sys_embedding_rebuild_jobs");
            e.Property(x => x.Status).HasMaxLength(24);
            e.Property(x => x.Error).HasMaxLength(500);
            e.HasIndex(x => x.CreatedAt);
        });
        modelBuilder.Entity<EmbeddingRebuildVector>(e =>
        {
            e.ToTable("sys_embedding_rebuild_vectors");
            e.HasKey(x => new { x.JobId, x.ChunkId });
            e.Property(x => x.ContentHash).HasMaxLength(64);
            e.HasOne<EmbeddingRebuildJob>().WithMany().HasForeignKey(x => x.JobId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<KbChunk>().WithMany().HasForeignKey(x => x.ChunkId).OnDelete(DeleteBehavior.Cascade);
            if (Database.IsRelational())
                e.Property(x => x.Embedding).HasColumnType("vector(1024)").HasConversion(VectorConverter);
            else e.Ignore(x => x.Embedding);
        });
        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("sys_users");
            e.HasIndex(x => x.Username).IsUnique();
            e.Property(x => x.Username).HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Department).HasMaxLength(128);
        });

        modelBuilder.Entity<Role>(e =>
        {
            e.ToTable("sys_roles");
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
        });

        // 用户-角色 多对多
        modelBuilder.Entity<User>()
            .HasMany(u => u.Roles)
            .WithMany(r => r.Users)
            .UsingEntity("sys_user_roles",
                l => l.HasOne(typeof(Role)).WithMany().HasForeignKey("RoleId").HasPrincipalKey(nameof(Role.Id)),
                r => r.HasOne(typeof(User)).WithMany().HasForeignKey("UserId").HasPrincipalKey(nameof(User.Id)));

        modelBuilder.Entity<KnowledgeBase>(e =>
        {
            e.ToTable("kb_knowledge_bases");
            e.HasIndex(x => x.Name).IsUnique();
            e.Property(x => x.Name).HasMaxLength(128).IsRequired();
        });

        modelBuilder.Entity<KbDocument>(e =>
        {
            e.ToTable("kb_documents");
            e.HasIndex(x => new { x.KbId, x.Status });
            e.Property(x => x.FileName).HasMaxLength(256).IsRequired();
            e.Property(x => x.FilePath).HasMaxLength(512).IsRequired();
        });

        modelBuilder.Entity<KbChunk>(e =>
        {
            e.ToTable("kb_chunks");
            e.HasIndex(x => new { x.KbId, x.DocumentId });

            // pgvector 列只有关系型 provider（生产 Npgsql）能映射；
            // 非关系型 provider（如单测用的 InMemory）忽略该列，业务表查询不受影响。
            if (Database.IsRelational())
            {
                e.Property(x => x.Embedding).HasColumnType("vector(1024)").HasConversion(VectorConverter);
                // HNSW 余弦相似度索引（RAG 检索主索引）
                e.HasIndex(x => x.Embedding)
                    .HasMethod("hnsw")
                    .HasOperators("vector_cosine_ops");
            }
            else
            {
                e.Ignore(x => x.Embedding);
            }
        });

        modelBuilder.Entity<KbLedgerRow>(e =>
        {
            e.ToTable("kb_ledger_rows");
            e.HasIndex(x => new { x.KbId, x.SourceDocumentId });
        });

        modelBuilder.Entity<KbPermission>(e =>
        {
            e.ToTable("kb_permissions");
            e.HasIndex(x => new { x.KbId, x.UserId, x.RoleId }).IsUnique();

            // 显式把 KbId 指定为外键。此前只声明了 KbId 标量 + KnowledgeBase 导航，
            // EF 按约定另建了影子列 KnowledgeBaseId 当外键，导致 KbId 无 FK 约束、
            // 导航永远加载不出来，删库也会留下孤儿授权记录。
            e.HasOne(x => x.KnowledgeBase)
                .WithMany(k => k.Permissions)
                .HasForeignKey(x => x.KbId)
                .OnDelete(DeleteBehavior.Cascade); // 删库时级联清理授权
        });

        modelBuilder.Entity<ChatSession>(e =>
        {
            e.ToTable("chat_sessions");
            e.HasIndex(x => new { x.UserId, x.LastActiveAt });
        });

        modelBuilder.Entity<ChatMessage>(e =>
        {
            e.ToTable("chat_messages");
            e.HasIndex(x => x.SessionId);
        });

        modelBuilder.Entity<SysSetting>(e =>
        {
            e.ToTable("sys_settings");
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(128);
        });

        modelBuilder.Entity<AiInvocationLog>(e =>
        {
            e.ToTable("ai_invocation_logs");
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.SessionId, x.Id });
            e.Property(x => x.Model).HasMaxLength(128).IsRequired();
            e.Property(x => x.Question).HasMaxLength(200).IsRequired();
            e.Property(x => x.ErrorMessage).HasMaxLength(500);
        });

        modelBuilder.Entity<AiCostEntry>(e =>
        {
            e.ToTable("ai_cost_entries");
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => x.Category);
            e.Property(x => x.Category).HasMaxLength(32).IsRequired();
            e.Property(x => x.Model).HasMaxLength(128).IsRequired();
            e.Property(x => x.KnowledgeBaseScope).HasMaxLength(500);
            e.Property(x => x.InputPricePerMTok).HasColumnType("numeric(18,6)");
            e.Property(x => x.OutputPricePerMTok).HasColumnType("numeric(18,6)");
            e.Property(x => x.CostCny).HasColumnType("numeric(18,6)");
        });

        modelBuilder.Entity<AgentTool>(e =>
        {
            e.ToTable("sys_agent_tools");
            e.HasIndex(x => x.Name).IsUnique();
            e.HasIndex(x => x.Enabled);
            e.Property(x => x.Name).HasMaxLength(64).IsRequired();
            e.Property(x => x.DisplayName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Description).HasMaxLength(1000).IsRequired();
            e.Property(x => x.HttpMethod).HasMaxLength(8).IsRequired();
            e.Property(x => x.UrlTemplate).HasMaxLength(1000).IsRequired();
            e.Property(x => x.AuthHeaderName).HasMaxLength(64);
            e.Property(x => x.AuthEnvVar).HasMaxLength(64);
            e.Property(x => x.AuthValuePrefix).HasMaxLength(64);
            e.Property(x => x.AuthQueryParam).HasMaxLength(64);
        });

        // 工具调用白名单：工具/工具删除时级联清理；UserId 与 RoleId 二选一
        modelBuilder.Entity<AgentToolGrant>(e =>
        {
            e.ToTable("sys_agent_tool_grants", t =>
                t.HasCheckConstraint("CK_agent_tool_grants_target",
                    "\"UserId\" IS NOT NULL OR \"RoleId\" IS NOT NULL"));
            e.HasIndex(x => new { x.ToolId, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.ToolId, x.RoleId }).IsUnique();
            e.HasOne<AgentTool>().WithMany().HasForeignKey(x => x.ToolId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // 文档级授权：文档删除时级联清理；UserId 与 RoleId 二选一（与工具白名单同语义）
        modelBuilder.Entity<KbDocumentGrant>(e =>
        {
            e.ToTable("kb_document_grants", t =>
                t.HasCheckConstraint("CK_document_grants_target",
                    "\"UserId\" IS NOT NULL OR \"RoleId\" IS NOT NULL"));
            e.HasIndex(x => new { x.DocumentId, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.DocumentId, x.RoleId }).IsUnique();
            e.HasOne<KbDocument>().WithMany().HasForeignKey(x => x.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId)
                .OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Role>().WithMany().HasForeignKey(x => x.RoleId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SysAuditLog>(e =>
        {
            e.ToTable("sys_audit_logs");
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.Category, x.CreatedAt });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.Category).HasMaxLength(32).IsRequired();
            e.Property(x => x.Action).HasMaxLength(64).IsRequired();
            e.Property(x => x.Path).HasMaxLength(256).IsRequired();
            e.Property(x => x.UserName).HasMaxLength(128);
            e.Property(x => x.IpAddress).HasMaxLength(64);
            e.Property(x => x.UserAgent).HasMaxLength(256);
            e.Property(x => x.ErrorMessage).HasMaxLength(500);
        });

        modelBuilder.Entity<ToolApprovalLog>(e =>
        {
            e.ToTable("sys_tool_approval_logs");
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.SessionId, x.Id });
            e.HasIndex(x => x.UserId);
            e.Property(x => x.RequestId).HasMaxLength(64).IsRequired();
            e.Property(x => x.UserId).HasMaxLength(64).IsRequired();
            e.Property(x => x.UserName).HasMaxLength(128);
            e.Property(x => x.ToolName).HasMaxLength(128).IsRequired();
            e.Property(x => x.Summary).HasMaxLength(500).IsRequired();
            e.Property(x => x.Decision).HasMaxLength(32).IsRequired();
        });

        // 评测集：按库分组检索；ExpectedDocIdsJson/ExpectedKeywordsJson 是 jsonb 数组
        modelBuilder.Entity<EvalCase>(e =>
        {
            e.ToTable("sys_eval_cases");
            e.HasIndex(x => x.KnowledgeBaseId);
            e.Property(x => x.Question).HasMaxLength(500).IsRequired();
            e.Property(x => x.ExpectedDocIdsJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.ExpectedKeywordsJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.Note).HasMaxLength(500);
        });

        // 评测运行历史：每次跑一轮记一条，DetailsJson 是 jsonb 明细
        modelBuilder.Entity<EvalRun>(e =>
        {
            e.ToTable("sys_eval_runs");
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.DetailsJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.TriggeredBy).HasMaxLength(64).IsRequired();
        });

        // 回答层评测历史：与检索层分表——两者成本结构不同，趋势要分开看
        modelBuilder.Entity<EvalAnswerRun>(e =>
        {
            e.ToTable("sys_eval_answer_runs");
            e.HasIndex(x => x.CreatedAt);
            e.Property(x => x.Model).HasMaxLength(128).IsRequired();
            e.Property(x => x.DetailsJson).HasColumnType("jsonb").IsRequired();
            e.Property(x => x.TriggeredBy).HasMaxLength(64).IsRequired();
        });
    }
}
