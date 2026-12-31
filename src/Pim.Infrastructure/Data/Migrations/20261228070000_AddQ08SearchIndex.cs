using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

public partial class AddQ08SearchIndex : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "search_index_states",
            columns: table => new
            {
                owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                domain = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                active_search_index_id = table.Column<Guid>(type: "uuid", nullable: true),
                running_search_index_id = table.Column<Guid>(type: "uuid", nullable: true),
                mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: true),
                attempt = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                request_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_succeeded_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                last_failed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                error_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                error_message = table.Column<string>(type: "text", nullable: true),
                affected_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                content_revision = table.Column<int>(type: "integer", nullable: false, defaultValue: 0),
                revision = table.Column<int>(type: "integer", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_search_index_states", x => new { x.owner_id, x.domain });
            });

        migrationBuilder.CreateTable(
            name: "search_index_documents",
            columns: table => new
            {
                owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                domain = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                search_index_id = table.Column<Guid>(type: "uuid", nullable: false),
                document_id = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                payload_json = table.Column<string>(type: "jsonb", nullable: false),
                content_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                indexed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_search_index_documents",
                    x => new { x.owner_id, x.domain, x.search_index_id, x.document_id });
            });

        migrationBuilder.CreateTable(
            name: "search_index_runs",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                domain = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                search_index_id = table.Column<Guid>(type: "uuid", nullable: false),
                mode = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                attempt = table.Column<int>(type: "integer", nullable: false),
                request_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                correlation_id = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: false),
                error_code = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                error_message = table.Column<string>(type: "text", nullable: true),
                started_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                completed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                affected_count = table.Column<int>(type: "integer", nullable: false, defaultValue: 0)
            },
            constraints: table => table.PrimaryKey("pk_search_index_runs", x => x.id));

        migrationBuilder.CreateTable(
            name: "search_result_snapshots",
            columns: table => new
            {
                revision = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                owner_id = table.Column<Guid>(type: "uuid", nullable: false),
                request_hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                payload_json = table.Column<string>(type: "jsonb", nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "now()"),
                expires_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table => table.PrimaryKey("pk_search_result_snapshots", x => x.revision));

        migrationBuilder.CreateIndex(
            name: "ix_search_index_documents_owner_id_domain_search_index_id",
            table: "search_index_documents",
            columns: new[] { "owner_id", "domain", "search_index_id" });
        migrationBuilder.CreateIndex(
            name: "ix_search_index_runs_correlation_id",
            table: "search_index_runs",
            column: "correlation_id");
        migrationBuilder.CreateIndex(
            name: "ix_search_index_runs_owner_id_domain_started_at",
            table: "search_index_runs",
            columns: new[] { "owner_id", "domain", "started_at" });
        migrationBuilder.CreateIndex(
            name: "ix_search_result_snapshots_owner_id_expires_at",
            table: "search_result_snapshots",
            columns: new[] { "owner_id", "expires_at" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("search_result_snapshots");
        migrationBuilder.DropTable("search_index_runs");
        migrationBuilder.DropTable("search_index_documents");
        migrationBuilder.DropTable("search_index_states");
    }
}
