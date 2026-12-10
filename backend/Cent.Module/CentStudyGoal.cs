using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

// Weekdays follow the Persian calendar: Saturday=0 through Friday=6.
public sealed record CentStudyGoalInput(int DailyPages, int[]? StudyDays, DateOnly? ExamDate);

public static class CentStudyGoal
{
    public static void MapCentStudyGoal(this RouteGroupBuilder group)
    {
        var goal = group.MapGroup("/me/study-goal").RequireAuthorization("CentUser");
        goal.MapGet("", async (ClaimsPrincipal principal, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Read(db, principal.UserId(), ct)));
        goal.MapPut("", async (CentStudyGoalInput input, ClaimsPrincipal principal, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Save(db, principal.UserId(), input, ct)));
    }

    public static async Task<CentStudyGoalInput> Read(CentDbContext db, Guid userId, CancellationToken ct)
    {
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => new { u.StudyGoalJson }).SingleOrDefaultAsync(ct);
        CentModule.Check(user is not null, "حساب کاربری پیدا نشد.", 404);
        return user!.StudyGoalJson is { } json ? JsonSerializer.Deserialize<CentStudyGoalInput>(json)!
            : new(10, [0, 1, 2, 3, 4, 5], null);
    }

    public static async Task<CentStudyGoalInput> Save(CentDbContext db, Guid userId, CentStudyGoalInput input, CancellationToken ct)
    {
        CentModule.Check(input.DailyPages is >= 1 and <= 60, "هدف روزانه باید بین ۱ و ۶۰ صفحه باشد.");
        CentModule.Check(input.StudyDays is { Length: >= 1 and <= 7 } && input.StudyDays.All(day => day is >= 0 and <= 6) &&
            input.StudyDays.Distinct().Count() == input.StudyDays.Length, "حداقل یک روز مطالعه معتبر انتخاب کنید.");
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeBySystemTimeZoneId(DateTimeOffset.UtcNow, "Asia/Tehran").DateTime);
        CentModule.Check(input.ExamDate is null || input.ExamDate >= today && input.ExamDate <= today.AddDays(730),
            "زمان آزمون باید در بازهٔ امروز تا دو سال آینده باشد.");
        var normalized = input with { StudyDays = input.StudyDays!.Order().ToArray() };
        var json = JsonSerializer.Serialize(normalized);
        var updated = await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(setters => setters.SetProperty(u => u.StudyGoalJson, json), ct);
        CentModule.Check(updated == 1, "حساب کاربری پیدا نشد.", 404);
        return normalized;
    }
}
