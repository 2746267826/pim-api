using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[Migration("20261229010000_CorrectNotificationDeliverySemantics")]
public partial class CorrectNotificationDeliverySemantics : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "provider_accepted_at",
            table: "notification_deliveries",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.Sql("""
            UPDATE notification_deliveries
            SET provider_accepted_at = COALESCE(delivered_at, updated_at, created_at),
                delivered_at = NULL,
                status = 'ProviderAccepted'
            WHERE status = 'Delivered';

            UPDATE notification_event_device_states
            SET delivered_at = NULL;

            UPDATE notification_device_preferences
            SET last_delivered_at = NULL;

            UPDATE notification_deliveries AS delivery
            SET status = 'Suppressed',
                last_error_code = 'event_type_out_of_scope',
                last_error_message = '通知类型不在当前 Q06 系统推送范围',
                locked_until = NULL,
                locked_by = NULL,
                updated_at = now()
            FROM notification_events AS event
            WHERE delivery.event_id = event.id
              AND event.event_type = 'calendar.task.completed'
              AND delivery.status IN ('Pending', 'Retrying', 'Processing');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            UPDATE notification_deliveries
            SET delivered_at = NULL,
                status = 'Skipped',
                last_error_code = 'provider_acceptance_unavailable',
                last_error_message = '旧版本无法表示推送服务受理状态'
            WHERE status = 'ProviderAccepted';
            """);

        migrationBuilder.DropColumn(
            name: "provider_accepted_at",
            table: "notification_deliveries");
    }
}
