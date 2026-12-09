using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class DiscountCodes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines");

            migrationBuilder.AddColumn<Guid>(
                name: "DiscountCodeId",
                table: "cent_orders",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "cent_discount_attempts",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Failures = table.Column<int>(type: "int", nullable: false),
                    WindowEndsAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_discount_attempts", x => x.UserId);
                    table.ForeignKey(
                        name: "FK_cent_discount_attempts_cent_users_UserId",
                        column: x => x.UserId,
                        principalTable: "cent_users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "cent_discount_codes",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    Code = table.Column<string>(type: "varchar(16)", unicode: false, maxLength: 16, nullable: false),
                    Value = table.Column<long>(type: "bigint", nullable: false),
                    Percentage = table.Column<bool>(type: "bit", nullable: false),
                    UserLimit = table.Column<int>(type: "int", nullable: true),
                    ExpiresAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true),
                    DeactivatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_discount_codes", x => x.Id);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines",
                sql: "[ListRial] > 0 AND [DiscountRial] >= 0 AND [PayableRial] = [ListRial] - [DiscountRial] AND [PayableRial] >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_cent_orders_DiscountCodeId_UserId",
                table: "cent_orders",
                columns: new[] { "DiscountCodeId", "UserId" },
                unique: true,
                filter: "[DiscountCodeId] IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_cent_discount_codes_Code",
                table: "cent_discount_codes",
                column: "Code",
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_cent_orders_cent_discount_codes_DiscountCodeId",
                table: "cent_orders",
                column: "DiscountCodeId",
                principalTable: "cent_discount_codes",
                principalColumn: "Id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_cent_orders_cent_discount_codes_DiscountCodeId",
                table: "cent_orders");

            migrationBuilder.DropTable(
                name: "cent_discount_attempts");

            migrationBuilder.DropTable(
                name: "cent_discount_codes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines");

            migrationBuilder.DropIndex(
                name: "IX_cent_orders_DiscountCodeId_UserId",
                table: "cent_orders");

            migrationBuilder.DropColumn(
                name: "DiscountCodeId",
                table: "cent_orders");

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines",
                sql: "[ListRial] > 0 AND [DiscountRial] >= 0 AND [PayableRial] = [ListRial] - [DiscountRial] AND [PayableRial] > 0");
        }
    }
}
