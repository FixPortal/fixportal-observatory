using System;
using Microsoft.EntityFrameworkCore.Migrations;
using NodaTime;

#nullable disable

namespace AiObservatory.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddReviewInvocations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "DeletedReviews",
                columns: table => new
                {
                    RunId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletedReviews", x => x.RunId);
                });

            migrationBuilder.CreateTable(
                name: "ReviewInvocations",
                columns: table => new
                {
                    InvocationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    RunId = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Vendor = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    EvidenceKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    OccurredAt = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    ObservedAt = table.Column<Instant>(type: "timestamp with time zone", nullable: false),
                    Payload = table.Column<string>(type: "character varying(32768)", maxLength: 32768, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReviewInvocations", x => new { x.InvocationId, x.Revision });
                });

            migrationBuilder.CreateIndex(
                name: "IX_ReviewInvocations_EvidenceKey",
                table: "ReviewInvocations",
                column: "EvidenceKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReviewInvocations_OccurredAt",
                table: "ReviewInvocations",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_ReviewInvocations_RunId_OccurredAt",
                table: "ReviewInvocations",
                columns: new[] { "RunId", "OccurredAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeletedReviews");

            migrationBuilder.DropTable(
                name: "ReviewInvocations");
        }
    }
}
