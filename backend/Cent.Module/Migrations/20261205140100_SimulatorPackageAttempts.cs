using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class SimulatorPackageAttempts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ExamVersionIdsJson",
                table: "cent_recommended_bundles",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "PackageOnly",
                table: "cent_exam_versions",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "StoreDiscountPriceRial",
                table: "cent_exam_versions",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "StorePriceRial",
                table: "cent_exam_versions",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cent_package_exam_attempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrderId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ExamVersionId = table.Column<string>(type: "nvarchar(100)", maxLength: 100, nullable: false),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_package_exam_attempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_cent_package_exam_attempts_cent_exam_versions_ExamVersionId",
                        column: x => x.ExamVersionId,
                        principalTable: "cent_exam_versions",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_cent_package_exam_attempts_cent_orders_OrderId",
                        column: x => x.OrderId,
                        principalTable: "cent_orders",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_cent_package_exam_attempts_ExamVersionId",
                table: "cent_package_exam_attempts",
                column: "ExamVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_cent_package_exam_attempts_OrderId_ExamVersionId",
                table: "cent_package_exam_attempts",
                columns: new[] { "OrderId", "ExamVersionId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "cent_package_exam_attempts");

            migrationBuilder.DropColumn(
                name: "ExamVersionIdsJson",
                table: "cent_recommended_bundles");

            migrationBuilder.DropColumn(
                name: "PackageOnly",
                table: "cent_exam_versions");

            migrationBuilder.DropColumn(
                name: "StoreDiscountPriceRial",
                table: "cent_exam_versions");

            migrationBuilder.DropColumn(
                name: "StorePriceRial",
                table: "cent_exam_versions");
        }
    }
}
