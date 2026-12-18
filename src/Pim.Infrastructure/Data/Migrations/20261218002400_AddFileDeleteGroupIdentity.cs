using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

public partial class AddFileDeleteGroupIdentity : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "delete_group_id",
            table: "file_items",
            type: "uuid",
            nullable: true);

        // Historical rows cannot prove which descendants belonged to the same
        // delete operation. Give each deleted row an isolated group so restore
        // never infers a cascade from a timestamp or path.
        migrationBuilder.Sql("UPDATE file_items SET delete_group_id = id WHERE is_deleted = TRUE AND delete_group_id IS NULL;");

        migrationBuilder.CreateIndex(
            name: "IX_file_items_provider_id_delete_group_id",
            table: "file_items",
            columns: new[] { "provider_id", "delete_group_id" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_file_items_provider_id_delete_group_id",
            table: "file_items");

        migrationBuilder.DropColumn(
            name: "delete_group_id",
            table: "file_items");
    }
}
