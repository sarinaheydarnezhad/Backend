using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class PracticeChapterLinks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ChapterId",
                table: "cent_questions",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "AssessmentMode",
                table: "cent_attempts",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "overview",
                oldClrType: typeof(string),
                oldType: "nvarchar(36)",
                oldMaxLength: 36,
                oldDefaultValue: "overview");

            migrationBuilder.CreateIndex(
                name: "IX_cent_questions_ChapterId",
                table: "cent_questions",
                column: "ChapterId");

            migrationBuilder.AddForeignKey(
                name: "FK_cent_questions_cent_chapters_ChapterId",
                table: "cent_questions",
                column: "ChapterId",
                principalTable: "cent_chapters",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_cent_questions_cent_chapters_ChapterId",
                table: "cent_questions");

            migrationBuilder.DropIndex(
                name: "IX_cent_questions_ChapterId",
                table: "cent_questions");

            migrationBuilder.DropColumn(
                name: "ChapterId",
                table: "cent_questions");

            migrationBuilder.AlterColumn<string>(
                name: "AssessmentMode",
                table: "cent_attempts",
                type: "nvarchar(36)",
                maxLength: 36,
                nullable: false,
                defaultValue: "overview",
                oldClrType: typeof(string),
                oldType: "nvarchar(64)",
                oldMaxLength: 64,
                oldDefaultValue: "overview");
        }
    }
}
