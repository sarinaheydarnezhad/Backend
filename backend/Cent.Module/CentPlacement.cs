using System.Data;
using System.Text.Json;
using Cent.Module.Exams;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

internal static class CentPlacement
{
    internal sealed record Course(string Code, string Title, int QuestionCount, int DurationMinutes);
    internal sealed record Exam(string Id, string Title, Course[] Courses, long PriceRial, long? DiscountPriceRial,
        bool SubscriptionOnly, bool CanStart, bool CanPurchase, Guid? RequestId);

    internal static async Task<Exam?> Configuration(CentDbContext db, CentAccess access, Guid owner, CancellationToken ct)
    {
        var version = await CentAdminExamDrafts.FindActiveDiagnosticVersion(db, ct);
        if (version is null) return null;
        var draft = await CentAdminExamDrafts.LoadSummary(version, (id, token) => CentAdminExamDrafts.LoadSections(db, id, token),
            (id, token) => CentAdminExamDrafts.CountQuestionsBySubject(db, id, token), ct);
        var sections = ReadySections(draft);
        var codes = sections.Select(s => s.SubjectId).ToArray();
        var titles = await db.Courses.AsNoTracking().Where(c => codes.Contains(c.Code)).ToDictionaryAsync(c => c.Code, c => c.Title, ct);
        var courses = sections.Select(s => new Course(s.SubjectId, titles.GetValueOrDefault(s.SubjectId, s.SubjectId),
            s.QuestionCount, s.DurationMinutes)).ToArray();
        var price = CentAdminExamDrafts.StorePrice(version, draft);
        var allowed = !draft.SubscriptionOnly || await access.HasSubscription(owner, ct);
        var purchase = price.Price > 0 || version.PackageOnly
            ? await new CentExamStore(db, TimeProvider.System).PaidAccess(owner, version.Id, ct) : null;
        var requestId = purchase?.PackageAttemptId ?? purchase?.OrderId;
        return new(version.Id, draft.Label, courses, price.Price, price.Discount, draft.SubscriptionOnly,
            allowed && (purchase is null || requestId.HasValue), allowed && purchase?.CanPurchase == true, requestId);
    }

    internal static async Task<CentAttempt> Start(CentDbContext db, CentAccess access, Guid owner, Guid requestId,
        string? versionId, string[] courses, CancellationToken ct, bool pauseWhenAway = false)
    {
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        // Use the same user-row lock as payment fulfillment before consuming a paid attempt.
        var locked = await db.Users.Where(u => u.Id == owner)
            .ExecuteUpdateAsync(set => set.SetProperty(u => u.PurchaseVersion, u => u.PurchaseVersion + 1), ct);
        CentModule.Check(locked == 1, "حساب کاربر پیدا نشد.", 404);
        var selected = JsonSerializer.Serialize(courses);
        var existing = await db.Attempts.SingleOrDefaultAsync(a => a.UserId == owner && a.RequestId == requestId, ct);
        if (existing is not null) {
            CentModule.Check(existing.Kind == "diagnostic" && existing.CourseCodesJson == selected &&
                (versionId is null || existing.AssessmentMode == Mode(versionId)), "شناسه درخواست تکراری است.", 409, "request_conflict");
            await tx.CommitAsync(ct);
            return existing;
        }

        var version = await CentAdminExamDrafts.FindActiveDiagnosticVersion(db, ct)
            ?? throw new CentException(409, "exam_not_ready", "آزمون تعیین سطح فعالی منتشر نشده است.");
        CentModule.Check(versionId is null || versionId == version.Id, "آزمون تعیین سطح تغییر کرده است. صفحه را دوباره بارگذاری کنید.",
            409, "configuration_changed");
        var accessDraft = CentAdminExamDrafts.ReadDraft(version);
        if (accessDraft.SubscriptionOnly)
            CentModule.Check(await access.HasSubscription(owner, ct), "برای شروع این آزمون اشتراک فعال لازم است.", 403, "exam_access_required");
        if (CentAdminExamDrafts.StorePrice(version, accessDraft).Price > 0 || version.PackageOnly)
            await new CentExamStore(db, TimeProvider.System).AuthorizePaidStart(owner, version.Id, requestId, ct);

        var draft = await CentAdminExamDrafts.LoadDraft(version, db, ct);
        var sections = ReadySections(draft);
        CentModule.Check(courses.All(code => sections.Any(s => s.SubjectId == code)),
            "درس انتخاب‌شده در آزمون تعیین سطح نیست.");
        var selectedSections = sections.Where(s => courses.Length == 0 || courses.Contains(s.SubjectId)).ToArray();
        // The layout sets the section order. LoadDraft reads each section's bank links in saved position order.
        var questions = selectedSections.SelectMany(s => draft.Questions!.Where(q => q.SubjectId == s.SubjectId)).ToArray();
        CentModule.Check(questions.Length > 0 && questions.Length == selectedSections.Sum(s => s.QuestionCount),
            "سؤال‌های آزمون تعیین سطح کامل نیستند.", 409, "exam_not_ready");
        var now = DateTimeOffset.UtcNow;
        var day = now.AddDays(-1);
        CentModule.Check(await db.Attempts.CountAsync(a => a.UserId == owner && a.CreatedAt > day, ct) < 20,
            "سقف روزانه آزمون‌ها تکمیل شده است.", 429);

        var attempt = new CentAttempt { UserId = owner, Kind = "diagnostic", RequestId = requestId, CreatedAt = now,
            CourseCodesJson = selected, AssessmentMode = Mode(version.Id), DurationMinutes = selectedSections.Sum(s => s.DurationMinutes) };
        if (pauseWhenAway) CentAttemptTiming.StartPaused(attempt);
        db.Attempts.Add(attempt);
        db.AttemptQuestions.AddRange(questions.Select((q, position) => new CentAttemptQuestion {
            AttemptId = attempt.Id, Position = position, QuestionId = q.Id,
            SnapshotJson = JsonSerializer.Serialize(new QuestionSnapshot(q.Id, q.SubjectId!, q.Topic, q.Difficulty, q.Text,
                q.Options, q.CorrectAnswer, q.Explanation, q.TopicId, q.SourceSectionId, q.FigureSvg, ImageFile: q.ImageFile), CentPractice.Json)
        }));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return attempt;
    }

    private static CentAdminExamDrafts.Section[] ReadySections(CentAdminExamDrafts.Draft draft)
    {
        var sections = draft.Template?.Sections;
        CentModule.Check(sections is { Length: > 0 } && sections.All(s => s.QuestionCount > 0 && s.DurationMinutes > 0),
            "ساختار آزمون تعیین سطح کامل نیست.", 409, "exam_not_ready");
        return sections!;
    }

    private static string Mode(string versionId) => CentAdminExamDrafts.HasProductId(versionId)
        ? $"d:{CentAdminExamDrafts.ProductId(versionId):N}"
        : throw new CentException(409, "configuration_changed", "شناسه نسخه آزمون تعیین سطح معتبر نیست.");
}
