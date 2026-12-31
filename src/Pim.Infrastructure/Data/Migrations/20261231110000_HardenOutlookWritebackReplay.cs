using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[DbContext(typeof(PimDbContext))]
[Migration("20261231110000_HardenOutlookWritebackReplay")]
public partial class HardenOutlookWritebackReplay : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "concurrency_version",
            table: "outlook_writeback_operations",
            type: "integer",
            nullable: false,
            defaultValue: 0);

        migrationBuilder.AddColumn<string>(
            name: "request_json",
            table: "outlook_writeback_operations",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "remote_event_id",
            table: "outlook_writeback_operations",
            type: "character varying(512)",
            maxLength: 512,
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "outlook_sync_batch_id",
            table: "outlook_writeback_operations",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "sparse_target_json",
            table: "outlook_writeback_operations",
            type: "jsonb",
            nullable: true);

        migrationBuilder.AddColumn<bool>(
            name: "success_audit_pending",
            table: "outlook_writeback_operations",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "success_audit_claimed_at",
            table: "outlook_writeback_operations",
            type: "timestamp with time zone",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(
            name: "concurrency_version",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "request_json",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "remote_event_id",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "outlook_sync_batch_id",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "sparse_target_json",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "success_audit_pending",
            table: "outlook_writeback_operations");

        migrationBuilder.DropColumn(
            name: "success_audit_claimed_at",
            table: "outlook_writeback_operations");
    }
}
