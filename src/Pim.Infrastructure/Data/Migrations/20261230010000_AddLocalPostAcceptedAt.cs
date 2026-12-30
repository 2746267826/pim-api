using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[Migration("20261230010000_AddLocalPostAcceptedAt")]
public partial class AddLocalPostAcceptedAt : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "local_post_accepted_at",
            table: "notification_event_device_states",
            type: "timestamp with time zone",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "local_post_accepted_at",
            table: "notification_event_device_states");
    }
}
