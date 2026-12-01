using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Cent.Module;
using Cent.Module.Migrations;
using System.Text.RegularExpressions;

// Explicit, additive development-only upgrade. SQL Server uses the reviewed EF migration.
internal static class CurriculumUpgrade
{
    public static async Task Apply(CentDbContext db, string databasePath)
    {
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var backupPath = await PreviewBackup.Create(connection, databasePath, "curriculum");
        // SQLite cannot ALTER a CHECK constraint. Disable FK enforcement outside the
        // transaction for the product-table copy, then validate every FK before commit.
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=OFF;");
        try {
            await using var transaction = await db.Database.BeginTransactionAsync();
            var additions = new Dictionary<string, string[]> {
                ["cent_notes"] = ["AnchorJson TEXT NULL"],
                ["cent_documents"] = ["SourceId TEXT NULL"],
                ["cent_questions"] = ["TopicId TEXT NULL", "SourceSectionId TEXT NULL", "SourceExerciseId TEXT NULL", "ImportKey TEXT NULL", "Origin TEXT NOT NULL DEFAULT 'manual'", "FigureSvg TEXT NULL"],
                ["cent_attempts"] = ["CourseCodesJson TEXT NOT NULL DEFAULT '[]'", "AssessmentMode TEXT NOT NULL DEFAULT 'overview'", "DurationMinutes INTEGER NOT NULL DEFAULT 60"],
                ["cent_subject_offers"] = ["PlansJson TEXT NULL"],
                ["cent_recommended_bundles"] = ["PlansJson TEXT NULL"]
            };
            foreach (var (table, columns) in additions) {
                var present = new HashSet<string>();
                using (var command = connection.CreateCommand()) {
                    command.Transaction = (SqliteTransaction)transaction.GetDbTransaction();
                    command.CommandText = $"PRAGMA table_info(\"{table}\")";
                    using var reader = await command.ExecuteReaderAsync();
                    while (await reader.ReadAsync()) present.Add(reader.GetString(1));
                }
                // Missing tables are created by the complete provider script below.
                if (present.Count == 0) continue;
                foreach (var column in columns)
                    if (!present.Contains(column.Split(' ')[0])) {
                        // Identifiers and definitions come exclusively from the fixed dictionary above.
                        var sql = $"ALTER TABLE \"{table}\" ADD COLUMN {column}";
                        await db.Database.ExecuteSqlRawAsync(sql);
                    }
            }
            await UpgradeTable(db, connection, "cent_products", sql => sql.Contains("'SUBJECT'", StringComparison.Ordinal) ? sql :
                sql.Replace("[Kind] = 'TRAINING'", "[Kind] IN ('TRAINING', 'SUBJECT')", StringComparison.Ordinal), "'SUBJECT'");
            await UpgradeTable(db, connection, "cent_products", sql => sql.Replace("([Kind] IN ('TRAINING', 'SUBJECT') AND [TrainingId] IS NOT NULL AND [DurationDays] IS NULL) OR ([Kind] = 'SUBSCRIPTION' AND [TrainingId] IS NULL AND [DurationDays] BETWEEN 1 AND 366)", "([Kind] IN ('TRAINING', 'SUBJECT') AND [TrainingId] IS NOT NULL AND [DurationDays] IS NULL) OR ([Kind] = 'SUBSCRIPTION' AND [TrainingId] IS NULL AND [DurationDays] BETWEEN 1 AND 366) OR ([Kind] = 'EXAM_ATTEMPT' AND [TrainingId] IS NULL AND [DurationDays] IS NULL)", StringComparison.Ordinal), "'EXAM_ATTEMPT'");
            await UpgradeTable(db, connection, "cent_subject_access", sql => sql
                .Replace("\"ExpiresAt\" INTEGER NOT NULL", "\"ExpiresAt\" INTEGER NULL", StringComparison.Ordinal)
                .Replace("CHECK ([ExpiresAt] > [StartsAt])", "CHECK ([ExpiresAt] IS NULL OR [ExpiresAt] > [StartsAt])", StringComparison.Ordinal),
                "[ExpiresAt] IS NULL OR");
            var script = db.Database.GenerateCreateScript().Replace("CREATE TABLE ", "CREATE TABLE IF NOT EXISTS ")
                .Replace("CREATE UNIQUE INDEX ", "CREATE UNIQUE INDEX IF NOT EXISTS ").Replace("CREATE INDEX ", "CREATE INDEX IF NOT EXISTS ")
                // Keep existing blueprint identities, publication and administrator choices.
                .Replace("INSERT INTO ", "INSERT OR IGNORE INTO ");
            // Seeded exam definitions contain JSON braces. Execute the provider script
            // directly; EF's composite SQL formatter interprets those braces as parameters.
            using (var command = connection.CreateCommand()) {
                command.Transaction = (SqliteTransaction)transaction.GetDbTransaction();
                command.CommandText = script;
                await command.ExecuteNonQueryAsync();
            }
            await db.Database.ExecuteSqlRawAsync(RetireStandaloneProducts.RetireSql);
            await UpgradeTable(db, connection, "cent_products", sql => {
                var definition = sql.TrimEnd(';', ' ', '\r', '\n');
                return definition.Insert(definition.Length - 1,
                    ", CONSTRAINT CK_cent_product_sale_kind CHECK ([Active] = 0 OR [Kind] IN ('SUBJECT', 'EXAM_ATTEMPT'))");
            }, "CK_cent_product_sale_kind");
            using (var command = connection.CreateCommand()) {
                command.Transaction = (SqliteTransaction)transaction.GetDbTransaction();
                command.CommandText = "PRAGMA foreign_key_check";
                using var reader = await command.ExecuteReaderAsync();
                if (await reader.ReadAsync()) throw new InvalidOperationException("Preview upgrade would violate foreign keys; rolled back.");
            }
            await transaction.CommitAsync();
        } finally {
            await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys=ON;");
        }
        Console.WriteLine("Preview curriculum upgrade complete. Backup: " + backupPath);
    }

