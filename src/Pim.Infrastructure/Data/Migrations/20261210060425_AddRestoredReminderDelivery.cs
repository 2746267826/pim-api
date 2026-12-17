using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddRestoredReminderDelivery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "restore_delivery_state",
                table: "reminders",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_reminders_restored_pending_due",
                table: "reminders",
                column: "scheduled_at",
                filter: "restore_delivery_state = 'Pending' AND deleted_at IS NULL AND status IN ('Open', 'Snoozed')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_reminders_restored_pending_due",
                table: "reminders");

            migrationBuilder.DropColumn(
                name: "restore_delivery_state",
                table: "reminders");
        }
    }
}
