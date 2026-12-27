using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace MillWorks.AuditCore.EntityFramework.Migrations
{
    /// <inheritdoc />
    public partial class CoverAuditVerificationInputs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_AuditIntegrity_Verification",
                schema: "audit",
                table: "AuditIntegrity",
                columns: new[] { "ChainId", "SequenceNumber" },
                unique: true)
                .Annotation("SqlServer:Include", new[] { "TrustedTimestamp", "EventId", "EventHash", "PreviousEventHash", "Checksum", "AlgorithmVersion", "DigitalSignature", "DigitalSignatureKeyId", "HmacSignature", "HmacKeyId" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_AuditIntegrity_Verification",
                schema: "audit",
                table: "AuditIntegrity");
        }
    }
}
