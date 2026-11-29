using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class StorePricing : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_term",
                table: "cent_subject_access");

            migrationBuilder.DropIndex(
                name: "IX_cent_subject_access_UserId_SubjectId_ExpiresAt",
                table: "cent_subject_access");

            migrationBuilder.AddColumn<string>(
                name: "PlansJson",
                table: "cent_subject_offers",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "ExpiresAt",
                table: "cent_subject_access",
                type: "datetimeoffset",
                nullable: true,
                oldClrType: typeof(DateTimeOffset),
                oldType: "datetimeoffset");

            migrationBuilder.AddColumn<string>(
                name: "PlansJson",
                table: "cent_recommended_bundles",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_term",
                table: "cent_subject_access",
                sql: "[ExpiresAt] IS NULL OR [ExpiresAt] > [StartsAt]");

            migrationBuilder.CreateIndex(
                name: "IX_cent_subject_access_UserId_SubjectId_ExpiresAt",
                table: "cent_subject_access",
                columns: new[] { "UserId", "SubjectId", "ExpiresAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                IF EXISTS (SELECT 1 FROM [cent_subject_access] WHERE [ExpiresAt] IS NULL)
                    OR EXISTS (SELECT 1 FROM [cent_subject_offers] WHERE [PlansJson] IS NOT NULL)
                    OR EXISTS (SELECT 1 FROM [cent_recommended_bundles] WHERE [PlansJson] IS NOT NULL)
                    THROW 51004, 'Store pricing or permanent access is in use.', 1;
                """);

            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_term",
                table: "cent_subject_access");

            migrationBuilder.DropIndex(
                name: "IX_cent_subject_access_UserId_SubjectId_ExpiresAt",
                table: "cent_subject_access");

            migrationBuilder.DropColumn(
                name: "PlansJson",
                table: "cent_subject_offers");

            migrationBuilder.DropColumn(
                name: "PlansJson",
                table: "cent_recommended_bundles");

            migrationBuilder.AlterColumn<DateTimeOffset>(
                name: "ExpiresAt",
                table: "cent_subject_access",
                type: "datetimeoffset",
                nullable: false,
                oldClrType: typeof(DateTimeOffset),
                oldType: "datetimeoffset",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_term",
                table: "cent_subject_access",
                sql: "[ExpiresAt] > [StartsAt]");

            migrationBuilder.CreateIndex(
                name: "IX_cent_subject_access_UserId_SubjectId_ExpiresAt",
                table: "cent_subject_access",
                columns: new[] { "UserId", "SubjectId", "ExpiresAt" });
        }
    }
}
