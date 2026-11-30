using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module.Exams;

internal static class CentAdminExamDrafts
{
    private const string IdPrefix = "custom-";
    private const string TemplatePrefix = "exam-template-";
    internal const string TemplateStatus = "TEMPLATE";
    internal const string PaidKind = "EXAM_ATTEMPT";
    internal const string BankPolicy = "admin-bank-v1";

    internal static bool IsCustom(string id) => id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);
    internal static bool IsTemplate(string id) => id.StartsWith(TemplatePrefix, StringComparison.OrdinalIgnoreCase);
    internal static bool ValidKind(string? kind) => kind is "diagnostic" or "simulator";
    internal static Guid ProductId(string id) => Guid.ParseExact(id[IdPrefix.Length..], "N");
    internal static bool HasProductId(string id) => IsCustom(id) && Guid.TryParseExact(id[IdPrefix.Length..], "N", out _);

    internal sealed record Section(string SubjectId, string? Topic, int QuestionCount, int DurationMinutes, Guid? TopicId = null);
    internal sealed record Template(string Kind, int Revision, Section[] Sections);
    internal sealed record Draft(string Label, int? DurationMinutes, DraftQuestion[] Questions, Template? Template = null,
        long PriceRial = 0, long? DiscountPriceRial = null, bool SubscriptionOnly = false);
    internal sealed record DraftQuestion(Guid Id, Guid? BankQuestionId, string Text, string[] Options,
        int CorrectAnswer, string Explanation, string? FigureSvg = null, string? SubjectId = null, Guid? TopicId = null);
    internal sealed record Selection(string SubjectId, Guid[] QuestionIds);
    internal sealed record Input(Guid RequestId, int? Revision, string Label, string Kind, int TemplateRevision, Selection[] Sections);
    internal sealed record PriceInput(int Revision, long PriceRial, long? DiscountPriceRial, bool SubscriptionOnly);

    internal static void MapDrafts(RouteGroupBuilder admin)
    {
        var templates = admin.MapGroup("/assessment-templates").RequireAuthorization("CentAdmin:exams");
        templates.MapGet("/", async (CentDbContext db, CancellationToken ct) =>
            Results.Ok(new[] { await LoadTemplate("diagnostic", db, ct), await LoadTemplate("simulator", db, ct) }));
        templates.MapPut("/{kind}", SaveTemplate);

        var drafts = admin.MapGroup("/assessment-drafts").RequireAuthorization("CentAdmin:exams");
        drafts.MapPost("/preview", async (Input input, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Build(input, db, ct)));
        drafts.MapPost("/", (Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(IdPrefix + input.RequestId.ToString("N"), input, true, actor, db, ct));
        drafts.MapPut("/{id}", (string id, Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(id, input, false, actor, db, ct));
        drafts.MapPost("/{id}/publish", Publish);
        drafts.MapPost("/{id}/archive", Archive);
        drafts.MapDelete("/{id}", async (string id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var row = await Find(id, db, ct);
            CentModule.Check(row.Status == "DRAFT", "فقط پیش‌نویس قابل حذف است.", 409);
            db.ExamVersions.Remove(row);
            return await SaveChange(db, actor, "DELETE_CUSTOM_EXAM", ct);
        });
    }

    private static async Task<Template> LoadTemplate(string kind, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(ValidKind(kind), "کاربرد آزمون معتبر نیست.");
        var row = await db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == TemplatePrefix + kind, ct);
        if (row is not null) return CentExamJson.Read<Template>(row.DefinitionJson);
        var sections = kind == "simulator"
            ? CentExamBlueprints.Current.Sections.Select(s => new Section(s.SubjectId, null, s.QuestionCount, s.DurationSeconds / 60)).ToArray()
            : (await db.Courses.AsNoTracking().Where(c => c.Active).OrderBy(c => c.SortOrder).ThenBy(c => c.Code)
                .Select(c => c.Code).Take(1).ToArrayAsync(ct)).Select(code => new Section(code, null, 10, 30)).ToArray();
        return new(kind, 0, sections);
    }

    private static async Task<IResult> SaveTemplate(string kind, Template input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(ValidKind(kind) && kind == input.Kind, "کاربرد آزمون معتبر نیست.");
        CentModule.Check(input.Sections is { Length: > 0 and <= 20 } &&
            input.Sections.All(s => s is not null && !string.IsNullOrWhiteSpace(s.SubjectId) &&
                s.QuestionCount is > 0 and <= 100 && s.DurationMinutes is > 0 and <= 240 && (s.Topic?.Length ?? 0) <= 500) &&
            input.Sections.Select(s => s.SubjectId).Distinct().Count() == input.Sections.Length &&
            input.Sections.Sum(s => s.QuestionCount) <= 100,
            "درس‌های بخش‌ها باید متفاوت باشند. تعداد کل سؤال‌ها حداکثر ۱۰۰ و زمان هر بخش ۱ تا ۲۴۰ دقیقه است.");
        await ValidateCourseLinks(input.Sections, db, ct);
        var id = TemplatePrefix + kind;
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var row = await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id, ct);
        if (input.Revision != (row?.Revision ?? 0)) throw Conflict();
        var template = new Template(kind, input.Revision + 1, input.Sections.Select(s =>
            s with { Topic = string.IsNullOrWhiteSpace(s.Topic) ? null : s.Topic.Trim() }).ToArray());
        if (row is null) {
            row = new CentExamVersion { Id = id, ConfigurationRevision = id, Status = TemplateStatus };
            db.ExamVersions.Add(row);
        }
        row.Revision = template.Revision;
        row.DefinitionJson = CentExamJson.Write(template);
        await SaveChange(db, actor, "SAVE_EXAM_TEMPLATE", ct);
        await transaction.CommitAsync(ct);
        return Results.Ok(template);
    }

    private static async Task<CentExamVersion> Find(string id, CentDbContext db, CancellationToken ct)
    {
        var row = IsCustom(id) ? await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id, ct) : null;
        return row ?? throw new CentException(404, "not_found", "آزمون پیدا نشد.");
    }

    private static async Task<Draft> Build(Input input, CentDbContext db, CancellationToken ct)
    {
        var label = CentAdminManagement.Required(input.Label, 120, "عنوان آزمون");
        var template = await LoadTemplate(input.Kind, db, ct);
        CentModule.Check(template.Revision == input.TemplateRevision, "ساختار آزمون تغییر کرده است. فرم را دوباره باز کنید.", 409);
        return await Snapshot(label, template, input.Sections, db, ct);
    }

    private static async Task<Dictionary<string, string>> ValidateCourseLinks(Section[] sections, CentDbContext db, CancellationToken ct)
    {
        var codes = sections.Select(s => s.SubjectId).ToArray();
        var courses = await db.Courses.AsNoTracking().Where(c => c.Active && codes.Contains(c.Code))
            .ToDictionaryAsync(c => c.Code, c => c.Title, ct);
        CentModule.Check(codes.All(courses.ContainsKey), "یکی از درس‌های ساختار آزمون معتبر یا فعال نیست.");
        var topicIds = sections.Where(s => s.TopicId.HasValue).Select(s => s.TopicId!.Value).ToArray();
        if (topicIds.Length > 0) {
            var topics = await db.Topics.AsNoTracking().Where(t => topicIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
            CentModule.Check(sections.All(s => s.TopicId is null || topics.TryGetValue(s.TopicId.Value, out var topic) && topic.CourseCode == s.SubjectId),
                "موضوع با درس انتخاب‌شده سازگار نیست.");
        }
        return courses;
    }

    private static async Task<Draft> Snapshot(string label, Template template, Selection[]? selected, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(selected is not null && selected.Length == template.Sections.Length &&
            selected.All(s => s is not null && s.QuestionIds is not null) &&
            selected.Select(s => s.SubjectId).SequenceEqual(template.Sections.Select(s => s.SubjectId)),
            "بخش‌های آزمون باید با ساختار انتخاب‌شده مطابقت داشته باشند.");
        var courseTitles = await ValidateCourseLinks(template.Sections, db, ct);
        var ids = new HashSet<Guid>();
        foreach (var (section, selection) in template.Sections.Zip(selected!)) {
            CentModule.Check(selection.QuestionIds.Length == section.QuestionCount,
                $"بخش {courseTitles[section.SubjectId]} باید دقیقاً {section.QuestionCount} سؤال داشته باشد.");
            CentModule.Check(selection.QuestionIds.All(id => id != Guid.Empty && ids.Add(id)),
                "هر سؤال بانک فقط یک بار می‌تواند به آزمون اضافه شود.");
        }
        var bank = await db.Questions.AsNoTracking().Where(q => ids.Contains(q.Id)).ToDictionaryAsync(q => q.Id, ct);
        var questions = new List<DraftQuestion>(ids.Count);
        foreach (var (section, selection) in template.Sections.Zip(selected!)) {
            foreach (var id in selection.QuestionIds) {
                CentModule.Check(bank.TryGetValue(id, out var source) && source.Subject == section.SubjectId &&
                    source.Kind == template.Kind && (section.TopicId is { } topicId ? source.TopicId == topicId : section.Topic is null || source.Topic == section.Topic),
                    $"یکی از سؤال‌های بخش {courseTitles[section.SubjectId]} در بانک پیدا نشد یا کاربرد یا موضوع آن مطابقت ندارد.", 409, "question_unavailable");
                var options = CentExamJson.Read<string[]>(source!.OptionsJson);
                CentModule.Check(!string.IsNullOrWhiteSpace(source.Text) && options is { Length: >= 2 } &&
                    source.CorrectAnswer >= 0 && source.CorrectAnswer < options.Length &&
                    options.All(option => !string.IsNullOrWhiteSpace(option)) &&
                    options.Select(option => option.Trim()).Distinct(StringComparer.Ordinal).Count() == options.Length,
                    $"متن یا گزینه‌های یکی از سؤال‌های بخش {courseTitles[section.SubjectId]} معتبر نیست.");
                questions.Add(new(id, id, source.Text, options, source.CorrectAnswer, source.Explanation,
                    source.FigureSvg, source.Subject, source.TopicId));
            }
        }
        return new(label, template.Sections.Sum(s => s.DurationMinutes), questions.ToArray(), template);
    }

    private static async Task<IResult> Save(string id, Input input, bool create, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(create ? input.RequestId != Guid.Empty : input.Revision is > 0, "شناسه یا بازبینی پیش‌نویس معتبر نیست.");
        var row = create ? await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id, ct) : await Find(id, db, ct);
        if (create && row is not null) return Results.Ok(new { row.Id, row.Revision });
        if (!create && (row!.Status != "DRAFT" || row.Revision != input.Revision)) throw Conflict();
        var draft = await Build(input, db, ct);
        if (row is null) {
            row = new CentExamVersion { Id = id, ConfigurationRevision = id };
            db.ExamVersions.Add(row);
        } else {
            row.Revision++;
        }
        row.DefinitionJson = CentExamJson.Write(draft);
        try { await SaveChange(db, actor, create ? "CREATE_CUSTOM_EXAM" : "EDIT_CUSTOM_EXAM", ct); }
        catch (DbUpdateException) when (create) {
            var existing = await db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, ct);
            if (existing is null) throw;
            return Results.Ok(new { existing.Id, existing.Revision });
        }
        return Results.Ok(new { row.Id, row.Revision });
    }

    private static async Task<IResult> Publish(string id, PriceInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var row = await Find(id, db, ct);
        if (row.Status == "PUBLISHED") return Results.Ok(new { row.Id, row.Status });
        if (row.Status != "DRAFT" || row.Revision != input.Revision) throw Conflict();
        CentModule.Check(input.PriceRial is >= 0 and <= 2_000_000_000 && (!input.SubscriptionOnly || input.PriceRial == 0) &&
            (input.DiscountPriceRial is null || input.DiscountPriceRial > 0 && input.DiscountPriceRial < input.PriceRial),
            "قیمت فقط برای خرید تک‌آزمون قابل تنظیم است و قیمت تخفیف‌خورده باید از قیمت اصلی کمتر باشد.");
        var draft = CentExamJson.Read<Draft>(row.DefinitionJson);
        CentModule.Check(draft.Template is not null, "ابتدا سؤال‌ها را بر اساس ساختار آزمون انتخاب کنید.", 409);
        var template = draft.Template!;
        var checkedDraft = await Snapshot(draft.Label, template, template.Sections.Select(s => new Selection(s.SubjectId,
            draft.Questions.Where(q => q.SubjectId == s.SubjectId).Select(q => q.Id).ToArray())).ToArray(), db, ct);
        CentModule.Check(CentExamJson.Write(draft.Questions) == CentExamJson.Write(checkedDraft.Questions),
            "محتوای سؤال‌ها پس از ذخیره تغییر کرده است. برای مشاهده نسخه تازه، پیش‌نویس را دوباره ذخیره کنید.", 409);
        row.DefinitionJson = CentExamJson.Write(draft with { PriceRial = input.PriceRial, DiscountPriceRial = input.DiscountPriceRial,
            SubscriptionOnly = input.SubscriptionOnly });
        if (input.PriceRial > 0) db.Products.Add(new CentProduct {
            Id = ProductId(id), Title = draft.Label, Kind = PaidKind, PriceRial = input.DiscountPriceRial ?? input.PriceRial, Active = true
        });
        row.Status = "PUBLISHED";
        row.AvailableForNewStarts = true;
        row.Revision++;
        await SaveChange(db, actor, "PUBLISH_CUSTOM_EXAM", ct);
        return Results.Ok(new { row.Id, row.Status });
    }

    private static async Task<IResult> Archive(string id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var row = await Find(id, db, ct);
        CentModule.Check(row.Status is "PUBLISHED" or "ARCHIVED", "فقط آزمون منتشرشده قابل بایگانی است.", 409);
        if (row.Status == "ARCHIVED") return Results.Ok(new { row.Id, row.Status });
        var product = await db.Products.SingleOrDefaultAsync(p => p.Id == ProductId(id) && p.Kind == PaidKind, ct);
        if (product is not null) product.Active = false;
        row.Status = "ARCHIVED";
        row.AvailableForNewStarts = false;
        row.Revision++;
        await SaveChange(db, actor, "ARCHIVE_CUSTOM_EXAM", ct);
        return Results.Ok(new { row.Id, row.Status });
    }

    internal static ExamDefinition Definition(CentExamVersion row, Draft draft) => new(row.Id, draft.Label, row.ConfigurationRevision,
        new(2000, 1, 1), new(9999, 12, 31), draft.Template!.Sections.Select((s, i) =>
            new ExamSectionDefinition(s.SubjectId, i + 1, s.SubjectId, s.QuestionCount, s.DurationMinutes * 60)).ToArray(),
        new(), SubmissionPolicyId: "expired-feedback-v1");

    internal static ExamContentManifest Manifest(ExamDefinition definition, Draft draft)
    {
        var questions = draft.Questions.Select(q => {
            var options = q.Options.Select((text, index) => new ExamOption(index.ToString(System.Globalization.CultureInfo.InvariantCulture), text)).ToArray();
            return new ExamQuestion(q.Id, q.Id.ToString("N"), q.SubjectId!, q.TopicId ?? Guid.Empty,
                "", q.Text, options, options[q.CorrectAnswer].Id, q.Explanation, Media: q.FigureSvg);
        }).ToArray();
        return new(definition.ExamVersionId, null, questions, [], [],
            questions.Select(q => new ExamEligibility(q.QuestionRevisionId, q.SubjectId, "eligible")).ToArray());
    }

    private static async Task<IResult> SaveChange(CentDbContext db, ClaimsPrincipal actor, string action, CancellationToken ct)
    {
        try { return await CentAdminManagement.Save(db, actor, action, Guid.Empty, ct); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
    }

    private static CentException Conflict() =>
        new(409, "revision_conflict", "آزمون یا ساختار در پنجره دیگری تغییر کرده است. دوباره آن را باز کنید.");
}
