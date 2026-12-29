using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Flashcards.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class LeronaCollections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LearningAlgorithm",
                table: "Users",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "leitner");

            migrationBuilder.AddColumn<Guid>(
                name: "CollectionId",
                table: "Decks",
                type: "uniqueidentifier",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequiresPlus",
                table: "Decks",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "Decks",
                type: "int",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "Article",
                table: "Cards",
                type: "nvarchar(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Plural",
                table: "Cards",
                type: "nvarchar(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "Collections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ParentId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    Title = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    CollectionType = table.Column<string>(type: "nvarchar(8)", maxLength: 8, nullable: false),
                    Language = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    SortOrder = table.Column<int>(type: "int", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Collections", x => x.Id);
                    table.CheckConstraint("CK_Collections_Parent", "[Id] <> [ParentId]");
                    table.CheckConstraint("CK_Collections_Type", "[CollectionType] IN ('Book','Topic')");
                    table.ForeignKey(
                        name: "FK_Collections_Collections_ParentId",
                        column: x => x.ParentId,
                        principalTable: "Collections",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateTable(
                name: "UserDecks",
                columns: table => new
                {
                    UserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    DeckId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    IsActive = table.Column<bool>(type: "bit", nullable: false),
                    DeletedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    CreatedAtUtc = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserDecks", x => new { x.UserId, x.DeckId });
                    table.ForeignKey(
                        name: "FK_UserDecks_Decks_DeckId",
                        column: x => x.DeckId,
                        principalTable: "Decks",
                        principalColumn: "Id");
                    table.ForeignKey(
                        name: "FK_UserDecks_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id");
                });

            migrationBuilder.CreateIndex(
                name: "IX_Decks_CollectionId_SortOrder",
                table: "Decks",
                columns: new[] { "CollectionId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_Collections_ParentId_SortOrder",
                table: "Collections",
                columns: new[] { "ParentId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_UserDecks_DeckId",
                table: "UserDecks",
                column: "DeckId");

            migrationBuilder.AddForeignKey(
                name: "FK_Decks_Collections_CollectionId",
                table: "Decks",
                column: "CollectionId",
                principalTable: "Collections",
                principalColumn: "Id");
            migrationBuilder.Sql("""
                INSERT INTO UserDecks (UserId, DeckId, IsActive, DeletedAtUtc, CreatedAtUtc)
                SELECT UserId, Id, CASE WHEN ArchivedAtUtc IS NULL THEN 1 ELSE 0 END, ArchivedAtUtc, CreatedAtUtc
                FROM Decks WHERE CollectionId IS NULL
                """);
            migrationBuilder.Sql("""
                EXEC(N'CREATE TRIGGER TR_Collections_Hierarchy ON Collections AFTER INSERT, UPDATE AS
                BEGIN
                    SET NOCOUNT ON;
                    IF EXISTS (
                        SELECT 1 FROM Collections child JOIN Collections parent ON child.ParentId = parent.Id
                        WHERE child.CollectionType <> parent.CollectionType OR child.Language <> parent.Language
                    ) THROW 51000, ''Collection type and language must match the parent.'', 1;
                    DECLARE @cycle int;
                    WITH ancestry AS (
                        SELECT Id AS origin, ParentId FROM inserted WHERE ParentId IS NOT NULL
                        UNION ALL
                        SELECT a.origin, p.ParentId FROM ancestry a JOIN Collections p ON p.Id = a.ParentId
                        WHERE a.origin <> a.ParentId AND p.ParentId IS NOT NULL
                    )
                    SELECT @cycle = COUNT(*) FROM ancestry WHERE origin = ParentId OPTION (MAXRECURSION 32767);
                    IF @cycle > 0 THROW 51001, ''Circular collection hierarchy.'', 1;
                END');
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS TR_Collections_Hierarchy;");
            migrationBuilder.DropForeignKey(
                name: "FK_Decks_Collections_CollectionId",
                table: "Decks");

            migrationBuilder.DropTable(
                name: "Collections");

            migrationBuilder.DropTable(
                name: "UserDecks");

            migrationBuilder.DropIndex(
                name: "IX_Decks_CollectionId_SortOrder",
                table: "Decks");

            migrationBuilder.DropColumn(
                name: "LearningAlgorithm",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "CollectionId",
                table: "Decks");

            migrationBuilder.DropColumn(
                name: "RequiresPlus",
                table: "Decks");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "Decks");

            migrationBuilder.DropColumn(
                name: "Article",
                table: "Cards");

            migrationBuilder.DropColumn(
                name: "Plural",
                table: "Cards");
        }
    }
}
