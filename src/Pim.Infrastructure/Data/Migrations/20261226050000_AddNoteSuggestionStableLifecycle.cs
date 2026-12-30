using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

public partial class AddNoteSuggestionStableLifecycle : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<Guid>(
            name: "model_profile_id",
            table: "note_task_suggestion_extractions",
            type: "uuid",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uuid");

        migrationBuilder.AlterColumn<Guid>(
            name: "model_revision",
            table: "note_task_suggestion_extractions",
            type: "uuid",
            nullable: true,
            oldClrType: typeof(Guid),
            oldType: "uuid");

        migrationBuilder.AlterColumn<string>(
            name: "model_endpoint",
            table: "note_task_suggestion_extractions",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: true,
            oldClrType: typeof(string),
            oldType: "character varying(2048)",
            oldMaxLength: 2048);

        migrationBuilder.AddColumn<string>(
            name: "source_kind",
            table: "note_task_suggestion_extractions",
            type: "character varying(32)",
            maxLength: 32,
            nullable: false,
            defaultValue: "TextModel");

        migrationBuilder.AddColumn<string>(
            name: "action_reference",
            table: "note_task_suggestions",
            type: "character varying(2000)",
            maxLength: 2_000,
            nullable: true);

        migrationBuilder.AddColumn<int>(
            name: "recommendation_index",
            table: "note_task_suggestions",
            type: "integer",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "recreation_source_target_id",
            table: "note_task_suggestions",
            type: "uuid",
            nullable: true);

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

        migrationBuilder.CreateIndex(
            name: "IX_note_task_suggestions_user_id_artifact_version_id_recommendation_index",
            table: "note_task_suggestions",
            columns: new[] { "user_id", "artifact_version_id", "recommendation_index" },
            unique: true,
            filter: "\"recommendation_index\" IS NOT NULL");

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

        migrationBuilder.Sql("""
            INSERT INTO note_task_suggestion_links (
                id, user_id, note_id, suggestion_id, kind, target_id, resolution,
                is_current, linked_at, replaced_at)
            SELECT
                suggestion.id,
                suggestion.user_id,
                suggestion.note_id,
                suggestion.id,
                suggestion.kind,
                CASE
                    WHEN suggestion.kind = 'Event' THEN suggestion.event_id
                    ELSE suggestion.task_id
                END,
                COALESCE(suggestion.resolution, 'Created'),
                TRUE,
                COALESCE(suggestion.confirmed_at, suggestion.updated_at, suggestion.created_at),
                NULL
            FROM note_task_suggestions AS suggestion
            WHERE suggestion.status = 'Confirmed'
                AND ((suggestion.kind = 'Event' AND suggestion.event_id IS NOT NULL)
                    OR (suggestion.kind <> 'Event' AND suggestion.task_id IS NOT NULL));
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DO $$
            BEGIN
                IF EXISTS (
                    SELECT 1 FROM note_task_suggestion_extractions
                    WHERE source_kind = 'DerivedRecommendations') THEN
                    RAISE EXCEPTION 'Cannot roll back structured recommendation imports without deleting user data';
                END IF;
            END $$;
            """);

        migrationBuilder.DropTable(name: "note_task_suggestion_links");
        migrationBuilder.DropIndex(
            name: "IX_note_task_suggestions_user_id_artifact_version_id_recommendation_index",
            table: "note_task_suggestions");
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
        migrationBuilder.DropColumn(name: "action_reference", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "recommendation_index", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "recreation_source_target_id", table: "note_task_suggestions");
        migrationBuilder.DropColumn(name: "source_kind", table: "note_task_suggestion_extractions");
        migrationBuilder.AlterColumn<Guid>(
            name: "model_profile_id",
            table: "note_task_suggestion_extractions",
            type: "uuid",
            nullable: false,
            oldClrType: typeof(Guid),
            oldType: "uuid",
            oldNullable: true);
        migrationBuilder.AlterColumn<Guid>(
            name: "model_revision",
            table: "note_task_suggestion_extractions",
            type: "uuid",
            nullable: false,
            oldClrType: typeof(Guid),
            oldType: "uuid",
            oldNullable: true);
        migrationBuilder.AlterColumn<string>(
            name: "model_endpoint",
            table: "note_task_suggestion_extractions",
            type: "character varying(2048)",
            maxLength: 2048,
            nullable: false,
            oldClrType: typeof(string),
            oldType: "character varying(2048)",
            oldMaxLength: 2048,
            oldNullable: true);
    }
}
