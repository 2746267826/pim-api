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

        // Leave existing rows null. Their original cascade membership cannot be
        // reconstructed safely, so folder restore remains fail-closed until a
        // new delete operation writes a stable shared group identity.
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
