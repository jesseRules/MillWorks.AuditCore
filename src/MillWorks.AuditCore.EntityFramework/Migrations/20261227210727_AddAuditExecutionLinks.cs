using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditExecutionLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AuditExecutionLinks",
                schema: "audit",
                columns: table => new
                {
                    Channel = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    LogicalId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EnvelopeId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EventId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ExecutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OperationKey = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false),
                    TraceId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: true),
                    ServerSpanId = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: true),
                    TraceFlags = table.Column<byte>(type: "tinyint", nullable: true),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditExecutionLinks", x => new { x.Channel, x.LogicalId });
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditExecutionLinks_TenantId_ExecutionId",
                schema: "audit",
                table: "AuditExecutionLinks",
                columns: new[] { "TenantId", "ExecutionId" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditExecutionLinks_TenantId_TraceId_ServerSpanId",
                schema: "audit",
                table: "AuditExecutionLinks",
                columns: new[] { "TenantId", "TraceId", "ServerSpanId" },
                filter: "[TraceId] IS NOT NULL AND [ServerSpanId] IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AuditExecutionLinks",
                schema: "audit");
        }
    }
}
