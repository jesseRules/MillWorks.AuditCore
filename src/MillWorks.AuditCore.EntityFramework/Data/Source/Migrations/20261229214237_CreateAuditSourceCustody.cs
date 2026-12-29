using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Data.Source.Migrations
{
    /// <inheritdoc />
    public partial class CreateAuditSourceCustody : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "audit");

            migrationBuilder.CreateTable(
                name: "AuditEnvelopeIdentities",
                schema: "audit",
                columns: table => new
                {
                    Channel = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    LogicalId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Kind = table.Column<int>(type: "int", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ContentVersion = table.Column<int>(type: "int", nullable: false),
                    Fingerprint = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    AcceptedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditEnvelopeIdentities", x => new { x.Channel, x.LogicalId });
                    table.CheckConstraint("CK_AuditEnvelopeIdentities_SourceChannel", "[Channel] COLLATE Latin1_General_100_BIN2 = N'outbox' AND DATALENGTH([Channel]) = 12");
                });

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
                    table.CheckConstraint("CK_AuditExecutionLinks_SourceChannel", "[Channel] COLLATE Latin1_General_100_BIN2 = N'outbox' AND DATALENGTH([Channel]) = 12");
                });

            migrationBuilder.CreateTable(
                name: "AuditOutbox",
                schema: "audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    EnvelopeJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    EnvelopeVersion = table.Column<int>(type: "int", nullable: false, defaultValue: 1),
                    Status = table.Column<int>(type: "int", nullable: false, defaultValue: 0),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false, defaultValueSql: "GETUTCDATE()"),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NextRetryAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AttemptCount = table.Column<int>(type: "int", nullable: false),
                    LastError = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: true),
                    IdempotencyKey = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    LeaseOwner = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    FailureCycleId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    FailureTenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ResolutionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditOutbox", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AuditOutboxOperations",
                schema: "audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestHash = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(40)", maxLength: 40, nullable: false),
                    ResultJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    VerifyUntil = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditOutboxOperations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AuditOutboxResolutions",
                schema: "audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OutboxRowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FailureCycleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    ActorId = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    Reason = table.Column<string>(type: "nvarchar(2000)", maxLength: 2000, nullable: false),
                    Action = table.Column<string>(type: "nvarchar(16)", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditOutboxResolutions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AuditOutboxFailureHandoffs",
                schema: "audit",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OutboxRowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    FailureCycleId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    TenantId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    EnvelopeJson = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    ReasonCode = table.Column<string>(type: "nvarchar(80)", maxLength: 80, nullable: false),
                    Status = table.Column<int>(type: "int", nullable: false),
                    CreatedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    NextRetryAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ClaimToken = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: true),
                    LeaseExpiresAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    AttemptCount = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AuditOutboxFailureHandoffs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AuditOutboxFailureHandoffs_AuditOutbox_OutboxRowId",
                        column: x => x.OutboxRowId,
                        principalSchema: "audit",
                        principalTable: "AuditOutbox",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AuditEnvelopeIdentities_TenantId",
                schema: "audit",
                table: "AuditEnvelopeIdentities",
                column: "TenantId");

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

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutbox_Claimable",
                schema: "audit",
                table: "AuditOutbox",
                columns: new[] { "Status", "NextRetryAt", "LeaseExpiresAt", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutbox_CreatedAt",
                schema: "audit",
                table: "AuditOutbox",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutbox_Status_CompletedAt_Id",
                schema: "audit",
                table: "AuditOutbox",
                columns: new[] { "Status", "CompletedAt", "Id" });

            migrationBuilder.CreateIndex(
                name: "UX_AuditOutbox_IdempotencyKey",
                schema: "audit",
                table: "AuditOutbox",
                column: "IdempotencyKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutboxFailureHandoffs_OutboxRowId_FailureCycleId",
                schema: "audit",
                table: "AuditOutboxFailureHandoffs",
                columns: new[] { "OutboxRowId", "FailureCycleId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutboxFailureHandoffs_Status_NextRetryAt_LeaseExpiresAt_CreatedAt",
                schema: "audit",
                table: "AuditOutboxFailureHandoffs",
                columns: new[] { "Status", "NextRetryAt", "LeaseExpiresAt", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutboxOperations_VerifyUntil",
                schema: "audit",
                table: "AuditOutboxOperations",
                column: "VerifyUntil");

            migrationBuilder.CreateIndex(
                name: "IX_AuditOutboxResolutions_OutboxRowId_FailureCycleId",
                schema: "audit",
                table: "AuditOutboxResolutions",
                columns: new[] { "OutboxRowId", "FailureCycleId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AuditEnvelopeIdentities",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "AuditExecutionLinks",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "AuditOutboxFailureHandoffs",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "AuditOutboxOperations",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "AuditOutboxResolutions",
                schema: "audit");

            migrationBuilder.DropTable(
                name: "AuditOutbox",
                schema: "audit");
        }
    }
}
