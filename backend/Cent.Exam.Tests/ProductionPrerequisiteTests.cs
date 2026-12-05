using Cent.Module;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Text.RegularExpressions;

namespace Cent.Exam.Tests;

public sealed class ProductionPrerequisiteTests
{
    [Fact]
    public void Complete_Cent_SQL_Server_chain_generates_offline_and_matches_current_model()
    {
        using var db = new CentDbContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlServer(
            "Server=offline.invalid;Database=NeverConnect;Integrated Security=true;TrustServerCertificate=true",
            sql => sql.MigrationsHistoryTable("cent_migrations_history")).Options);
        var migrations = db.Database.GetMigrations().ToArray();
        Assert.Equal(19, migrations.Length);
        Assert.Equal("20261205140100_SimulatorPackageAttempts", migrations[^1]);
        Assert.False(db.GetService<IMigrator>().HasPendingModelChanges());
        var script = db.GetService<IMigrator>().GenerateScript(options: MigrationsSqlGenerationOptions.Idempotent);
        foreach (Match table in Regex.Matches(script, @"(?:CREATE TABLE|ALTER TABLE|INSERT INTO|UPDATE|DELETE FROM|DROP TABLE) (?:\[dbo\]\.)?\[([^\]]+)\]"))
            Assert.StartsWith("cent_", table.Groups[1].Value);
        Assert.Equal("[cent_mobile_identities]", Assert.Single(Regex.Matches(script, @"DROP TABLE (\[[^\]]+\])")).Groups[1].Value);
        Assert.Equal("[cent_products]", Assert.Single(Regex.Matches(script, @"DELETE FROM (\[[^\]]+\])")).Groups[1].Value);
        Assert.Contains("CK_cent_product_sale_kind", script);
        Assert.Contains("'$.questionIds'", script);
        Assert.Contains("refs.Total = refs.Linked", script);
        Assert.Contains("NOT EXISTS (SELECT 1 FROM [cent_orders]", script);
        Assert.Contains("[cent_migrations_history]", script);
        Assert.DoesNotContain("[__EFMigrationsHistory]", script);
        Assert.Contains("[cent_subject_offers]", script);
        Assert.Contains("[cent_curriculum_revisions]", script);
        Assert.Contains("[cent_mobile_identities]", script);
        var copy = script.IndexOf("u.[PhoneVerifiedAt] = m.[VerifiedAt]", StringComparison.Ordinal);
        Assert.True(copy >= 0 && copy < script.IndexOf("DROP TABLE [cent_mobile_identities]", StringComparison.Ordinal));
        var rollback = db.GetService<IMigrator>().GenerateScript("20261129060911_MoveCentMobileToUsers", "20261128122335_CentAdminSettings");
        var restore = rollback.IndexOf("INSERT INTO [dbo].[cent_mobile_identities]", StringComparison.Ordinal);
        Assert.True(restore >= 0 && restore < rollback.IndexOf("DROP COLUMN [Phone]", StringComparison.Ordinal));
        Assert.Contains("[cent_admin_settings]", script);
        Assert.Contains("ALTER TABLE [cent_subject_offers] ADD [PlansJson]", script);
        Assert.Contains("ALTER TABLE [cent_recommended_bundles] ADD [ExamVersionIdsJson]", script);
        Assert.Contains("ALTER TABLE [cent_exam_versions] ADD [StorePriceRial]", script);
        Assert.Contains("CREATE TABLE [cent_package_exam_attempts]", script);
        Assert.Contains("ALTER TABLE [cent_subject_access] ALTER COLUMN [ExpiresAt] datetimeoffset NULL", script);
        Assert.Contains("'SUBJECT'", script);
        Assert.Contains("''EXAM_ATTEMPT''", script);
        Assert.DoesNotContain("Lerona", script);
        Assert.DoesNotContain("Flashcards", script);
        // Optional review artifact only; this test never opens a SQL Server connection.
        var output = Environment.GetEnvironmentVariable("CENT_SQL_AUDIT_OUTPUT");
        if (!string.IsNullOrWhiteSpace(output)) File.WriteAllText(output, script);
    }
}
