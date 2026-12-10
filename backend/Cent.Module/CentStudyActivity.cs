using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed record CentStudyActivitySummary(int StreakDays, bool StudiedToday);

public static class CentStudyActivity
{
    public static void MapCentStudyActivity(this RouteGroupBuilder group) =>
        group.MapGet("/me/study-activity", async (ClaimsPrincipal principal, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Read(db, principal.UserId(), DateTimeOffset.UtcNow, ct))).RequireAuthorization("CentUser");

    public static async Task<CentStudyActivitySummary> Read(CentDbContext db, Guid userId, DateTimeOffset now, CancellationToken ct)
    {
        // Existing reader-open audit records preserve study days across documents and devices.
        var dates = await db.Audit.AsNoTracking().Where(a => a.ActorId == userId && a.Action == "READER_DOCUMENT_OPEN")
            .Select(a => a.CreatedAt).ToListAsync(ct);
        // Saved progress is additional evidence, including readers predating the audit event.
        dates.AddRange(await db.Progress.AsNoTracking().Where(p => p.UserId == userId).Select(p => p.UpdatedAt).ToListAsync(ct));
        return Summarize(dates, now);
    }

    public static CentStudyActivitySummary Summarize(IEnumerable<DateTimeOffset> timestamps, DateTimeOffset now)
    {
        static DateOnly Day(DateTimeOffset value) => DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(value, "Asia/Tehran").DateTime);
        var today = Day(now);
        var days = timestamps.Where(t => t <= now).Select(Day).ToHashSet();
        var studiedToday = days.Contains(today);
        // Yesterday's streak remains available until the learner has had today's chance to study.
        var cursor = studiedToday ? today : today.AddDays(-1);
        var streak = 0;
        while (days.Contains(cursor)) { streak++; cursor = cursor.AddDays(-1); }
        return new(streak, studiedToday);
    }
}
