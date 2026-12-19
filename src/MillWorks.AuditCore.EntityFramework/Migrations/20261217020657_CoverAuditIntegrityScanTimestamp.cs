using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class CoverAuditIntegrityScanTimestamp : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditIntegrity_SequenceNumber",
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

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditIntegrity_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity");

            migrationBuilder.CreateIndex(
                name: "IX_AuditIntegrity_SequenceNumber",
                schema: "audit",
                table: "AuditIntegrity",
                column: "SequenceNumber",
                unique: true);
        }
    }
}
