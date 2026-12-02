using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261202140000_StoreOriginalLessonBytes")]
public sealed class StoreOriginalLessonBytes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        IF OBJECT_ID(N'dbo.cent_document_originals', N'U') IS NULL
            CREATE TABLE [dbo].[cent_document_originals] (
                [DocumentId] uniqueidentifier NOT NULL,
                [Bytes] varbinary(max) NOT NULL,
                CONSTRAINT [PK_cent_document_originals] PRIMARY KEY ([DocumentId]),
                CONSTRAINT [FK_cent_document_originals_cent_documents_DocumentId]
                    FOREIGN KEY ([DocumentId]) REFERENCES [dbo].[cent_documents] ([Id]) ON DELETE CASCADE
            );

        EXEC(N'IF EXISTS (
            SELECT 1 FROM [dbo].[cent_documents] d
            LEFT JOIN [dbo].[cent_document_originals] o ON o.[DocumentId] = d.[Id]
            WHERE (d.[OriginalFileHash] IS NOT NULL OR d.[OriginalFileName] IS NOT NULL)
              AND (o.[DocumentId] IS NULL OR d.[OriginalFileHash] IS NULL OR d.[OriginalFileName] IS NULL
                   OR d.[OriginalFileHash] <> LOWER(CONVERT(varchar(64), HASHBYTES(''SHA2_256'', o.[Bytes]), 2)))
        ) THROW 51000, ''Backfill and verify filesystem lesson originals before applying this migration.'', 1;');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        IF EXISTS (SELECT 1 FROM [dbo].[cent_document_originals])
            THROW 51001, 'Cannot remove SQL lesson storage while it contains originals.', 1;
        DROP TABLE [dbo].[cent_document_originals];
        """);
}
