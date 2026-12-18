using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations
{
    /// <summary>
    /// J09 cost reminders need an explicit basis: provider-actual amount vs configured
    /// per-request estimate. Existing rules never had a working cost source, so the
    /// product default (configured estimate) is the safe backfill.
    /// </summary>
    public partial class AddAiUsagePricing : Migration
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

            migrationBuilder.AddColumn<string>(name: "billing_json", table: "ai_request_logs",
                type: "jsonb", nullable: true);
            migrationBuilder.AddColumn<Guid>(name: "reminder_pending_id", table: "ai_request_logs",
                type: "uuid", nullable: true);
            migrationBuilder.CreateIndex(name: "IX_ai_request_logs_reminder_pending_id",
                table: "ai_request_logs", column: "reminder_pending_id",
                filter: "reminder_pending_id IS NOT NULL");

            migrationBuilder.CreateTable(
                name: "ai_model_pricing",
                columns: table => new
                {
                    model_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<Guid>(type: "uuid", nullable: false),
                    standard_json = table.Column<string>(type: "jsonb", nullable: true),
                    batch_json = table.Column<string>(type: "jsonb", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ai_model_pricing", x => x.model_id);
                    table.ForeignKey("FK_ai_model_pricing_ai_model_profiles_model_id", x => x.model_id,
                        "ai_model_profiles", "id", onDelete: ReferentialAction.Cascade);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(name: "ai_model_pricing");
            migrationBuilder.DropIndex(name: "IX_ai_request_logs_reminder_pending_id", table: "ai_request_logs");
            migrationBuilder.DropColumn(name: "reminder_pending_id", table: "ai_request_logs");
            migrationBuilder.DropColumn(name: "billing_json", table: "ai_request_logs");
            migrationBuilder.DropColumn(
                name: "cost_basis",
                table: "ai_usage_limit_rules");
        }
    }
}
