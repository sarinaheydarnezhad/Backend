using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class SingleActiveDiagnosticExam : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "UX_cent_exam_versions_active_diagnostic",
                table: "cent_exam_versions",
                column: "ExamKind",
                unique: true,
                filter: "[ExamKind] = 'diagnostic' AND [Status] = 'PUBLISHED' AND [AvailableForNewStarts] = 1");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UX_cent_exam_versions_active_diagnostic",
                table: "cent_exam_versions");
        }
    }
}
