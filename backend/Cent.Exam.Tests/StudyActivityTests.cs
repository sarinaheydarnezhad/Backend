using Cent.Module;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Cent.Exam.Tests;

public sealed class StudyActivityTests
{
    [Fact]
    public void Streak_uses_Tehran_days_deduplicates_and_preserves_yesterday_until_midnight()
    {
        var now = DateTimeOffset.Parse("2026-12-10T12:00:00Z");
        var dates = new[] { now, now.AddHours(-1), now.AddDays(-1), now.AddDays(-2), now.AddDays(-4), now.AddDays(1) };
        Assert.Equal(new CentStudyActivitySummary(3, true), CentStudyActivity.Summarize(dates, now));
        Assert.Equal(new CentStudyActivitySummary(2, false), CentStudyActivity.Summarize(dates.Skip(2), now));
        Assert.Equal(new CentStudyActivitySummary(0, false), CentStudyActivity.Summarize([now.AddDays(-2)], now));
        Assert.Equal(new CentStudyActivitySummary(0, false), CentStudyActivity.Summarize([], now));
        // 21:00 UTC is already the following calendar day in Tehran.
        var midnight = DateTimeOffset.Parse("2026-12-10T21:00:00Z");
        Assert.Equal(new CentStudyActivitySummary(2, true), CentStudyActivity.Summarize([midnight, midnight.AddHours(-2)], midnight));
    }

    [Fact]
    public async Task Study_history_is_account_scoped_and_excludes_other_audit_actions()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var user = Guid.NewGuid(); var now = DateTimeOffset.Parse("2026-12-10T12:00:00Z");
        db.Audit.AddRange(
            new CentAuditEvent { ActorId = user, Action = "READER_DOCUMENT_OPEN", CreatedAt = now.AddDays(-1) },
            new CentAuditEvent { ActorId = user, Action = "LOGIN", CreatedAt = now },
            new CentAuditEvent { ActorId = Guid.NewGuid(), Action = "READER_DOCUMENT_OPEN", CreatedAt = now });
        await db.SaveChangesAsync();
        Assert.Equal(new CentStudyActivitySummary(1, false), await CentStudyActivity.Read(db, user, now, default));
        Assert.Equal(new CentStudyActivitySummary(0, false), await CentStudyActivity.Read(db, Guid.NewGuid(), now, default));
    }
}