    private static async Task UpgradeTable(CentDbContext db, SqliteConnection connection, string table, Func<string, string> update, string marker)
    {
        using var command = connection.CreateCommand();
        command.Transaction = (SqliteTransaction)db.Database.CurrentTransaction!.GetDbTransaction();
        // Only fixed table names from Apply are used here.
        command.CommandText = $"SELECT sql FROM sqlite_master WHERE type='table' AND name='{table}'";
        var original = (string?)await command.ExecuteScalarAsync();
        if (original is null || original.Contains(marker, StringComparison.Ordinal)) return;
        var widened = update(original);
        if (!widened.Contains(marker, StringComparison.Ordinal) || (table == "cent_subject_access" && !widened.Contains("\"ExpiresAt\" INTEGER NULL", StringComparison.Ordinal)))
            throw new InvalidOperationException($"Unrecognized preview {table} constraint; no data changed.");
        var create = Regex.Replace(widened, $"^CREATE TABLE (?:\"{table}\"|{table})", $"CREATE TABLE \"{table}_upgrade\"");
        if (create == widened) throw new InvalidOperationException($"Unrecognized preview {table} table definition.");
        var objects = new List<string>();
        command.CommandText = $"SELECT sql FROM sqlite_master WHERE tbl_name='{table}' AND type IN ('index','trigger') AND sql IS NOT NULL";
        using (var reader = await command.ExecuteReaderAsync())
            while (await reader.ReadAsync()) objects.Add(reader.GetString(0));
        // SELECT * also preserves extra local columns. Both directions and row count
        // are checked before replacing the old table, in the same transaction.
        await db.Database.ExecuteSqlRawAsync(create);
        command.CommandText = $"INSERT INTO {table}_upgrade SELECT * FROM {table};";
        await command.ExecuteNonQueryAsync();
        command.CommandText = $"""
            SELECT (SELECT COUNT(*) FROM {table}) = (SELECT COUNT(*) FROM {table}_upgrade)
            AND NOT EXISTS (SELECT * FROM {table} EXCEPT SELECT * FROM {table}_upgrade)
            AND NOT EXISTS (SELECT * FROM {table}_upgrade EXCEPT SELECT * FROM {table});
            """;
        if (Convert.ToInt64(await command.ExecuteScalarAsync()) != 1)
            throw new InvalidOperationException($"{table} copy verification failed; no data changed.");
        command.CommandText = $"DROP TABLE {table}; ALTER TABLE {table}_upgrade RENAME TO {table};";
        await command.ExecuteNonQueryAsync();
        foreach (var sql in objects) await db.Database.ExecuteSqlRawAsync(sql);
    }
}
