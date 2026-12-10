BEGIN TRANSACTION;
IF NOT EXISTS (
    SELECT * FROM [cent_migrations_history]
    WHERE [MigrationId] = N'20261210133635_ProfileStudyGoals'
)
BEGIN
    ALTER TABLE [cent_users] ADD [StudyGoalJson] nvarchar(512) NULL;
END;

IF NOT EXISTS (
    SELECT * FROM [cent_migrations_history]
    WHERE [MigrationId] = N'20261210133635_ProfileStudyGoals'
)
BEGIN
    INSERT INTO [cent_migrations_history] ([MigrationId], [ProductVersion])
    VALUES (N'20261210133635_ProfileStudyGoals', N'10.0.11');
END;

COMMIT;
GO

