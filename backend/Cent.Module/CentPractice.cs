using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Cent.Module.Curriculum;

namespace Cent.Module;

public sealed record QuestionInput(string Subject, string? Topic, string Difficulty, string Text, string[] Options, int CorrectAnswer, string Explanation, string Kind, bool Active, Guid? TopicId = null, QuestionImageInput? Image = null, Guid? ChapterId = null);
public sealed record QuestionSnapshot(Guid Id, string Subject, string Topic, string Difficulty, string Text, string[] Options, int CorrectAnswer, string Explanation, Guid? TopicId = null, Guid? SourceSectionId = null, string? FigureSvg = null, string? PassageId = null, string? ContentReleaseId = null, string? PassageText = null, string? ImageFile = null, Guid? ChapterId = null);
public sealed class CentPractice(CentDbContext db, CentAccess access)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<object> Start(Guid userId, string kind, Guid requestId, CancellationToken ct, string? course = null,
        Guid? topicId = null, string? contentContract = null, Guid[]? topicIds = null, string[]? courses = null, string? versionId = null, Guid? chapterId = null, bool pauseWhenAway = false)
    {
        CentModule.Check(contentContract is null || (contentContract == "passage-v1" && kind == "practice"), "قرارداد محتوای تمرین معتبر نیست.");
        var versioned = contentContract == "passage-v1";
        CentModule.Check(requestId != Guid.Empty && kind is "diagnostic" or "simulator" or "practice", "نوع آزمون معتبر نیست.");
        CentModule.Check(courses is not { Length: > 0 } || (kind == "diagnostic" && course is null &&
            courses.All(code => !string.IsNullOrWhiteSpace(code))), "انتخاب چند درس فقط برای تعیین سطح معتبر است.");
        var selectedCourses = courses is { Length: > 0 } ? courses.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()
            : course is null ? [] : new[] { course };
        if (chapterId is not null) {
            CentModule.Check(kind == "practice" && course != null, "انتخاب فصل فقط برای تمرین یک درس معتبر است.");
            CentModule.Check(await db.Chapters.AnyAsync(c => c.Id == chapterId && c.CourseCode == course, ct), "فصل معتبر نیست.");
            var training = await db.Courses.Where(c => c.Code == course && c.Active).Select(c => c.TrainingId).SingleOrDefaultAsync(ct);
            CentModule.Check(training is {} id && await access.CanRead(userId, id, ct), "برای تمرین این درس دسترسی فعال لازم است.", 403, "access_required");
        }
        if (kind == "diagnostic")
            return await AttemptState(await CentPlacement.Start(db, access, userId, requestId, versionId, selectedCourses, ct, pauseWhenAway), false, ct);

        CentModule.Check(topicIds is not { Length: > 0 }, "برای تمرین یک مبحث انتخاب کنید.");
        if (topicId is not null)
            CentModule.Check(await db.Topics.AnyAsync(t => t.Id == topicId && (course == null || t.CourseCode == course) && (chapterId == null || t.ChapterId == chapterId), ct), "موضوع معتبر نیست.");
        var assessmentMode = topicId?.ToString() ?? (chapterId is {} chapter ? "chapter:" + chapter : "overview");
        var courseCodes = JsonSerializer.Serialize(selectedCourses);
        if (kind == "simulator") CentModule.Check(await access.HasSubscription(userId, ct), "برای شبیه‌ساز اشتراک فعال لازم است.", 403);
        var attempt = await db.Attempts.SingleOrDefaultAsync(a => a.UserId == userId && a.RequestId == requestId, ct);
        if (attempt is not null) CentModule.Check(attempt.Kind == kind && attempt.CourseCodesJson == courseCodes && attempt.AssessmentMode == assessmentMode, "شناسه درخواست تکراری است.", 409);
        if (attempt is null) {
            CentModule.Check(selectedCourses.Length == 0 ||
                await db.Courses.CountAsync(c => selectedCourses.Contains(c.Code) && c.Active, ct) == selectedCourses.Length, "درس معتبر نیست.");
            if (versioned && course is not null) {
                var training = await db.Courses.Where(c => c.Code == course).Select(c => c.TrainingId).SingleOrDefaultAsync(ct);
                CentModule.Check(training is { } id && await access.CanRead(userId, id, ct), "برای تمرین این درس دسترسی فعال لازم است.", 403, "access_required");
            }
            var day = DateTimeOffset.UtcNow.AddDays(-1);
            CentModule.Check(await db.Attempts.CountAsync(a => a.UserId == userId && a.CreatedAt > day, ct) < 20, "سقف روزانه آزمون‌ها تکمیل شده است.", 429);
            var candidates = await db.Questions.AsNoTracking().Where(q => q.Active && (q.Kind == kind || q.Kind == "both") &&
                (course == null || q.Subject == course) && (topicId == null || q.TopicId == topicId) &&
                (chapterId == null || q.ChapterId == chapterId || db.Topics.Any(t => t.Id == q.TopicId && t.ChapterId == chapterId && t.CourseCode == course)) &&
                db.Courses.Any(c => c.Code == q.Subject && c.Active)).ToListAsync(ct);
            var images = candidates.Where(q => q.ImageFile is not null).ToDictionary(q => q.Id, q => q.ImageFile);
            CurriculumRelease? release = null;
            if (versioned) {
                var package = CentCurriculumImporter.Bundled();
                release = package.Release;
                CentModule.Check(release is not null, "محتوای نسخه‌دار تمرین هنوز آماده نیست.", 409, "content_not_ready");
                var stored = await db.CurriculumRevisions.AsNoTracking().SingleOrDefaultAsync(r => r.Id == release!.Id, ct);
                CentModule.Check(stored is not null && stored.PayloadJson == JsonSerializer.Serialize(release, CurriculumReleases.Json),
                    "محتوای نسخه‌دار تمرین هنوز وارد نشده است.", 409, "content_not_ready");
                var frozen = package.Questions.Where(q => release!.Reviews.Any(r => r.Key == q.Key && r.Status == "academically-reviewed"))
                    .ToDictionary(q => CurriculumIdentity.Id("question:" + q.Key));
                var reviewed = await CentReviewedContent.Imported(db, ct);
                var canonical = CentReviewedContent.Content.QuestionBank.ToDictionary(q => q.Id);
                var available = (await CentPracticeBank.AvailableIds(db, ct)).ToHashSet();
                candidates = candidates.Where(q => available.Contains(q.Id)).Select(q => {
                    if (reviewed && canonical.TryGetValue(q.Id, out var current)) return current;
                    // Administrator-published, topic-linked additions are independent of
                    // bundled releases. AttemptQuestions freezes their issued content.
                    if (!frozen.ContainsKey(q.Id)) return q;
                    var f = frozen[q.Id];
                    // Resolve immutable released content, not subsequently edited admin text.
                    return new CentQuestion { Id = q.Id, Subject = f.Course, TopicId = q.TopicId, Topic = package.Topics.Single(t => t.Key == f.TopicKey).Title,
                        SourceSectionId = CurriculumIdentity.Id("section:" + f.SectionKey), Difficulty = f.Difficulty, Text = f.Text, OptionsJson = JsonSerializer.Serialize(f.Options),
                        CorrectAnswer = f.CorrectAnswer, Explanation = f.Explanation, FigureSvg = f.FigureSvg };
                }).ToList();
            } else candidates = candidates.Where(q => q.Kind != "practice").ToList();
            if (versioned && course is null) {
                var allowed = new List<string>();
                foreach (var c in await db.Courses.AsNoTracking().Where(c => c.Active && c.TrainingId != null).ToListAsync(ct))
                    if (await access.CanRead(userId, c.TrainingId!.Value, ct)) allowed.Add(c.Code);
                candidates = candidates.Where(q => allowed.Contains(q.Subject)).ToList();
            }
            // Round-robin across subjects and topics; randomize within each skill and vary difficulty.
            var variantSeen = new HashSet<int>();
            candidates = candidates.DistinctBy(q => q.Id).Where(q => {
                var group = Array.FindIndex(CentReviewedContent.Content.VariantGroups, g => g.Contains(q.Id));
                return group < 0 || variantSeen.Add(group);
            }).ToList();
            var groups = candidates.GroupBy(q => q.Subject).OrderBy(_ => Random.Shared.Next()).Select(g =>
                new Queue<CentQuestion>(g.GroupBy(q => q.TopicId?.ToString() ?? q.Topic).OrderBy(_ => Random.Shared.Next())
                    .SelectMany(t => t.OrderBy(_ => Random.Shared.Next())
                        .Select((q, i) => (q, i))).OrderBy(x => x.i).Select(x => x.q))).ToArray();
            var questions = new List<CentQuestion>();
            var selectionLimit = versioned ? candidates.Count : 20;
            while (questions.Count < selectionLimit && groups.Any(g => g.Count > 0))
                foreach (var g in groups) if (g.Count > 0 && questions.Count < selectionLimit) questions.Add(g.Dequeue());
            var selection = CurriculumReleases.SelectPractice(questions.ToArray(), release,
                versioned && (chapterId != null || topicId != null) ? questions.Count : 20);
            questions = selection.Questions.ToList();
            CentModule.Check(questions.Count > 0, "سؤالات این آزمون هنوز منتشر نشده‌اند.", 409, "exam_not_ready");
            attempt = new CentAttempt { UserId = userId, Kind = kind, RequestId = requestId,
                CourseCodesJson = courseCodes, AssessmentMode = assessmentMode };
            if (pauseWhenAway) CentAttemptTiming.StartPaused(attempt);
            db.Attempts.Add(attempt);
            if (versioned) db.PracticeContent.Add(new CentPracticeContent { AttemptId = attempt.Id, ReleaseId = release!.Id,
                PassagesJson = JsonSerializer.Serialize(selection.Passages, Json) });
            for (var i = 0; i < questions.Count; i++) {
                var q = questions[i];
                var snapshot = new QuestionSnapshot(q.Id, q.Subject, q.Topic, q.Difficulty, q.Text,
                    JsonSerializer.Deserialize<string[]>(q.OptionsJson)!, q.CorrectAnswer, q.Explanation, q.TopicId, q.SourceSectionId, q.FigureSvg,
                    selection.PassageIds.GetValueOrDefault(q.Id), release?.Id, ImageFile: images.GetValueOrDefault(q.Id), ChapterId: q.ChapterId);
                db.AttemptQuestions.Add(new CentAttemptQuestion { AttemptId = attempt.Id, Position = i, QuestionId = q.Id,
                    SnapshotJson = JsonSerializer.Serialize(snapshot, Json) });
            }
            await db.SaveChangesAsync(ct);
        }
        return await AttemptState(attempt, versioned, ct);
    }

    private async Task<object> AttemptState(CentAttempt attempt, bool versioned, CancellationToken ct)
    {
        var rows = await db.AttemptQuestions.AsNoTracking().Where(q => q.AttemptId == attempt.Id).OrderBy(q => q.Position).ToListAsync(ct);
        // Flat legacy retries do not require the new companion table. A new-contract
        // retry must find the issued snapshot rather than reselect current content.
        var passageSnapshot = versioned ? await db.PracticeContent.AsNoTracking().SingleOrDefaultAsync(p => p.AttemptId == attempt.Id, ct) : null;
        if (versioned) CentModule.Check(passageSnapshot is not null, "شناسه درخواست با قرارداد محتوای دیگری استفاده شده است.", 409);
        if (!versioned) CentModule.Check(rows.All(r => JsonSerializer.Deserialize<QuestionSnapshot>(r.SnapshotJson, Json)!.ContentReleaseId is null),
            "شناسه درخواست با قرارداد محتوای دیگری استفاده شده است.", 409);
        return new { attempt.Id, attempt.Kind, attempt.CreatedAt, expiresAt = CentAttemptTiming.Deadline(attempt),
            contentContract = passageSnapshot is null ? null : "passage-v1",
            passages = passageSnapshot is null ? Array.Empty<PracticePassage>() : JsonSerializer.Deserialize<PracticePassage[]>(passageSnapshot.PassagesJson, Json),
            questions = rows.Select(r => { var q = JsonSerializer.Deserialize<QuestionSnapshot>(r.SnapshotJson, Json)!;
                return new { q.Id, q.Subject, q.Topic, q.Difficulty, q.Text, q.Options, q.TopicId, q.SourceSectionId, q.FigureSvg, q.PassageId, q.ImageFile }; }) };
    }

    public async Task<object> Resume(Guid userId, Guid id, CancellationToken ct)
    {
        var attempt = await db.Attempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.UserId == userId &&
            a.Kind != "mock" && a.SubmittedAt == null, ct);
        CentModule.Check(attempt is not null && !CentAttemptTiming.IsExpired(attempt, DateTimeOffset.UtcNow),
            "آزمون فعال پیدا نشد.", 404, "attempt_not_found");
        if (attempt!.Kind == "simulator")
            CentModule.Check(await access.HasSubscription(userId, ct), "اشتراک فعال لازم است.", 403);
        if (attempt.AssessmentMode.StartsWith("v4:", StringComparison.Ordinal)) {
            var snapshots = await db.AttemptQuestions.AsNoTracking().Where(q => q.AttemptId == id)
                .OrderBy(q => q.Position).Select(q => q.SnapshotJson).ToArrayAsync(ct);
            return CentReviewedAssessments.Payload(attempt, snapshots.Select(s => JsonSerializer.Deserialize<QuestionSnapshot>(s, Json)!).ToArray());
        }
        return await AttemptState(attempt, await db.PracticeContent.AnyAsync(p => p.AttemptId == id, ct), ct);
    }

    public async Task<object> Presence(Guid userId, Guid id, Guid presenceId, string action, CancellationToken ct)
    {
        CentModule.Check(presenceId != Guid.Empty && action is "resume" or "heartbeat" or "pause", "وضعیت حضور آزمون معتبر نیست.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var attempt = await db.Attempts.SingleOrDefaultAsync(a => a.Id == id && a.UserId == userId &&
            a.Kind != "mock" && a.SubmittedAt == null, ct);
        CentModule.Check(attempt is not null, "آزمون فعال پیدا نشد.", 404, "attempt_not_found");
        var now = DateTimeOffset.UtcNow;
        CentAttemptTiming.Change(attempt!, presenceId, action, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return CentAttemptTiming.Observe(attempt!, now);
    }

    public async Task<object> Submit(Guid userId, Guid id, Dictionary<Guid, int?> answers, CancellationToken ct)
    {
        var attempt = await db.Attempts.SingleOrDefaultAsync(a => a.Id == id && a.UserId == userId && a.Kind != "mock", ct);
        CentModule.Check(attempt is not null, "آزمون پیدا نشد.", 404);
        if (attempt!.SubmittedAt is not null) return await Result(userId, id, ct);
        var now = DateTimeOffset.UtcNow;
        CentModule.Check(!CentAttemptTiming.IsExpired(attempt, now), "زمان این تلاش تمام شده؛ آزمون تازه‌ای شروع کنید.", 409);
        CentModule.Check(attempt.TimedDeadline is null || attempt.TimingLeaseId is not null && attempt.TimingLeaseUntil > now,
            "برای ثبت پاسخ‌ها ابتدا آزمون را ادامه دهید.", 409, "exam_presence_changed");
        if (attempt.Kind == "simulator") CentModule.Check(await access.HasSubscription(userId, ct), "اشتراک فعال لازم است.", 403);
        var rows = await db.AttemptQuestions.Where(q => q.AttemptId == id).OrderBy(q => q.Position).ToListAsync(ct);
        var questions = rows.Select(r => JsonSerializer.Deserialize<QuestionSnapshot>(r.SnapshotJson, Json)!).ToArray();
        CentModule.Check(answers.Count <= questions.Length && answers.Keys.All(key => questions.Any(q => q.Id == key)) &&
            questions.All(q => !answers.TryGetValue(q.Id, out var a) || a is null || (a >= 0 && a < q.Options.Length)), "پاسخ‌ها معتبر نیستند.");
        var courseCodes = await db.Courses.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Code).Select(c => c.Code).ToArrayAsync(ct);
        var result = Score(id, attempt.CreatedAt, questions, answers, courseCodes);
        var analysis = Analyze(result);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var claimed = await db.Attempts.Where(a => a.Id == id && a.SubmittedAt == null).ExecuteUpdateAsync(u =>
            u.SetProperty(a => a.SubmittedAt, DateTimeOffset.UtcNow).SetProperty(a => a.ResultJson, JsonSerializer.Serialize(result, Json)), ct);
        if (claimed == 0) { await transaction.RollbackAsync(ct); db.ChangeTracker.Clear(); return await Result(userId, id, ct); }
        foreach (var row in rows) row.Answer = answers.GetValueOrDefault(row.QuestionId);
        db.Analyses.Add(new CentAiAnalysis { AttemptId = id, Provider = "rules", PayloadJson = JsonSerializer.Serialize(analysis, Json) });
        await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
        return await Result(userId, id, ct);
    }

    public async Task<object> Result(Guid userId, Guid id, CancellationToken ct)
    {
        var attempt = await db.Attempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == id && a.UserId == userId && a.Kind != "mock" && a.SubmittedAt != null, ct);
        CentModule.Check(attempt is not null, "نتیجه پیدا نشد.", 404);
        var analysis = await db.Analyses.AsNoTracking().SingleAsync(a => a.AttemptId == id, ct);
        var rows = await db.AttemptQuestions.AsNoTracking().Where(q => q.AttemptId == id).OrderBy(q => q.Position).ToListAsync(ct);
        var questions = rows.Select(r => JsonSerializer.Deserialize<QuestionSnapshot>(r.SnapshotJson, Json)!).ToArray();
        // Legacy results need no companion table. Issued versioned snapshots retain
        // their own passage context and are reviewed only after terminal submission.
        var content = questions.Any(q => q.ContentReleaseId is not null)
            ? await db.PracticeContent.AsNoTracking().SingleOrDefaultAsync(p => p.AttemptId == id, ct) : null;
        return new { result = JsonSerializer.Deserialize<JsonElement>(attempt!.ResultJson!), analysis = JsonSerializer.Deserialize<JsonElement>(analysis.PayloadJson),
            contentContract = content is null && !attempt.AssessmentMode.StartsWith("v4:") ? null : "passage-v1",
            passages = content is null ? questions.Where(q => q.PassageId != null).DistinctBy(q => q.PassageId).Select(q => new PracticePassage(q.PassageId!, q.PassageText!)).ToArray() : JsonSerializer.Deserialize<PracticePassage[]>(content.PassagesJson, Json),
            practiceScoring = attempt.AssessmentMode.StartsWith("v4:") ? new {
                correct = 1m, incorrect = -.25m, unanswered = 0m, official = false,
                points = questions.Sum(q => rows.Single(r => r.QuestionId == q.Id).Answer is not {} answer ? 0m : answer == q.CorrectAnswer ? 1m : -.25m)
            } : null,
            review = questions.Select(q => new { q.Id, q.CorrectAnswer, q.Explanation, q.Topic, q.Text, q.Options, q.PassageId, q.FigureSvg, q.ImageFile }) };
    }

    public sealed record Breakdown(int Total, int Correct, int Incorrect, int Unanswered, int Percentage);
    public sealed record TopicBreakdown(int Total, int Correct, int Incorrect, int Unanswered, int Percentage, string Subject);
    public sealed record ScoredResult(Guid AttemptId, DateTimeOffset CreatedAt, int Total, int Correct, int Incorrect, int Unanswered, int Percentage,
        Dictionary<string, Breakdown> BySubject, Dictionary<string, TopicBreakdown> ByTopic, Dictionary<string, Breakdown> ByDifficulty, Dictionary<Guid, int?> Answers);
    internal static ScoredResult Score(Guid id, DateTimeOffset date, QuestionSnapshot[] questions, Dictionary<Guid, int?> answers, string[] courseCodes)
    {
        Breakdown Count(IEnumerable<QuestionSnapshot> input) {
            var qs = input.ToArray(); var correct = qs.Count(q => answers.GetValueOrDefault(q.Id) == q.CorrectAnswer);
            var blank = qs.Count(q => answers.GetValueOrDefault(q.Id) == null);
            return new(qs.Length, correct, qs.Length - correct - blank, blank, qs.Length == 0 ? 0 : (int)Math.Round(100d * correct / qs.Length, MidpointRounding.AwayFromZero));
        }
        var total = Count(questions);
        return new(id, date, total.Total, total.Correct, total.Incorrect, total.Unanswered, total.Percentage,
            courseCodes.Union(questions.Select(q => q.Subject)).ToDictionary(s => s, s => Count(questions.Where(q => q.Subject == s))),
            questions.GroupBy(q => q.Subject + ": " + q.Topic).ToDictionary(g => g.Key, g => { var n = Count(g); return new TopicBreakdown(n.Total, n.Correct, n.Incorrect, n.Unanswered, n.Percentage, g.First().Subject); }),
            new[] { "easy", "medium", "hard" }.ToDictionary(s => s, s => Count(questions.Where(q => q.Difficulty == s))), answers);
    }
    internal static object Analyze(ScoredResult r)
    {
        var weak = r.ByTopic.OrderBy(x => x.Value.Percentage).Where(x => x.Value.Percentage < 60).Select(x => x.Key).Take(4).ToArray();
        var strong = r.ByTopic.OrderByDescending(x => x.Value.Percentage).Where(x => x.Value.Percentage >= 70).Select(x => x.Key).Take(3).ToArray();
        return new { overallAssessment = "نتیجه از پاسخ‌های ثبت‌شده و کلید پاسخ سرور محاسبه شده است.", strengths = strong,
            weaknesses = weak, priorityTopics = weak.Take(3), recommendedStudyAreas = weak.Select(t => "مرور و تمرین «" + t + "»"),
            suggestedNextStep = weak.Length > 0 ? "مطالعه را از «" + weak[0] + "» شروع کنید." : "تمرین ترکیبی را ادامه دهید.",
            personalizedExplanation = "این پیشنهاد با قواعد آموزشی ثابت و بدون ارسال اطلاعات شما به سرویس خارجی تهیه شده است.", provider = "rules", status = "COMPLETED" };
    }
}

