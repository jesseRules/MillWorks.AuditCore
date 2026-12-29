using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class IndexCompletedOutboxRetention : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_AuditOutbox_Status_CompletedAt_Id",
                schema: "audit",
                table: "AuditOutbox",
                columns: new[] { "Status", "CompletedAt", "Id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditOutbox_Status_CompletedAt_Id",
                schema: "audit",
                table: "AuditOutbox");
        }
    }
}
