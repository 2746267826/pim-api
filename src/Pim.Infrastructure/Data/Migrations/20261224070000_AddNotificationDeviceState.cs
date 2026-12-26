using System;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[DbContext(typeof(PimDbContext))]
[Migration("20261224070000_AddNotificationDeviceState")]
public partial class AddNotificationDeviceState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "category_key",
            table: "notification_events",
            type: "character varying(120)",
            maxLength: 120,
            nullable: false,
            defaultValue: "");
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "updated_at",
            table: "notification_events",
            type: "timestamp with time zone",
            nullable: false,
            defaultValueSql: "now()");
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "resolved_at",
            table: "notification_events",
            type: "timestamp with time zone",
            nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "invalidated_at",
            table: "notification_events",
            type: "timestamp with time zone",
            nullable: true);
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "expires_at",
            table: "notification_events",
            type: "timestamp with time zone",
            nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "source_note_id", table: "notification_events", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "source_run_id", table: "notification_events", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "source_version_id", table: "notification_events", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<Guid>(name: "source_object_id", table: "notification_events", type: "uuid", nullable: true);

        migrationBuilder.CreateTable(
            name: "notification_device_preferences",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                platform = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                notifications_enabled = table.Column<bool>(type: "boolean", nullable: false),
                in_app_enabled = table.Column<bool>(type: "boolean", nullable: false),
                system_permission_granted = table.Column<bool>(type: "boolean", nullable: false),
                time_zone_id = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false, defaultValue: "UTC"),
                dnd_schedule_json = table.Column<string>(type: "text", nullable: false, defaultValue: "[]"),
                push_subscription_status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                last_online_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_delivered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_error_code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                last_error_message = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table => table.PrimaryKey("PK_notification_device_preferences", x => x.id));

        migrationBuilder.CreateTable(
            name: "notification_category_preferences",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                category_key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                enabled = table.Column<bool>(type: "boolean", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table => table.PrimaryKey("PK_notification_category_preferences", x => x.id));

        migrationBuilder.CreateTable(
            name: "notification_event_device_states",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                event_id = table.Column<Guid>(type: "uuid", nullable: false),
                user_id = table.Column<Guid>(type: "uuid", nullable: false),
                device_id = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                delivered_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                clicked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                dismissed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                suppressed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                suppression_reason = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                last_seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_notification_event_device_states", x => x.id);
                table.ForeignKey(
                    name: "FK_notification_event_device_states_notification_events_event_id",
                    column: x => x.event_id,
                    principalTable: "notification_events",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex("IX_notification_device_preferences_user_id_device_id", "notification_device_preferences", new[] { "user_id", "device_id" }, unique: true);
        migrationBuilder.CreateIndex("IX_notification_device_preferences_user_id_updated_at", "notification_device_preferences", new[] { "user_id", "updated_at" });
        migrationBuilder.CreateIndex("IX_notification_category_preferences_user_id_device_id_category_key", "notification_category_preferences", new[] { "user_id", "device_id", "category_key" }, unique: true);
        migrationBuilder.CreateIndex("IX_notification_category_preferences_user_id_device_id", "notification_category_preferences", new[] { "user_id", "device_id" });
        migrationBuilder.CreateIndex("IX_notification_event_device_states_event_id_device_id", "notification_event_device_states", new[] { "event_id", "device_id" }, unique: true);
        migrationBuilder.CreateIndex("IX_notification_event_device_states_user_id_device_id_updated_at", "notification_event_device_states", new[] { "user_id", "device_id", "updated_at" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("notification_event_device_states");
        migrationBuilder.DropTable("notification_category_preferences");
        migrationBuilder.DropTable("notification_device_preferences");
        migrationBuilder.DropColumn("category_key", "notification_events");
        migrationBuilder.DropColumn("updated_at", "notification_events");
        migrationBuilder.DropColumn("resolved_at", "notification_events");
        migrationBuilder.DropColumn("invalidated_at", "notification_events");
        migrationBuilder.DropColumn("expires_at", "notification_events");
    }
}