public static class CentPracticeEndpoints
{
    private static readonly JsonSerializerOptions QuestionOptionsJson = new() {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
    public sealed record StartInput(string Kind, Guid RequestId, string? Course = null, Guid? TopicId = null,
        string? ContentContract = null, Guid[]? TopicIds = null, string[]? Courses = null, string? VersionId = null, Guid? ChapterId = null, bool PauseWhenAway = false);
    public sealed record SubmitInput(Dictionary<Guid, int?> Answers);
    public static void MapCentPractice(this RouteGroupBuilder group)
    {
        group.MapReviewedAssessments();
        group.MapGet("/placement-exam", async (ClaimsPrincipal p, CentDbContext db, CentAccess access, CancellationToken ct) =>
            Results.Ok(new { exam = await CentPlacement.Configuration(db, access, p.UserId(), ct) })).RequireAuthorization("CentUser");
        var attempts = group.MapGroup("/attempts").RequireAuthorization("CentUser");
        attempts.MapPost("/", async (StartInput input, ClaimsPrincipal p, CentPractice service, CancellationToken ct) =>
            Results.Ok(await service.Start(p.UserId(), input.Kind, input.RequestId, ct, input.Course, input.TopicId,
                input.ContentContract, input.TopicIds, input.Courses, input.VersionId, input.ChapterId, input.PauseWhenAway))).ProtectQuestions();
        attempts.MapGet("/{id:guid}/resume", async (Guid id, ClaimsPrincipal p, CentPractice service, CancellationToken ct) =>
            Results.Ok(await service.Resume(p.UserId(), id, ct))).ProtectQuestions();
        attempts.MapPost("/{id:guid}/presence", async (Guid id, Exams.ExamPresence input, ClaimsPrincipal p, CentPractice service, CancellationToken ct) =>
            Results.Ok(await service.Presence(p.UserId(), id, input.PresenceId, input.Action, ct)));
        attempts.MapPost("/{id:guid}/submit", async (Guid id, SubmitInput input, ClaimsPrincipal p, CentPractice service, CancellationToken ct) => {
            CentModule.Check(input.Answers is not null, "پاسخ‌ها لازم است."); return Results.Ok(await service.Submit(p.UserId(), id, input.Answers!, ct));
        }).ProtectQuestions();
        attempts.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal p, CentPractice service, CancellationToken ct) =>
            Results.Ok(await service.Result(p.UserId(), id, ct))).ProtectQuestions();
        attempts.MapGet("/", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => Results.Ok(await db.Attempts.AsNoTracking()
            .Where(a => a.UserId == p.UserId() && a.SubmittedAt != null).OrderByDescending(a => a.CreatedAt)
            .Select(a => new { a.Id, a.Kind, a.CreatedAt, a.ResultJson }).Take(100).ToListAsync(ct)));
        var admin = group.MapGroup("/admin/questions").RequireAuthorization("CentAdmin:exams");
        admin.MapPost("/import", CentQuestionImport.Import);
        admin.MapPut("/{id:guid}/image", async (Guid id, QuestionImageInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var row = await CentAdminManagement.Find(db.Questions, id, "سؤال", ct);
            row.ImageFile = CentQuestionImages.Apply(row.ImageFile, input);
            await CentAdminManagement.Save(db, actor, "UPDATE_QUESTION_IMAGE", id, ct);
            return Results.Ok(new { row.Id, row.ImageFile });
        });
        admin.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var row = await CentAdminManagement.Find(db.Questions, id, "سؤال", ct);
            CentAdminManagement.Block(row.ImportKey != null, "نسخه واردشده محتوا");
            CentAdminManagement.Block(await db.AttemptQuestions.AnyAsync(x => x.QuestionId == id, ct), "سوابق آزمون یا تمرین");
            CentAdminManagement.Block(await Exams.CentAdminExamDrafts.IsReferenced(id, db, ct), "سؤال‌های یک نسخه آزمون");
            CentAdminManagement.Block(row.Active, "بانک سؤال منتشرشده");
            db.Questions.Remove(row);
            await CentAdminManagement.Save(db, p, "DELETE_QUESTION", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        admin.MapGet("/", async (CentDbContext db, CancellationToken ct) => Results.Ok((await db.Questions.AsNoTracking().OrderBy(q => q.Topic).Take(100).ToListAsync(ct))
            .Select(q => new { q.Id, q.Subject, q.Topic, q.TopicId, q.Difficulty, q.Text, options = JsonSerializer.Deserialize<string[]>(q.OptionsJson), q.CorrectAnswer, q.Explanation, q.Kind, q.Active, q.ImageFile })));
        admin.MapPut("/{id:guid}", async (Guid id, QuestionInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(id != Guid.Empty, "شناسه سؤال معتبر نیست.");
            ValidateQuestion(input);
            var row = await db.Questions.SingleOrDefaultAsync(q => q.Id == id, ct);
            var previousSubject = row?.Subject;
            var subject = await db.Courses.Where(c => c.Code == input.Subject && (c.Active || c.Code == previousSubject))
                .Select(c => c.Code).SingleOrDefaultAsync(ct);
            CentModule.Check(subject is not null, "درس معتبر نیست.");
            CentModule.Check(row?.ImportKey is null, "سؤال متعلق به نسخه محتوا قابل بازنویسی نیست؛ پیش‌نویس تازه بسازید.", 409);
            if (row is null) { row = new CentQuestion { Id = id }; db.Questions.Add(row); }
            var topic = input.Topic?.Trim() ?? "";
            if (input.TopicId is { } topicId) {
                var linked = await db.Topics.AsNoTracking().SingleOrDefaultAsync(t => t.Id == topicId && t.CourseCode == subject &&
                    (input.ChapterId == null || t.ChapterId == input.ChapterId), ct);
                CentModule.Check(linked is not null, "موضوع با درس انتخاب‌شده سازگار نیست.");
                topic = linked!.Title;
            }
            if (input.ChapterId is {} chapterId)
                CentModule.Check(await db.Chapters.AnyAsync(c => c.Id == chapterId && c.CourseCode == subject, ct), "فصل با درس انتخاب‌شده سازگار نیست.");
            if (row.Subject != "" && (row.Subject != subject || row.Kind != input.Kind || row.TopicId != input.TopicId || row.ChapterId != input.ChapterId || row.Topic != topic))
                CentAdminManagement.Block(await Exams.CentAdminExamDrafts.IsReferenced(id, db, ct), "درس، کاربرد یا مبحث سؤال در یک نسخه آزمون");
            CentModule.Check(input.Options.Length == 5 || !await db.Set<Exams.CentExamReleaseQuestion>()
                .AnyAsync(q => q.QuestionId == id, ct), "سؤال آزمون رسمی باید دقیقاً پنج گزینه داشته باشد.");
            ApplyQuestion(row, input with { Subject = subject!, Topic = topic });
            CentAdminEndpoints.Audit(db, p, "SAVE_QUESTION", id); await db.SaveChangesAsync(ct); return Results.Ok(new { row.Id, row.ImageFile });
        });
    }

