using System.Data;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Cent.Module.Exams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

// Anonymous work has no user/account row. Only a verified session can claim it.
public sealed class CentDiagnosticGuest
{
    public string TokenHash { get; set; } = "";
    public Guid Id { get; set; } = Guid.NewGuid();
    public string VersionId { get; set; } = "";
    public string CoursesJson { get; set; } = "[]";
    public string QuestionsJson { get; set; } = "[]";
    public string? AnswersJson { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset Deadline { get; set; }
    public DateTimeOffset ExpiresAt { get; set; }
    public DateTimeOffset? SubmittedAt { get; set; }
    public Guid? ClaimedBy { get; set; }
}

public static class CentDiagnosticJourney
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public sealed record StartInput(string VersionId, string[] Courses);
    public sealed record SubmitInput(Dictionary<Guid, int?> Answers);

    private static Task<bool> HasPrevious(CentDbContext db, Guid owner, CancellationToken ct, Guid? except = null) =>
        db.Attempts.AnyAsync(a => a.UserId == owner && a.Kind == "diagnostic" && a.SubmittedAt != null && a.Id != except, ct);

    public static void Configure(ModelBuilder b) => b.Entity<CentDiagnosticGuest>(e => {
        e.ToTable("cent_diagnostic_guests"); e.HasKey(x => x.TokenHash);
        e.Property(x => x.TokenHash).HasMaxLength(64);
        e.Property(x => x.VersionId).HasMaxLength(120);
        e.HasIndex(x => x.Id).IsUnique(); e.HasIndex(x => x.ExpiresAt);
    });

    private static string Token(HttpContext http)
    {
        var value = http.Request.Headers["X-Diagnostic-Token"].ToString();
        CentModule.Check(Regex.IsMatch(value, "\\A[0-9a-f]{64}\\z"), "شناسه آزمون معتبر نیست.");
        return CentModule.Hash(value);
    }

    private static string Device(HttpContext http)
    {
        var value = http.Request.Headers["X-Diagnostic-Device"].ToString();
        CentModule.Check(Regex.IsMatch(value, "\\A[0-9a-f]{64}\\z"), "شناسه دستگاه معتبر نیست.");
        return value;
    }

    private static async Task Budget(CentDbContext db, string name, int limit, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var key = "journey:" + CentModule.Hash(name);
        var row = await db.Set<CentSmsBudget>().SingleOrDefaultAsync(b => b.Key == key, ct);
        if (row is null) { row = new() { Key = key }; db.Add(row); }
        if (row.ResetAt <= now) { row.ResetAt = now.AddHours(1); row.Count = 0; }
        CentModule.Check(row.Count < limit, "درخواست‌ها زیاد است. یک ساعت دیگر دوباره تلاش کن.", 429, "journey_rate_limited");
        row.Count++;
    }

    private static async Task<CentDiagnosticGuest> Find(HttpContext http, CentDbContext db, CancellationToken ct)
    {
        var hash = Token(http);
        var row = await db.Set<CentDiagnosticGuest>().SingleOrDefaultAsync(g => g.TokenHash == hash, ct);
        CentModule.Check(row is not null && row.ExpiresAt > DateTimeOffset.UtcNow, "آزمون ذخیره‌شده پیدا نشد یا مهلت آن تمام شده است.", 404, "journey_expired");
        return row!;
    }

    private static object Payload(CentDiagnosticGuest row) => new {
        row.Id, row.VersionId, courses = JsonSerializer.Deserialize<string[]>(row.CoursesJson, Json),
        expiresAt = row.Deadline, row.SubmittedAt,
        answers = row.AnswersJson is null ? null : JsonSerializer.Deserialize<Dictionary<Guid, int?>>(row.AnswersJson, Json),
        questions = JsonSerializer.Deserialize<QuestionSnapshot[]>(row.QuestionsJson, Json)!.Select(q => new {
            q.Id, q.Subject, q.Topic, q.Text, q.Options, q.Difficulty, q.FigureSvg, q.ImageFile
        })
    };

