using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261201140000_OriginalLessonFiles")]
public sealed class OriginalLessonFiles : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("OriginalFileHash", "cent_documents", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<string>("OriginalFileName", "cent_documents", maxLength: 240, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("OriginalFileHash", "cent_documents");
        migrationBuilder.DropColumn("OriginalFileName", "cent_documents");
    }
}
