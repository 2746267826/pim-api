using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

namespace Pim.Infrastructure.Data.Migrations;

[DbContext(typeof(PimDbContext))]
[Migration("20261217120000_PreserveDiagnosticDetails")]
public sealed class PreserveDiagnosticDetails : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AlterColumn<string>(name: "message", table: "diagnostic_events",
            type: "text", nullable: false, oldClrType: typeof(string),
            oldType: "character varying(2000)", oldMaxLength: 2000);
        migrationBuilder.AlterColumn<string>(name: "stack_trace", table: "diagnostic_events",
            type: "text", nullable: true, oldClrType: typeof(string),
            oldType: "character varying(12000)", oldMaxLength: 12000, oldNullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // PostgreSQL rejects downgrade when data exceeds the old limits, preserving the records.
        migrationBuilder.AlterColumn<string>(name: "message", table: "diagnostic_events",
            type: "character varying(2000)", maxLength: 2000, nullable: false,
            oldClrType: typeof(string), oldType: "text");
        migrationBuilder.AlterColumn<string>(name: "stack_trace", table: "diagnostic_events",
            type: "character varying(12000)", maxLength: 12000, nullable: true,
            oldClrType: typeof(string), oldType: "text", oldNullable: true);
    }
}
