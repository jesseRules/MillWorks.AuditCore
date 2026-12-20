using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class AddAuditEventTenantDateIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_AuditEvents_Tenant_Date_EventId",
                schema: "audit",
                table: "AuditEvents",
                columns: new[] { "TenantId", "InsertedDate", "EventId" },
                descending: new[] { false, true, true })
                .Annotation("SqlServer:Include", new[] { "EventType", "AppUserId", "User" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditEvents_Tenant_Date_EventId",
                schema: "audit",
                table: "AuditEvents");
        }
    }
}
