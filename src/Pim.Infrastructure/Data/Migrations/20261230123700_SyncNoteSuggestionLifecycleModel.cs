using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Pim.Infrastructure.Data;

#nullable disable

namespace Pim.Infrastructure.Data.Migrations;

[DbContext(typeof(PimDbContext))]
[Migration("20261230123700_SyncNoteSuggestionLifecycleModel")]
public partial class SyncNoteSuggestionLifecycleModel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
    }
}