    internal static void ValidateQuestion(QuestionInput input)
    {
        CentModule.Check(input.Difficulty is "easy" or "medium" or "hard" &&
            (Exams.CentAdminExamDrafts.ValidKind(input.Kind) || input.Kind == "practice"),
            "سختی یا کاربرد سؤال معتبر نیست.");
        CentModule.Check(input.Kind != "practice" || input.TopicId is not null && input.TopicId != Guid.Empty || input.ChapterId is not null && input.ChapterId != Guid.Empty,
            "برای سؤال تمرین، مبحث دقیق درس را انتخاب کنید.");
        CentModule.Check(input.Text is { Length: > 0 and <= 8000 } && !string.IsNullOrWhiteSpace(input.Text) &&
            input.Explanation is { Length: <= 8000 }, "متن و توضیح سؤال را بررسی کنید.");
        CentModule.Check(input.TopicId.HasValue || (input.Topic?.Trim().Length ?? 0) <= 500,
            "موضوع سؤال باید حداکثر ۵۰۰ نویسه باشد.");
        CentModule.Check(input.Options is { Length: >= 3 } && input.Options.All(s => s is { Length: <= 1000 } && !string.IsNullOrWhiteSpace(s)) &&
            input.Options.Select(s => s.Trim()).Distinct(StringComparer.Ordinal).Count() == input.Options.Length &&
            input.CorrectAnswer >= 0 && input.CorrectAnswer < input.Options.Length, "حداقل سه گزینه متفاوت و یک گزینه صحیح لازم است.");
        CentModule.Check(JsonSerializer.Serialize(input.Options, QuestionOptionsJson).Length <= 8000, "متن مجموع گزینه‌ها بیش از حد طولانی است.");
    }

    internal static void ApplyQuestion(CentQuestion row, QuestionInput input)
    {
        row.ImageFile = CentQuestionImages.Apply(row.ImageFile, input.Image);
        row.TopicId = input.TopicId;
        row.ChapterId = input.ChapterId;
        row.Subject = input.Subject; row.Topic = input.Topic ?? ""; row.Difficulty = input.Difficulty; row.Kind = input.Kind; row.Text = input.Text;
        row.OptionsJson = JsonSerializer.Serialize(input.Options, QuestionOptionsJson);
        row.CorrectAnswer = input.CorrectAnswer; row.Explanation = input.Explanation; row.Active = input.Active;
    }
}
