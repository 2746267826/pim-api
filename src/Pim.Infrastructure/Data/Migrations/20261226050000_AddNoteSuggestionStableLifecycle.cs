using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[DbContext(typeof(PimDbContext))]
[Migration("20261226050000_AddNoteSuggestionStableLifecycle")]
public sealed class AddNoteSuggestionStableLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "stable_item_key",
            table: "note_task_suggestions",
            type: "character varying(64)",
            maxLength: 64,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "source_reference",
            table: "note_task_suggestions",
            type: "character varying(2000)",
            maxLength: 2_000,
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "resolution",
            table: "note_task_suggestions",
            type: "character varying(32)",
            maxLength: 32,
            nullable: true);

        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_task_id",
            table: "note_task_suggestions");
        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_event_id",
            table: "note_task_suggestions");

        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_task_id",
            table: "note_task_suggestions",
            column: "task_id");
        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_event_id",
            table: "note_task_suggestions",
            column: "event_id");
        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_user_id_note_id_stable_item_key_created_at",
            table: "note_task_suggestions",
            columns: new[] { "user_id", "note_id", "stable_item_key", "created_at" });

        migrationBuilder.CreateTable(
            name: "note_task_suggestion_links",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                note_id = table.Column<Guid>(type: "uuid", nullable: false),
                suggestion_id = table.Column<Guid>(type: "uuid", nullable: false),
                kind = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                target_id = table.Column<Guid>(type: "uuid", nullable: false),
                resolution = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                is_current = table.Column<bool>(type: "boolean", nullable: false),
                linked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                replaced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_note_task_suggestion_links", x => x.id);
                table.ForeignKey(
                    name: "FK_note_task_suggestion_links_note_task_suggestions_suggestion_id",
                    column: x => x.suggestion_id,
                    principalTable: "note_task_suggestions",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestion_links_suggestion_id",
            table: "note_task_suggestion_links",
            column: "suggestion_id",
            unique: true,
            filter: "\"is_current\" = TRUE");
        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestion_links_user_id_note_id_target_id",
            table: "note_task_suggestion_links",
            columns: new[] { "user_id", "note_id", "target_id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "note_task_suggestion_links");
        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_user_id_note_id_stable_item_key_created_at",
            table: "note_task_suggestions");
        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_task_id",
            table: "note_task_suggestions");
        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_event_id",
            table: "note_task_suggestions");
        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_task_id",
            table: "note_task_suggestions",
            column: "task_id",
            unique: true,
            filter: "\"task_id\" IS NOT NULL");
        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_event_id",
            table: "note_task_suggestions",
            column: "event_id",
            unique: true,
            filter: "\"event_id\" IS NOT NULL");
        migrationBuilder.DropColumn(name: "stable_item_key", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "source_reference", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "resolution", table: "note_task_suggestions");
    }
}