    public static void MapDiagnosticJourney(this RouteGroupBuilder group)
    {
        var routes = group.MapGroup("/diagnostic-journey");
        routes.AddEndpointFilter(async (context, next) => {
            if (context.HttpContext.Request.ContentLength > 65536) return Results.StatusCode(413);
            return await next(context);
        });
        routes.MapGet("/eligibility", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) =>
            Results.Ok(new { firstAttempt = !await HasPrevious(db, p.UserId(), ct) })).RequireAuthorization("CentUser");
        routes.MapGet("/configuration", async (HttpContext http, CentDbContext db, CancellationToken ct) => {
            Device(http);
            var version = await CentAdminExamDrafts.FindActiveDiagnosticVersion(db, ct);
            if (version is null) return Results.Ok(new { exam = (object?)null });
            var draft = await CentAdminExamDrafts.LoadDraft(version, db, ct);
            var titles = await db.Courses.AsNoTracking().ToDictionaryAsync(c => c.Code, c => c.Title, ct);
            return Results.Ok(new { exam = new { version.Id, title = draft.Label,
                courses = draft.Template!.Sections.Select(s => new { code = s.SubjectId, title = titles.GetValueOrDefault(s.SubjectId, s.SubjectId), s.QuestionCount, s.DurationMinutes }) } });
        });
        routes.MapPost("/start", async (StartInput input, HttpContext http, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(input.Courses is { Length: > 0 and <= 6 } && input.Courses.Distinct().Count() == input.Courses.Length, "حداقل یک درس انتخاب کن.");
            var hash = Token(http);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var existing = await db.Set<CentDiagnosticGuest>().SingleOrDefaultAsync(g => g.TokenHash == hash, ct);
            if (http.User.Identity?.IsAuthenticated == true)
                CentModule.Check(!await HasPrevious(db, http.User.UserId(), ct, existing?.Id),
                    "برای تکرار تعیین سطح از مسیر معمول آزمون استفاده کن.", 409, "diagnostic_returning_student");
            if (existing is not null) {
                CentModule.Check(existing.ExpiresAt > DateTimeOffset.UtcNow && existing.VersionId == input.VersionId &&
                    JsonSerializer.Deserialize<string[]>(existing.CoursesJson)!.Order().SequenceEqual(input.Courses!.Order()), "شناسه درخواست تکراری است.", 409);
                await tx.CommitAsync(ct); return Results.Ok(Payload(existing));
            }
            var device = Device(http);
            await Budget(db, "start-device:" + device, 10, ct);
            await Budget(db, "start-ip:" + http.Connection.RemoteIpAddress, 30, ct);
            var version = await CentAdminExamDrafts.FindActiveDiagnosticVersion(db, ct);
            CentModule.Check(version is not null && version.Id == input.VersionId, "آزمون تغییر کرده است. صفحه را دوباره بارگذاری کن.", 409, "configuration_changed");
            var draft = await CentAdminExamDrafts.LoadDraft(version!, db, ct);
            var sections = draft.Template!.Sections.Where(s => input.Courses!.Contains(s.SubjectId)).ToArray();
            CentModule.Check(sections.Length == input.Courses!.Length && sections.All(s => s.QuestionCount > 0 && s.DurationMinutes > 0), "درس‌های آزمون معتبر نیستند.");
            var questions = sections.SelectMany(s => draft.Questions!.Where(q => q.SubjectId == s.SubjectId)).Select(q =>
                new QuestionSnapshot(q.Id, q.SubjectId!, q.Topic, q.Difficulty, q.Text, q.Options, q.CorrectAnswer,
                    q.Explanation, q.TopicId, q.SourceSectionId, q.FigureSvg, ImageFile: q.ImageFile)).ToArray();
            CentModule.Check(questions.Length > 0 && questions.Length == sections.Sum(s => s.QuestionCount), "سؤال‌های آزمون کامل نیستند.", 409, "exam_not_ready");
            var now = DateTimeOffset.UtcNow;
            var row = new CentDiagnosticGuest { TokenHash = hash, VersionId = version!.Id, CoursesJson = JsonSerializer.Serialize(input.Courses),
                QuestionsJson = JsonSerializer.Serialize(questions, Json), CreatedAt = now,
                Deadline = now.AddMinutes(sections.Sum(s => s.DurationMinutes)), ExpiresAt = now.AddDays(7) };
            db.Add(row);
            await db.Set<CentDiagnosticGuest>().Where(g => g.ExpiresAt < now).ExecuteDeleteAsync(ct);
            await db.Set<CentSmsBudget>().Where(b => b.ResetAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct);
            return Results.Ok(Payload(row));
        });
        routes.MapGet("/attempt", async (HttpContext http, CentDbContext db, CancellationToken ct) => Results.Ok(Payload(await Find(http, db, ct))));
        routes.MapPost("/answers", async (SubmitInput input, HttpContext http, CentDbContext db, CancellationToken ct) => {
            var row = await Find(http, db, ct);
            var qs = JsonSerializer.Deserialize<QuestionSnapshot[]>(row.QuestionsJson, Json)!;
            CentModule.Check(input.Answers is not null && input.Answers.Count <= qs.Length && input.Answers.Keys.All(id => qs.Any(q => q.Id == id)) &&
                qs.All(q => !input.Answers.TryGetValue(q.Id, out var a) || a is null || a >= 0 && a < q.Options.Length), "پاسخ‌ها معتبر نیستند.");
            var saveAt = DateTimeOffset.UtcNow;
            CentModule.Check(row.SubmittedAt is null && saveAt <= row.Deadline, "مهلت پاسخ‌گویی تمام شده است.", 409, "journey_finished");
            await db.Set<CentDiagnosticGuest>().Where(g => g.TokenHash == row.TokenHash && g.SubmittedAt == null && g.Deadline > saveAt)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.AnswersJson, JsonSerializer.Serialize(input.Answers, Json)), ct);
            return Results.NoContent();
        });
        routes.MapPost("/submit", async (SubmitInput input, HttpContext http, CentDbContext db, CancellationToken ct) => {
            var row = await Find(http, db, ct);
            if (row.SubmittedAt is not null) return Results.Ok(new { ready = true });
            var qs = JsonSerializer.Deserialize<QuestionSnapshot[]>(row.QuestionsJson, Json)!;
            CentModule.Check(input.Answers is not null && input.Answers.Count <= qs.Length && input.Answers.Keys.All(id => qs.Any(q => q.Id == id)) &&
                qs.All(q => !input.Answers.TryGetValue(q.Id, out var a) || a is null || a >= 0 && a < q.Options.Length), "پاسخ‌ها معتبر نیستند.");
            // An expired test may finish; answers received after its deadline cannot add credit.
            var answers = DateTimeOffset.UtcNow > row.Deadline
                ? JsonSerializer.Deserialize<Dictionary<Guid, int?>>(row.AnswersJson ?? "{}", Json)! : input.Answers!;
            await db.Set<CentDiagnosticGuest>().Where(g => g.TokenHash == row.TokenHash && g.SubmittedAt == null)
                .ExecuteUpdateAsync(s => s.SetProperty(g => g.AnswersJson, JsonSerializer.Serialize(answers, Json))
                    .SetProperty(g => g.SubmittedAt, DateTimeOffset.UtcNow), ct);
            return Results.Ok(new { ready = true });
        });
        routes.MapPost("/sms/request", async (CentSmsRequest input, HttpContext http, CentDbContext db, CentSmsAuth sms, CancellationToken ct) => {
            var row = await Find(http, db, ct);
            CentModule.Check(row.SubmittedAt is not null, "ابتدا آزمون را تمام کن.", 409);
            return Results.Ok(await sms.Request(input.Phone, http.Connection.RemoteIpAddress?.ToString() ?? "unknown", null, ct, journeyDevice: Device(http)));
        });
        routes.MapPost("/claim", async (HttpContext http, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await Find(http, db, ct);
            var owner = p.UserId();
            var returningStudent = await HasPrevious(db, owner, ct, row.Id);
            CentModule.Check(row.SubmittedAt is not null, "ابتدا آزمون را تمام کن.", 409);
            CentModule.Check(row.ClaimedBy is null || row.ClaimedBy == owner, "این نتیجه قبلاً به حساب دیگری متصل شده است.", 409);
            if (row.ClaimedBy is null) {
                row.ClaimedBy = owner;
                var qs = JsonSerializer.Deserialize<QuestionSnapshot[]>(row.QuestionsJson, Json)!;
                var answers = JsonSerializer.Deserialize<Dictionary<Guid, int?>>(row.AnswersJson!, Json)!;
                var result = CentPractice.Score(row.Id, row.CreatedAt, qs, answers, JsonSerializer.Deserialize<string[]>(row.CoursesJson)!);
                db.Add(new CentAttempt { Id = row.Id, UserId = owner, RequestId = row.Id, Kind = "diagnostic", AssessmentMode = "journey:" + row.VersionId,
                    CreatedAt = row.CreatedAt, SubmittedAt = row.SubmittedAt, CourseCodesJson = row.CoursesJson, ResultJson = JsonSerializer.Serialize(result, Json) });
                db.AddRange(qs.Select((q, i) => new CentAttemptQuestion { AttemptId = row.Id, Position = i, QuestionId = q.Id,
                    SnapshotJson = JsonSerializer.Serialize(q, Json), Answer = answers.GetValueOrDefault(q.Id) }));
                db.Add(new CentAiAnalysis { AttemptId = row.Id, PayloadJson = JsonSerializer.Serialize(CentPractice.Analyze(result), Json) });
                await db.SaveChangesAsync(ct);
            }
            var hasPassword = await db.Users.Where(u => u.Id == owner).Select(u => u.PasswordHash != null && u.PasswordHash != "").SingleAsync(ct);
            await tx.CommitAsync(ct); return Results.Ok(new { attemptId = row.Id, hasPassword, returningStudent });
        }).RequireAuthorization("CentUser");
        routes.MapPost("/profile", async (JourneyProfile input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(input.Password is { Length: >= 8 and <= 128 } && !string.IsNullOrWhiteSpace(input.Password), "رمز عبور باید حداقل ۸ نویسه باشد.");
            CentModule.Check(input.Name is null || input.Name.Trim().Length <= 120, "نام بیش از حد طولانی است.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var owner = p.UserId();
            var user = await db.Users.SingleAsync(u => u.Id == owner, ct);
            CentModule.Check(string.IsNullOrEmpty(user.PasswordHash), "حساب شما از قبل رمز عبور دارد.", 409);
            user.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<CentUser>().HashPassword(user, input.Password!);
            if (!string.IsNullOrWhiteSpace(input.Name)) user.Name = input.Name.Trim();
            await db.SaveChangesAsync(ct); await tx.CommitAsync(ct); return Results.NoContent();
        }).RequireAuthorization("CentUser");
        routes.MapGet("/pages", async (CentDbContext db, CancellationToken ct) => {
            var courses = await db.Courses.AsNoTracking().Where(c => c.Active).ToArrayAsync(ct);
            var docs = await db.Documents.AsNoTracking().Where(d => d.Published && db.Trainings.Any(t => t.Id == d.TrainingId && t.Published))
                .GroupBy(d => d.TrainingId).Select(g => new { id = g.Key, pages = g.Sum(d => d.PageCount) }).ToArrayAsync(ct);
            return Results.Ok(courses.Select(c => new { code = c.Code, pages = docs.FirstOrDefault(d => d.id == c.TrainingId)?.pages ?? 0 }));
        });
    }
    public sealed record JourneyProfile(string Password, string? Name);
}
