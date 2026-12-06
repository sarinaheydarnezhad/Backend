using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class ExamVersionSections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "TemplateRevision",
                table: "cent_exam_versions",
                type: "int",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cent_exam_version_sections",
                columns: table => new
                {
                    ExamVersionId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    SubjectId = table.Column<string>(type: "nvarchar(24)", maxLength: 24, nullable: false),
                    DurationMinutes = table.Column<int>(type: "int", nullable: false),
                    RequiredQuestionCount = table.Column<int>(type: "int", nullable: true),
                    Topic = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    TopicId = table.Column<Guid>(type: "uniqueidentifier", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_exam_version_sections", x => new { x.ExamVersionId, x.Position });
                    table.CheckConstraint("CK_cent_exam_version_section_limits", "[DurationMinutes] > 0 AND ([RequiredQuestionCount] IS NULL OR [RequiredQuestionCount] > 0)");
                    table.ForeignKey(
                        name: "FK_cent_exam_version_sections_cent_exam_versions_ExamVersionId",
                        column: x => x.ExamVersionId,
                        principalTable: "cent_exam_versions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cent_exam_version_sections");

            migrationBuilder.DropColumn(
                name: "TemplateRevision",
                table: "cent_exam_versions");
        }
    }
}
