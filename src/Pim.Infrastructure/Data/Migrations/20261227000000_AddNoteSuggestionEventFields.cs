using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

public partial class AddNoteSuggestionEventFields : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>(
            name: "all_day", table: "note_task_suggestions", type: "boolean",
            nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<DateOnly>(
            name: "all_day_start_date", table: "note_task_suggestions", type: "date",
            nullable: true);
        migrationBuilder.AddColumn<DateOnly>(
            name: "all_day_end_date_exclusive", table: "note_task_suggestions", type: "date",
            nullable: true);
        migrationBuilder.AddColumn<bool>(
            name: "is_reminder_on", table: "note_task_suggestions", type: "boolean",
            nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<int>(
            name: "reminder_minutes_before_start", table: "note_task_suggestions",
            type: "integer", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "all_day", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "all_day_start_date", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "all_day_end_date_exclusive", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "is_reminder_on", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "reminder_minutes_before_start", table: "note_task_suggestions");
    }
}
