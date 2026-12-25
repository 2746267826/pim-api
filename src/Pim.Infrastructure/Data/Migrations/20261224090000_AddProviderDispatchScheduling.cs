using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

public partial class AddProviderDispatchScheduling : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>(
            name: "standard_concurrency_limit", table: "ai_provider_connections",
            type: "integer", nullable: false, defaultValue: 4);
        migrationBuilder.AddColumn<int>(
            name: "batch_concurrency_limit", table: "ai_provider_connections",
            type: "integer", nullable: false, defaultValue: 1);
        migrationBuilder.AddColumn<Guid>(
            name: "scheduling_revision", table: "ai_provider_connections",
            type: "uuid", nullable: false, defaultValueSql: "gen_random_uuid()");
        migrationBuilder.AddColumn<string>(
            name: "last_dispatch_group", table: "ai_provider_connections",
            type: "character varying(200)", maxLength: 200, nullable: true);
        migrationBuilder.AddCheckConstraint(
            name: "CK_ai_provider_connections_standard_concurrency_limit_positive",
            table: "ai_provider_connections",
            sql: "standard_concurrency_limit > 0");
        migrationBuilder.AddCheckConstraint(
            name: "CK_ai_provider_connections_batch_concurrency_limit_positive",
            table: "ai_provider_connections",
            sql: "batch_concurrency_limit > 0");

        migrationBuilder.CreateTable(
            name: "ai_provider_dispatch_leases",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                request_log_id = table.Column<Guid>(type: "uuid", nullable: true),
                request_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                dispatch_group = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                scheduling_revision = table.Column<Guid>(type: "uuid", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                lease_duration_seconds = table.Column<int>(type: "integer", nullable: false),
                lease_expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                released_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_ai_provider_dispatch_leases", x => x.id);
                table.ForeignKey("FK_ai_provider_dispatch_leases_ai_provider_connections_connection_id",
                    x => x.connection_id, "ai_provider_connections", "id", onDelete: ReferentialAction.Cascade);
                table.ForeignKey("FK_ai_provider_dispatch_leases_ai_request_logs_request_log_id",
                    x => x.request_log_id, "ai_request_logs", "id", onDelete: ReferentialAction.SetNull);
            });

        migrationBuilder.CreateIndex("IX_ai_provider_dispatch_leases_connection_id_request_key",
            "ai_provider_dispatch_leases", new[] { "connection_id", "request_key" }, unique: true);
        migrationBuilder.CreateIndex("IX_ai_provider_dispatch_leases_connection_id_kind_status_created_at_id",
            "ai_provider_dispatch_leases", new[] { "connection_id", "kind", "status", "created_at", "id" });
        migrationBuilder.CreateIndex("IX_ai_provider_dispatch_leases_status_lease_expires_at",
            "ai_provider_dispatch_leases", new[] { "status", "lease_expires_at" });
        migrationBuilder.CreateIndex("IX_ai_provider_dispatch_leases_request_log_id",
            "ai_provider_dispatch_leases", "request_log_id");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(name: "ai_provider_dispatch_leases");
        migrationBuilder.DropCheckConstraint(
            name: "CK_ai_provider_connections_standard_concurrency_limit_positive",
            table: "ai_provider_connections");
        migrationBuilder.DropCheckConstraint(
            name: "CK_ai_provider_connections_batch_concurrency_limit_positive",
            table: "ai_provider_connections");
        migrationBuilder.DropColumn(name: "standard_concurrency_limit", table: "ai_provider_connections");
        migrationBuilder.DropColumn(name: "batch_concurrency_limit", table: "ai_provider_connections");
        migrationBuilder.DropColumn(name: "scheduling_revision", table: "ai_provider_connections");
        migrationBuilder.DropColumn(name: "last_dispatch_group", table: "ai_provider_connections");
    }
}
