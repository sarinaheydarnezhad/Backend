using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class PracticeAttemptTiming : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TimedDeadline",
                table: "cent_attempts",
                type: "datetimeoffset",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "TimingLeaseId",
                table: "cent_attempts",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "TimingLeaseUntil",
                table: "cent_attempts",
                type: "datetimeoffset",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TimedDeadline",
                table: "cent_attempts");

            migrationBuilder.DropColumn(
                name: "TimingLeaseId",
                table: "cent_attempts");

            migrationBuilder.DropColumn(
                name: "TimingLeaseUntil",
                table: "cent_attempts");
        }
    }
}
