using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class ExamVersionQuestionLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DurationMinutes",
                table: "cent_exam_versions",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExamKind",
                table: "cent_exam_versions",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SubscriptionOnly",
                table: "cent_exam_versions",
                type: "bit",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Title",
                table: "cent_exam_versions",
                type: "nvarchar(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cent_exam_version_questions",
                columns: table => new
                {
                    ExamVersionId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    Position = table.Column<int>(type: "int", nullable: false),
                    QuestionId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    LegacyQuestionJson = table.Column<string>(type: "nvarchar(max)", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_exam_version_questions", x => new { x.ExamVersionId, x.Position });
                    table.CheckConstraint("CK_cent_exam_version_question_source", "([QuestionId] IS NOT NULL AND [LegacyQuestionJson] IS NULL) OR ([QuestionId] IS NULL AND [LegacyQuestionJson] IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_cent_exam_version_questions_cent_exam_versions_ExamVersionId",
                        column: x => x.ExamVersionId,
                        principalTable: "cent_exam_versions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_cent_exam_version_questions_cent_questions_QuestionId",
                        column: x => x.QuestionId,
                        principalTable: "cent_questions",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_cent_exam_version_questions_QuestionId",
                table: "cent_exam_version_questions",
                column: "QuestionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cent_exam_version_questions");

            migrationBuilder.DropColumn(
                name: "DurationMinutes",
                table: "cent_exam_versions");

            migrationBuilder.DropColumn(
                name: "ExamKind",
                table: "cent_exam_versions");

            migrationBuilder.DropColumn(
                name: "SubscriptionOnly",
                table: "cent_exam_versions");

            migrationBuilder.DropColumn(
                name: "Title",
                table: "cent_exam_versions");
        }
    }
}
