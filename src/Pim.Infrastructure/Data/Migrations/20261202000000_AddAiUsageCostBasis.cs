using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations
{
    /// <summary>
    /// J09 cost reminders need an explicit basis: provider-actual amount vs configured
    /// per-request estimate. Existing rules never had a working cost source, so the
    /// product default (configured estimate) is the safe backfill.
    /// </summary>
    public partial class AddAiUsageCostBasis : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "cost_basis",
                table: "ai_usage_limit_rules",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "configured_estimate");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cost_basis",
                table: "ai_usage_limit_rules");
        }
    }
}
