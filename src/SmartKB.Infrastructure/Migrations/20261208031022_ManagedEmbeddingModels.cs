using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Pgvector;

#nullable disable

namespace SmartKB.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ManagedEmbeddingModels : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "sys_embedding_rebuild_jobs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfigurationJson = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    Completed = table.Column<int>(type: "integer", nullable: false),
                    Total = table.Column<int>(type: "integer", nullable: false),
                    Error = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sys_embedding_rebuild_jobs", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "sys_embedding_rebuild_vectors",
                columns: table => new
                {
                    JobId = table.Column<Guid>(type: "uuid", nullable: false),
                    ChunkId = table.Column<long>(type: "bigint", nullable: false),
                    ContentHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Embedding = table.Column<Vector>(type: "vector(1024)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sys_embedding_rebuild_vectors", x => new { x.JobId, x.ChunkId });
                    table.ForeignKey(
                        name: "FK_sys_embedding_rebuild_vectors_kb_chunks_ChunkId",
                        column: x => x.ChunkId,
                        principalTable: "kb_chunks",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_sys_embedding_rebuild_vectors_sys_embedding_rebuild_jobs_Jo~",
                        column: x => x.JobId,
                        principalTable: "sys_embedding_rebuild_jobs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_sys_embedding_rebuild_jobs_CreatedAt",
                table: "sys_embedding_rebuild_jobs",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_sys_embedding_rebuild_vectors_ChunkId",
                table: "sys_embedding_rebuild_vectors",
                column: "ChunkId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "sys_embedding_rebuild_vectors");

            migrationBuilder.DropTable(
                name: "sys_embedding_rebuild_jobs");
        }
    }
}
