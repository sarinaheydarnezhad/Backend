BEGIN TRANSACTION;
ALTER TABLE [cent_questions] ADD [ChapterId] uniqueidentifier NULL;

DECLARE @var nvarchar(max);
SELECT @var = QUOTENAME([d].[name])
FROM [sys].[default_constraints] [d]
INNER JOIN [sys].[columns] [c] ON [d].[parent_column_id] = [c].[column_id] AND [d].[parent_object_id] = [c].[object_id]
WHERE ([d].[parent_object_id] = OBJECT_ID(N'[cent_attempts]') AND [c].[name] = N'AssessmentMode');
IF @var IS NOT NULL EXEC(N'ALTER TABLE [cent_attempts] DROP CONSTRAINT ' + @var + ';');
ALTER TABLE [cent_attempts] ALTER COLUMN [AssessmentMode] nvarchar(64) NOT NULL;
ALTER TABLE [cent_attempts] ADD DEFAULT N'overview' FOR [AssessmentMode];

CREATE INDEX [IX_cent_questions_ChapterId] ON [cent_questions] ([ChapterId]);

ALTER TABLE [cent_questions] ADD CONSTRAINT [FK_cent_questions_cent_chapters_ChapterId] FOREIGN KEY ([ChapterId]) REFERENCES [cent_chapters] ([Id]);

INSERT INTO [cent_migrations_history] ([MigrationId], [ProductVersion])
VALUES (N'20261210084707_PracticeChapterLinks', N'10.0.11');

COMMIT;
GO

