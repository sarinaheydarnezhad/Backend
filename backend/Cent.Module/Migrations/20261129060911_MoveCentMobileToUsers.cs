using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Cent.Module.Migrations
{
    /// <inheritdoc />
    public partial class MoveCentMobileToUsers : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Phone",
                table: "cent_users",
                type: "varchar(13)",
                unicode: false,
                maxLength: 13,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "PhoneVerifiedAt",
                table: "cent_users",
                type: "datetimeoffset",
                nullable: true);

            // Dynamic SQL resolves the new columns when the idempotent script runs the copy.
            migrationBuilder.Sql("""
                EXEC(N'
                    UPDATE u SET u.[Phone] = m.[Phone], u.[PhoneVerifiedAt] = m.[VerifiedAt]
                    FROM [dbo].[cent_users] AS u
                    INNER JOIN [dbo].[cent_mobile_identities] AS m WITH (TABLOCKX, HOLDLOCK) ON m.[UserId] = u.[Id];

                    IF EXISTS (
                        SELECT 1 FROM [dbo].[cent_mobile_identities] AS m WHERE NOT EXISTS (
                            SELECT 1 FROM [dbo].[cent_users] AS u
                            WHERE u.[Id] = m.[UserId] AND u.[Phone] = m.[Phone] AND u.[PhoneVerifiedAt] = m.[VerifiedAt]
                        )
                    ) THROW 51003, ''Some verified mobile identities were not copied.'', 1;
                ');
                """);

            migrationBuilder.CreateIndex(
                name: "IX_cent_users_Phone",
                table: "cent_users",
                column: "Phone",
                unique: true,
                filter: "[Phone] IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_cent_users_verified_phone",
                table: "cent_users",
                sql: "([Phone] IS NULL AND [PhoneVerifiedAt] IS NULL) OR ([Phone] IS NOT NULL AND [PhoneVerifiedAt] IS NOT NULL)");

            migrationBuilder.DropTable(
                name: "cent_mobile_identities");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "cent_mobile_identities",
                columns: table => new
                {
                    Phone = table.Column<string>(type: "varchar(13)", unicode: false, maxLength: 13, nullable: false),
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VerifiedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_cent_mobile_identities", x => x.Phone);
                    table.ForeignKey(
                        name: "FK_cent_mobile_identities_cent_users_UserId",
                        column: x => x.UserId,
                        principalTable: "cent_users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_cent_mobile_identities_UserId",
                table: "cent_mobile_identities",
                column: "UserId",
                unique: true);

            migrationBuilder.Sql("""
                EXEC(N'
                    INSERT INTO [dbo].[cent_mobile_identities] ([Phone], [UserId], [VerifiedAt])
                    SELECT [Phone], [Id], [PhoneVerifiedAt] FROM [dbo].[cent_users] WITH (TABLOCKX, HOLDLOCK)
                    WHERE [Phone] IS NOT NULL;
                ');
                """);

            migrationBuilder.DropIndex(name: "IX_cent_users_Phone", table: "cent_users");
            migrationBuilder.DropCheckConstraint(name: "CK_cent_users_verified_phone", table: "cent_users");
            migrationBuilder.DropColumn(name: "Phone", table: "cent_users");
            migrationBuilder.DropColumn(name: "PhoneVerifiedAt", table: "cent_users");
        }
    }
}
