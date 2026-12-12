using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class FreeStorePackages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines");

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines",
                sql: "[ListRial] >= 0 AND [DiscountRial] >= 0 AND [PayableRial] = [ListRial] - [DiscountRial] AND [PayableRial] >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines");

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_subject_line_amount",
                table: "cent_subject_order_lines",
                sql: "[ListRial] > 0 AND [DiscountRial] >= 0 AND [PayableRial] = [ListRial] - [DiscountRial] AND [PayableRial] >= 0");
        }
    }
}
