using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Cent.Module.Migrations;

[DbContext(typeof(CentDbContext))]
[Migration("20261203120000_UseBankReferencesForOfficialExams")]
public sealed class UseBankReferencesForOfficialExams : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        EXEC(N'
        IF EXISTS (
            SELECT 1 FROM [dbo].[cent_exam_content_releases]
            WHERE ISJSON([ManifestJson]) <> 1
        )
            THROW 51000, ''Invalid official exam manifest. No release data was changed.'', 1;

        IF EXISTS (
            SELECT 1 FROM [dbo].[cent_exam_content_releases]
            WHERE JSON_QUERY([ManifestJson], ''$.questions'') IS NULL
                OR JSON_QUERY([ManifestJson], ''$.passages'') IS NULL
                OR JSON_QUERY([ManifestJson], ''$.groups'') IS NULL
                OR JSON_QUERY([ManifestJson], ''$.eligibility'') IS NULL
        )
            THROW 51000, ''Incomplete official exam manifest. No release data was changed.'', 1;

        CREATE TABLE [dbo].[cent_exam_release_questions] (
            [ReleaseId] nvarchar(100) NOT NULL,
            [QuestionId] uniqueidentifier NOT NULL,
            [Position] int NOT NULL,
            [RevisionId] nvarchar(max) NOT NULL,
            [GroupRevisionId] nvarchar(max) NULL,
            [PassageRevisionId] nvarchar(max) NULL,
            CONSTRAINT [PK_cent_exam_release_questions] PRIMARY KEY ([ReleaseId], [QuestionId]),
            CONSTRAINT [FK_cent_exam_release_questions_cent_exam_content_releases_ReleaseId]
                FOREIGN KEY ([ReleaseId]) REFERENCES [dbo].[cent_exam_content_releases] ([Id]) ON DELETE CASCADE,
            CONSTRAINT [FK_cent_exam_release_questions_cent_questions_QuestionId]
                FOREIGN KEY ([QuestionId]) REFERENCES [dbo].[cent_questions] ([Id])
        );
        CREATE INDEX [IX_cent_exam_release_questions_QuestionId] ON [dbo].[cent_exam_release_questions] ([QuestionId]);
        CREATE UNIQUE INDEX [IX_cent_exam_release_questions_ReleaseId_Position] ON [dbo].[cent_exam_release_questions] ([ReleaseId], [Position]);

        INSERT INTO [dbo].[cent_exam_release_questions] ([ReleaseId], [QuestionId], [Position], [RevisionId], [GroupRevisionId], [PassageRevisionId])
        SELECT r.[Id], q.[QuestionId], CONVERT(int, item.[key]), q.[RevisionId], q.[GroupRevisionId], q.[PassageRevisionId]
        FROM [dbo].[cent_exam_content_releases] r
        CROSS APPLY OPENJSON(r.[ManifestJson], ''$.questions'') item
        CROSS APPLY OPENJSON(item.[value]) WITH (
            [QuestionId] uniqueidentifier ''$.questionId'',
            [RevisionId] nvarchar(max) ''$.questionRevisionId'',
            [GroupRevisionId] nvarchar(max) ''$.groupRevisionId'',
            [PassageRevisionId] nvarchar(max) ''$.passageRevisionId''
        ) q;

        IF EXISTS (
            SELECT 1 FROM [dbo].[cent_exam_release_questions] r
            JOIN [dbo].[cent_questions] b ON b.[Id] = r.[QuestionId]
            WHERE b.[CorrectAnswer] NOT BETWEEN 0 AND 4
              OR (SELECT COUNT(*) FROM OPENJSON(b.[OptionsJson])) <> 5
        )
            THROW 51000, ''An official bank question has invalid options. No release data was changed.'', 1;

        UPDATE [dbo].[cent_exam_content_releases]
          SET [ManifestJson] = JSON_MODIFY(JSON_MODIFY(JSON_MODIFY(
              [ManifestJson], ''$.questions'', NULL), ''$.examVersionId'', NULL), ''$.syllabusRevisionId'', NULL);
        EXEC sp_rename N''dbo.cent_exam_content_releases.ManifestJson'', N''SelectionJson'', N''COLUMN'';
        ');
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        THROW 51000, 'Official exam bank references cannot be rolled back to historical question copies.', 1;
        """);
}
