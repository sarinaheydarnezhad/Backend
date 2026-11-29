using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

// Explicit, backed-up, development-only upgrade. Production uses CentDbContext migrations.
internal static class SmsAuthUpgrade
{
    public static Task<List<string>> UserColumns(PreviewDb db) =>
        db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM pragma_table_info('cent_users')").ToListAsync();

    public static async Task Apply(PreviewDb db, string databasePath)
    {
        await db.Database.OpenConnectionAsync();
        var connection = (SqliteConnection)db.Database.GetDbConnection();
        var backupPath = databasePath + ".before-sms-auth-" + Guid.NewGuid().ToString("N") + ".bak";
        using (var backup = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = backupPath }.ToString())) {
            backup.Open(); connection.BackupDatabase(backup);
        }
        await using var tx = await db.Database.BeginTransactionAsync();
        var hasTable = false; var hasLink = false;
        using (var command = connection.CreateCommand()) {
            command.Transaction = (SqliteTransaction)tx.GetDbTransaction();
            command.CommandText = "PRAGMA table_info(cent_google_attempts)";
            using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { hasTable = true; if (reader.GetString(1) == "LinkUserId") hasLink = true; }
        }
        if (!hasTable) throw new InvalidOperationException("Run the existing --upgrade-google-auth true upgrade before the SMS upgrade.");
        if (!hasLink) await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_google_attempts ADD COLUMN LinkUserId TEXT NULL;");

        var columns = await UserColumns(db);
        if (!columns.Contains("Phone")) await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_users ADD COLUMN Phone TEXT NULL;");
        if (!columns.Contains("PhoneVerifiedAt")) await db.Database.ExecuteSqlRawAsync("""
            ALTER TABLE cent_users ADD COLUMN PhoneVerifiedAt INTEGER NULL
                CHECK ((Phone IS NULL AND PhoneVerifiedAt IS NULL) OR (Phone IS NOT NULL AND PhoneVerifiedAt IS NOT NULL));
            """);
        var legacy = await db.Database.SqlQueryRaw<int>("SELECT COUNT(*) AS Value FROM sqlite_schema WHERE type = 'table' AND name = 'cent_mobile_identities'").SingleAsync();
        if (legacy != 0) {
            await db.Database.ExecuteSqlRawAsync("""
                UPDATE cent_users SET (Phone, PhoneVerifiedAt) = (
                    SELECT Phone, VerifiedAt FROM cent_mobile_identities WHERE UserId = cent_users.Id
                ) WHERE Id IN (SELECT UserId FROM cent_mobile_identities);
                """);
            var missing = await db.Database.SqlQueryRaw<int>("""
                SELECT COUNT(*) AS Value FROM cent_mobile_identities AS m WHERE NOT EXISTS (
                    SELECT 1 FROM cent_users AS u WHERE u.Id = m.UserId AND u.Phone = m.Phone AND u.PhoneVerifiedAt = m.VerifiedAt
                )
                """).SingleAsync();
            if (missing != 0) throw new InvalidOperationException("Some verified mobile identities were not copied. The preview upgrade was rolled back.");
            await db.Database.ExecuteSqlRawAsync("DROP TABLE cent_mobile_identities;");
        }
        await db.Database.ExecuteSqlRawAsync("""
            CREATE UNIQUE INDEX IF NOT EXISTS IX_cent_users_Phone ON cent_users(Phone) WHERE Phone IS NOT NULL;
            CREATE TABLE IF NOT EXISTS cent_sms_budgets (
                Key TEXT NOT NULL PRIMARY KEY, ResetAt INTEGER NOT NULL, NextAt INTEGER NOT NULL, Count INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_cent_sms_budgets_ResetAt ON cent_sms_budgets(ResetAt);
            CREATE TABLE IF NOT EXISTS cent_sms_challenges (
                IdHash TEXT NOT NULL PRIMARY KEY, Phone TEXT NOT NULL, Verifier TEXT NOT NULL, LinkUserId TEXT NULL,
                ExpiresAt INTEGER NOT NULL, ResendAt INTEGER NOT NULL, Attempts INTEGER NOT NULL,
                Delivered INTEGER NOT NULL, Consumed INTEGER NOT NULL);
            CREATE INDEX IF NOT EXISTS IX_cent_sms_challenges_Phone ON cent_sms_challenges(Phone);
            CREATE INDEX IF NOT EXISTS IX_cent_sms_challenges_ExpiresAt ON cent_sms_challenges(ExpiresAt);
            """);
        await tx.CommitAsync();
        Console.WriteLine("Preview SMS authentication schema upgrade complete. Backup: " + backupPath);
    }
}
