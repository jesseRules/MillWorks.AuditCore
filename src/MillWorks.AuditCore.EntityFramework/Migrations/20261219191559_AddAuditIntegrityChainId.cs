using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditIntegrityChainId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditIntegrity_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity");

            migrationBuilder.AddColumn<Guid>(
                name: "ChainId",
                schema: "audit",
                table: "AuditIntegrity",
                type: "uniqueidentifier",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"));

            migrationBuilder.CreateIndex(
                name: "IX_AuditIntegrity_ChainId_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity",
                columns: new[] { "ChainId", "SequenceNumber" },
                unique: true)
                .Annotation("SqlServer:Include", new[] { "TrustedTimestamp" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditIntegrity_ChainId_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity");

            migrationBuilder.DropColumn(
                name: "ChainId",
                schema: "audit",
                table: "AuditIntegrity");

            migrationBuilder.CreateIndex(
                name: "IX_AuditIntegrity_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity",
                column: "SequenceNumber",
                unique: true)
                .Annotation("SqlServer:Include", new[] { "TrustedTimestamp" });
        }
    }
}
