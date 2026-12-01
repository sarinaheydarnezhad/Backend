using Cent.Module;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Cent.Exam.Tests;

public sealed class PreviewUpgradeTests
{
    [Fact]
    public async Task Legacy_upgrade_preserves_rows_and_references_allows_subjects_and_can_repeat()
    {
        var folder = Path.Combine(Path.GetTempPath(), "cent-preview-upgrade-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, "legacy.db");
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        var legacy = Regex.Replace(db.Database.GenerateCreateScript(), ",\\s*CONSTRAINT \"CK_cent_product_sale_kind\"[^\\r\\n]+", "")
            .Replace("[Kind] IN ('TRAINING', 'SUBJECT')", "[Kind] = 'TRAINING'");
        using (var command = connection.CreateCommand()) {
            command.CommandText = legacy; await command.ExecuteNonQueryAsync();
        }
        var owner = new CentUser { Email = "preserved@example.invalid", NormalizedEmail = "PRESERVED@EXAMPLE.INVALID", GoogleSubject = "preserve-subject", PasswordHash = "preserve-historical-hash" };
        var training = new CentTraining { Title = "Preserved training", Published = true };
        var product = new CentProduct { TrainingId = training.Id, Kind = "TRAINING", Title = "Preserved product", PriceRial = 10000, Active = true };
        var unused = new CentProduct { Kind = "SUBSCRIPTION", Title = "Unused product", PriceRial = 10000, DurationDays = 30, Active = true };
        db.AddRange(owner, training, product, unused); await db.SaveChangesAsync();
        var order = new CentOrder { UserId = owner.Id, ProductId = product.Id, TrainingId = training.Id, Kind = "TRAINING", Status = "PAID", AmountRial = product.PriceRial, RequestId = Guid.NewGuid() };
        var document = new CentDocument { TrainingId = training.Id, Title = "Preserved document", PageCount = 1 };
        db.AddRange(order, document); await db.SaveChangesAsync();
        db.AddRange(new CentEntitlement { UserId = owner.Id, OrderId = order.Id, TrainingId = training.Id, Kind = "TRAINING" },
            new CentNote { UserId = owner.Id, DocumentId = document.Id, Body = "Preserved note", Page = 1 },
            new CentProgress { UserId = owner.Id, DocumentId = document.Id, LastPage = 1, FurthestPage = 1 });
        await db.SaveChangesAsync();
        // Simulate the real legacy preview, without modifying an operator database.
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_notes DROP COLUMN AnchorJson;");
        foreach (var table in new[] { "cent_subject_access", "cent_subject_order_lines", "cent_subject_orders", "cent_subject_quotes", "cent_subject_offers", "cent_recommended_bundles", "cent_practice_content", "cent_curriculum_revisions", "cent_exam_command_receipts", "cent_attempt_sections", "cent_mock_attempts", "cent_exam_versions", "cent_exam_content_releases", "cent_syllabus_revisions" })
        {
            var sql = $"DROP TABLE \"{table}\";"; // Fixed disposable-fixture table list above.
            await db.Database.ExecuteSqlRawAsync(sql);
        }
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE cent_products ADD COLUMN LocalMetadata TEXT NULL; UPDATE cent_products SET LocalMetadata='preserve-extra-column'; CREATE INDEX local_product_title ON cent_products(Title);");
        await CurriculumUpgrade.Apply(db, path);
        var backupPath = Assert.Single(Directory.GetFiles(folder, "*.bak"));
        var backupBytes = await File.ReadAllBytesAsync(backupPath);
        using (var backup = new SqliteConnection($"Data Source={backupPath};Mode=ReadOnly;Pooling=False")) {
            await backup.OpenAsync();
            using var command = backup.CreateCommand(); command.CommandText = "PRAGMA integrity_check";
            Assert.Equal("ok", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT COUNT(*) FROM cent_users"; Assert.Equal(1L, await command.ExecuteScalarAsync());
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='cent_subject_offers'"; Assert.Equal(0L, await command.ExecuteScalarAsync());
        }
        db.ChangeTracker.Clear();
        Assert.Equal("preserve-subject", (await db.Users.SingleAsync()).GoogleSubject);
        Assert.Equal("preserve-historical-hash", (await db.Users.SingleAsync()).PasswordHash);
        Assert.Equal(order.Id, (await db.Orders.SingleAsync()).Id);
        Assert.Equal(order.Id, (await db.Entitlements.SingleAsync()).OrderId);
        var historicalProduct = await db.Products.SingleAsync();
        Assert.Equal(product.Id, historicalProduct.Id);
        Assert.False(historicalProduct.Active);
        Assert.Equal("Preserved note", (await db.Notes.SingleAsync()).Body);
        Assert.Equal(1, (await db.Progress.SingleAsync()).FurthestPage);
        using (var command = connection.CreateCommand()) {
            command.CommandText = "SELECT LocalMetadata FROM cent_products"; Assert.Equal("preserve-extra-column", await command.ExecuteScalarAsync());
            command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE name='local_product_title'"; Assert.Equal(1L, await command.ExecuteScalarAsync());
            command.CommandText = "PRAGMA foreign_keys"; Assert.Equal(1L, await command.ExecuteScalarAsync());
        }
        db.Products.Add(new CentProduct { Kind = "SUBJECT", Title = "Subject product", TrainingId = training.Id, PriceRial = 4_900_000, Active = true });
        await db.SaveChangesAsync();
        var blueprint = await db.ExamVersions.FirstAsync();
        blueprint.Status = "ARCHIVED"; await db.SaveChangesAsync();
        await CurriculumUpgrade.Apply(db, path);
        Assert.Equal(2, Directory.GetFiles(folder, "*.bak").Length);
        Assert.Equal(backupBytes, await File.ReadAllBytesAsync(backupPath));
        db.ChangeTracker.Clear(); Assert.Equal("ARCHIVED", (await db.ExamVersions.FindAsync(blueprint.Id))!.Status);
        Assert.Equal(2, await db.Products.CountAsync());
        Assert.Empty(await db.Set<CentSubjectOffer>().ToListAsync()); // Never approve offers as part of a schema upgrade.
        using (var command = connection.CreateCommand()) {
            command.CommandText = "PRAGMA foreign_key_check"; using var reader = await command.ExecuteReaderAsync(); Assert.False(await reader.ReadAsync());
        }
    }

    [Fact]
    public async Task Store_upgrade_preserves_existing_course_access_and_allows_no_expiry()
    {
        var path = Path.Combine(Path.GetTempPath(), "cent-store-upgrade-" + Guid.NewGuid().ToString("N") + ".db");
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False");
        await connection.OpenAsync();
        using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        var schema = db.Database.GenerateCreateScript();
        var start = schema.IndexOf("CREATE TABLE \"cent_subject_access\"", StringComparison.Ordinal);
        var end = schema.IndexOf(';', start);
        var accessSchema = schema[start..end].Replace("\"ExpiresAt\" INTEGER NULL", "\"ExpiresAt\" INTEGER NOT NULL", StringComparison.Ordinal)
            .Replace("[ExpiresAt] IS NULL OR [ExpiresAt] > [StartsAt]", "[ExpiresAt] > [StartsAt]", StringComparison.Ordinal);
        Assert.Contains("\"ExpiresAt\" INTEGER NOT NULL", accessSchema);
        using (var command = connection.CreateCommand()) {
            command.CommandText = schema[..start] + accessSchema + schema[end..] +
                "ALTER TABLE cent_subject_offers DROP COLUMN PlansJson; ALTER TABLE cent_recommended_bundles DROP COLUMN PlansJson;";
            await command.ExecuteNonQueryAsync();
        }

        var owner = new CentUser { Email = "store-upgrade@example.invalid", NormalizedEmail = "STORE-UPGRADE@EXAMPLE.INVALID" };
        var training = new CentTraining { Title = "Course" };
        var course = new CentCourse { Code = "biology", Title = "Biology", TrainingId = training.Id };
        var product = new CentProduct { Kind = "SUBJECT", TrainingId = training.Id, Title = "Course", PriceRial = 100 };
        var order = new CentOrder { UserId = owner.Id, ProductId = product.Id, RequestId = Guid.NewGuid(), Kind = "SUBJECT_ORDER", AmountRial = 100 };
        var entitlement = new CentEntitlement { UserId = owner.Id, OrderId = order.Id, Kind = "SUBJECT_ORDER" };
        var starts = DateTimeOffset.UtcNow.AddMonths(-1);
        var grant = new CentSubjectAccess { UserId = owner.Id, OrderId = order.Id, EntitlementId = entitlement.Id,
            SubjectId = course.Code, ContentReleaseId = "stored-release", StartsAt = starts, ExpiresAt = starts.AddMonths(12) };
        db.AddRange(owner, training, course, product, order, entitlement, grant);
        await db.SaveChangesAsync();

        await CurriculumUpgrade.Apply(db, path);
        db.ChangeTracker.Clear();
        var preserved = await db.Set<CentSubjectAccess>().SingleAsync();
        Assert.Equal(grant.Id, preserved.Id);
        Assert.Equal(grant.ExpiresAt, preserved.ExpiresAt);
        db.Add(new CentSubjectOffer { SubjectId = course.Code, ProductId = product.Id, ContentReleaseId = grant.ContentReleaseId, PlansJson = "[]" });
        preserved.ExpiresAt = null;
        await db.SaveChangesAsync();
        Assert.True(await new CentAccess(db).HasSubject(owner.Id, course.Code, default));
        Assert.Equal("[]", (await db.Set<CentSubjectOffer>().AsNoTracking().SingleAsync()).PlansJson);
    }

    [Fact]
    public async Task Unrecognized_constraint_rolls_back_and_keeps_verified_backup()
    {
        var path = Path.Combine(Path.GetTempPath(), "cent-preview-unknown-" + Guid.NewGuid().ToString("N") + ".db");
        await using var connection = new SqliteConnection($"Data Source={path};Pooling=False"); await connection.OpenAsync();
        using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE cent_documents(Id TEXT); CREATE TABLE cent_questions(Id TEXT); CREATE TABLE cent_attempts(Id TEXT); CREATE TABLE cent_products(Id TEXT, Kind TEXT CHECK(Kind='CUSTOM'));");
        await Assert.ThrowsAsync<InvalidOperationException>(() => CurriculumUpgrade.Apply(db, path));
        using var command = connection.CreateCommand(); command.CommandText = "SELECT COUNT(*) FROM pragma_table_info('cent_documents')";
        Assert.Equal(1L, await command.ExecuteScalarAsync());
        command.CommandText = "PRAGMA foreign_keys"; Assert.Equal(1L, await command.ExecuteScalarAsync());
        Assert.Single(Directory.GetFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".before-*.bak"));
    }
}
