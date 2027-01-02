using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AiObservatory.Data.Migrations
{
    /// <inheritdoc />
    public partial class ReviewFindingsContractVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "ContractVersion",
                table: "AdversarialReviewRuns",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Even a captured empty set needs its version to reject a stale legacy replay.
            migrationBuilder.Sql(
                """
                DO $$
                BEGIN
                    LOCK TABLE "AdversarialReviewRuns" IN ACCESS EXCLUSIVE MODE;
                    IF EXISTS (SELECT 1 FROM "AdversarialReviewRuns" WHERE "ContractVersion" IS NOT NULL) THEN
                        RAISE EXCEPTION 'ReviewFindingsContractVersion rollback refused while versioned findings exist';
                    END IF;
                END $$;
                """);

            migrationBuilder.DropColumn(
                name: "ContractVersion",
                table: "AdversarialReviewRuns");
        }
    }
}
