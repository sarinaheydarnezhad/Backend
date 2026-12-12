using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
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
    internal const string ActiveDiagnosticIndex = "UX_cent_exam_versions_active_diagnostic";
    private const string ArchiveDiagnosticMessage = "برای افزودن یا انتشار آزمون تعیین سطح جدید، ابتدا آزمون تعیین سطح فعال را بایگانی کنید.";
    internal sealed record ActiveDiagnostic(string Id, string Title);

    internal static bool IsCustom(string id) => id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);
    internal static bool IsTemplate(string id) => id.StartsWith(TemplatePrefix, StringComparison.OrdinalIgnoreCase);
    internal static bool ValidKind(string? kind) => kind is "diagnostic" or "simulator";
    internal static Guid ProductId(string id) => Guid.ParseExact(id[IdPrefix.Length..], "N");
    internal static bool HasProductId(string id) => IsCustom(id) && Guid.TryParseExact(id[IdPrefix.Length..], "N", out _);

    internal sealed record Section(string SubjectId, string? Topic, int QuestionCount, int DurationMinutes, Guid? TopicId = null);
    internal sealed record Template(string Kind, int Revision, Section[] Sections);
    internal sealed record Draft(string Label, int? DurationMinutes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DraftQuestion[]? Questions, Template? Template = null,
        long PriceRial = 0, long? DiscountPriceRial = null, bool SubscriptionOnly = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? QuestionIds = null);
    private sealed record CustomLayout(Template? Template);

    internal static Draft ReadDraft(CentExamVersion row)
    {
        if (row.Title is null) {
            var legacy = CentExamJson.Read<Draft>(row.DefinitionJson);
            return legacy with { SubscriptionOnly = row.SubscriptionOnly ?? legacy.SubscriptionOnly };
        }
        var template = row.TemplateRevision is null ? CentExamJson.Read<CustomLayout>(row.DefinitionJson).Template : null;
        if (template is not null && row.ExamKind is { } kind) template = template with { Kind = kind };
        return new(row.Title, row.DurationMinutes, null, template,
            row.StorePriceRial ?? 0, row.StoreDiscountPriceRial, row.SubscriptionOnly ?? false);
    }

    private static void SetDraftDefinition(CentExamVersion row, Draft draft)
    {
        row.Title = draft.Label;
        row.DurationMinutes = null;
        row.TemplateRevision = draft.Template?.Revision;
        row.ExamKind = draft.Template?.Kind;
        row.SubscriptionOnly = draft.SubscriptionOnly;
        row.DefinitionJson = "{}";
    }

    internal static Task<CentExamVersionSection[]> LoadSections(CentDbContext db, string id, CancellationToken ct) =>
        db.Set<CentExamVersionSection>().AsNoTracking().Where(s => s.ExamVersionId == id)
            .OrderBy(s => s.Position).ToArrayAsync(ct);

    internal static async Task<Dictionary<string, int>> CountQuestionsBySubject(CentDbContext db, string id, CancellationToken ct)
    {
        var links = db.Set<CentExamVersionQuestion>().AsNoTracking().Where(q => q.ExamVersionId == id);
        var counts = await (from link in links join bank in db.Questions on link.QuestionId equals (Guid?)bank.Id
                            group bank by bank.Subject into subject
                            select new { Subject = subject.Key, Count = subject.Count() })
            .ToDictionaryAsync(row => row.Subject, row => row.Count, ct);
        var legacyQuestions = await links.Where(q => q.LegacyQuestionJson != null).Select(q => q.LegacyQuestionJson!).ToArrayAsync(ct);
        foreach (var legacy in legacyQuestions)
            if (CentExamJson.Read<DraftQuestion>(legacy).SubjectId is { } subject)
                counts[subject] = counts.GetValueOrDefault(subject) + 1;
        return counts;
    }

    private static async Task ReplaceSections(CentDbContext db, string id, Template template, bool defaults, CancellationToken ct)
    {
        await db.Set<CentExamVersionSection>().Where(s => s.ExamVersionId == id).ExecuteDeleteAsync(ct);
        db.AddRange(template.Sections.Select((section, position) => new CentExamVersionSection {
            ExamVersionId = id, Position = position, SubjectId = section.SubjectId, DurationMinutes = section.DurationMinutes,
            Topic = section.Topic, TopicId = section.TopicId, RequiredQuestionCount = defaults ? section.QuestionCount : null
        }));
    }

    private static Section ReadSection(CentExamVersionSection section) =>
        new(section.SubjectId, section.Topic, section.RequiredQuestionCount ?? 0, section.DurationMinutes, section.TopicId);

    private static async Task<Template?> ReadLayout(CentExamVersion row, Draft draft,
        Func<string, CancellationToken, Task<CentExamVersionSection[]>> loadSections, CancellationToken ct)
    {
        if (row.TemplateRevision is not { } revision) return draft.Template;
        var sections = await loadSections(row.Id, ct);
        return new Template(row.ExamKind!, revision, sections.Select(ReadSection).ToArray());
    }

    private static Draft WithCounts(Draft draft, Template? layout, IReadOnlyDictionary<string, int> counts) =>
        layout is null ? draft : draft with {
            DurationMinutes = layout.Sections.Sum(s => s.DurationMinutes),
            Template = layout with { Sections = layout.Sections.Select(s => s with {
                QuestionCount = counts.GetValueOrDefault(s.SubjectId)
            }).ToArray() }
        };

    internal static async Task<Draft> LoadSummary(CentExamVersion row,
        Func<string, CancellationToken, Task<CentExamVersionSection[]>> loadSections,
        Func<string, CancellationToken, Task<Dictionary<string, int>>> countQuestions, CancellationToken ct)
    {
        var draft = ReadDraft(row);
        if (row.Title is null) return draft;
        var layout = await ReadLayout(row, draft, loadSections, ct);
        return WithCounts(draft, layout, await countQuestions(row.Id, ct));
    }

    internal static Task<CentExamVersionQuestion[]> LoadLinks(CentDbContext db, string id, CancellationToken ct) =>
        db.Set<CentExamVersionQuestion>().AsNoTracking().Where(q => q.ExamVersionId == id)
            .OrderBy(q => q.Position).ToArrayAsync(ct);

    private static async Task ReplaceLinks(CentDbContext db, string id, DraftQuestion[] questions, CancellationToken ct)
    {
        await db.Set<CentExamVersionQuestion>().Where(q => q.ExamVersionId == id).ExecuteDeleteAsync(ct);
        db.AddRange(questions.Select((q, position) => new CentExamVersionQuestion {
            ExamVersionId = id, Position = position, QuestionId = q.Id
        }));
    }

    internal static async Task<Draft> LoadDraft(CentExamVersion row,
        Func<string, CancellationToken, Task<CentExamVersionSection[]>> loadSections,
        Func<string, CancellationToken, Task<CentExamVersionQuestion[]>> loadLinks,
        Func<Guid[], CancellationToken, Task<CentQuestion[]>> loadBank, CancellationToken ct)
    {
        var draft = ReadDraft(row);
        if (row.Title is null) return await Resolve(draft, loadBank, ct);
        var links = await loadLinks(row.Id, ct);
        var bank = (await loadBank(links.Select(link => link.QuestionId).OfType<Guid>().Distinct().ToArray(), ct))
            .ToDictionary(q => q.Id);
        var questions = links.Select(link => {
            if (link.QuestionId is { } id && bank.TryGetValue(id, out var q)) return FromBank(q);
            if (link.LegacyQuestionJson is { } legacy) return CentExamJson.Read<DraftQuestion>(legacy);
            throw new CentException(409, "question_unavailable", "سؤال آزمون در بانک پیدا نشد.");
        }).ToArray();
        var layout = await ReadLayout(row, draft, loadSections, ct);
        var counts = questions.Where(q => q.SubjectId != null).GroupBy(q => q.SubjectId!)
            .ToDictionary(g => g.Key, g => g.Count());
        return WithCounts(draft with { Questions = questions }, layout, counts);
    }

    internal static Task<Draft> LoadDraft(CentExamVersion row, CentDbContext db, CancellationToken ct) =>
        LoadDraft(row, (id, token) => LoadSections(db, id, token), (id, token) => LoadLinks(db, id, token),
            (ids, token) => LoadBank(db, ids, token), ct);

    private static DraftQuestion FromBank(CentQuestion q) => new(q.Id, q.Id, q.Text, CentExamJson.Read<string[]>(q.OptionsJson),
        q.CorrectAnswer, q.Explanation, q.FigureSvg, q.Subject, q.TopicId, q.Topic, q.Difficulty, q.SourceSectionId, q.ImageFile);

    internal static (long Price, long? Discount) StorePrice(CentExamVersion version, Draft draft) =>
        version.StorePriceRial is { } price ? (price, version.StoreDiscountPriceRial) : (draft.PriceRial, draft.DiscountPriceRial);
    internal sealed record DraftQuestion(Guid Id, Guid? BankQuestionId, string Text, string[] Options,
        int CorrectAnswer, string Explanation, string? FigureSvg = null, string? SubjectId = null, Guid? TopicId = null,
        string Topic = "", string Difficulty = "medium", Guid? SourceSectionId = null, string? ImageFile = null);
    internal sealed record Selection(string SubjectId, Guid[] QuestionIds);
    internal sealed record Input(Guid RequestId, int? Revision, string Label, string Kind, int TemplateRevision, Selection[] Sections);
    internal sealed record PriceInput(int Revision, long PriceRial, long? DiscountPriceRial, bool SubscriptionOnly,
        bool PackageOnly = false);
    internal sealed record QuestionEdit(string Scope, Guid? CopyId, string Text, string[] Options,
        int CorrectAnswer, string Explanation, string? ExamId, int? Revision, QuestionImageInput? Image = null);

    internal static void MapDrafts(RouteGroupBuilder admin)
    {
        var templates = admin.MapGroup("/assessment-templates").RequireAuthorization("CentAdmin:exams");
        templates.MapGet("/", async (CentDbContext db, CancellationToken ct) =>
            Results.Ok(new[] { await LoadTemplate("diagnostic", db, ct), await LoadTemplate("simulator", db, ct) }));
        templates.MapPut("/{kind}", SaveTemplate);

        var drafts = admin.MapGroup("/assessment-drafts").RequireAuthorization("CentAdmin:exams");
        drafts.MapGet("/active-diagnostic", async (CentDbContext db, CancellationToken ct) =>
            Results.Ok(new { active = await FindActiveDiagnostic(db, ct) }));
        drafts.MapPost("/preview", async (Input input, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Build(input, db, ct)));
        drafts.MapPost("/excel/preview", async (HttpContext http, CentDbContext db, CancellationToken ct) => {
            var (input, files) = await ReadExcelRequest(http, ct);
            return Results.Ok((await BuildExcel(input, files, db, ct)).Draft);
        });
        drafts.MapPost("/excel", async (HttpContext http, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var (input, files) = await ReadExcelRequest(http, ct);
            return await Save(IdPrefix + input.RequestId.ToString("N"), input, true, actor, db, ct, files);
        });
        drafts.MapPost("/", (Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(IdPrefix + input.RequestId.ToString("N"), input, true, actor, db, ct));
        drafts.MapPut("/{id}", (string id, Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(id, input, false, actor, db, ct));
        drafts.MapPost("/{id}/publish", Publish);
        drafts.MapPut("/{id}/pricing", UpdateSimulatorPricing);
        drafts.MapPost("/{id}/archive", Archive);
        drafts.MapPost("/{id}/unarchive", Unarchive);
        drafts.MapPut("/questions/{id:guid}", EditQuestion);
        drafts.MapDelete("/{id}", async (string id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var row = await Find(id, db, ct);
            CentModule.Check(row.Status == "DRAFT", "فقط پیش‌نویس قابل حذف است.", 409);
            db.ExamVersions.Remove(row);
            return await SaveChange(db, actor, "DELETE_CUSTOM_EXAM", ct);
        });
    }

    internal static async Task<ActiveDiagnostic?> FindActiveDiagnostic(CentDbContext db, CancellationToken ct)
    {
        var current = await FindActiveDiagnosticVersion(db, ct);
        return current is null ? null : new ActiveDiagnostic(current.Id, ReadDraft(current).Label);
    }

    internal static async Task<CentExamVersion?> FindActiveDiagnosticVersion(CentDbContext db, CancellationToken ct)
    {
        var active = db.ExamVersions.AsNoTracking()
            .Where(v => v.Id.StartsWith(IdPrefix) && v.Status == "PUBLISHED" && v.AvailableForNewStarts);
        var current = await active.Where(v => v.ExamKind == "diagnostic").OrderBy(v => v.Id).FirstOrDefaultAsync(ct);
        if (current is not null) return current;

        var legacy = await active.Where(v => v.ExamKind == null).OrderBy(v => v.Id).ToArrayAsync(ct);
        return legacy.FirstOrDefault(v => ReadDraft(v).Template?.Kind == "diagnostic");
    }

    private static CentException ActiveDiagnosticConflict() =>
        new(409, "active_diagnostic_exists", ArchiveDiagnosticMessage);

    private static async Task<IResult> EditQuestion(Guid id, QuestionEdit input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var copy = input.Scope == "copy";
        CentModule.Check(input.Scope is "copy" or "shared" && (!copy || input.CopyId is { } copyId && copyId != Guid.Empty && copyId != id),
            "دامنه تغییر سؤال معتبر نیست.");
        var text = CentAdminManagement.Required(input.Text, 8000, "متن سؤال");
        CentModule.Check(input.Explanation is { Length: <= 8000 } && input.Options is { Length: >= 3 } &&
            input.Options.All(option => option is { Length: <= 1000 } && !string.IsNullOrWhiteSpace(option)) &&
            input.Options.Select(option => option.Trim()).Distinct(StringComparer.Ordinal).Count() == input.Options.Length &&
            input.CorrectAnswer >= 0 && input.CorrectAnswer < input.Options.Length,
            "حداقل سه گزینه متفاوت و یک گزینه صحیح لازم است.");
        var options = input.Options.Select(option => option.Trim()).ToArray();
        var optionsJson = CentExamJson.Write(options);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var exam = input.ExamId is null ? null : IsCustom(input.ExamId)
            ? await Find(input.ExamId, db, ct)
            : await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == input.ExamId, ct) ?? throw Conflict();
        var officialReleaseId = exam is not null && !IsCustom(exam.Id) ? exam.ContentReleaseId ?? throw Conflict() : null;
        var versionQuestions = db.Set<CentExamVersionQuestion>();
        var storedLinks = exam is { Title: not null } && officialReleaseId is null
            ? versionQuestions.Where(q => q.ExamVersionId == exam.Id) : null;
        if (exam is not null && (exam.Status is not ("DRAFT" or "PUBLISHED") || !copy && exam.Revision != input.Revision)) throw Conflict();
        var source = await db.Questions.SingleOrDefaultAsync(q => q.Id == id, ct)
            ?? throw new CentException(404, "not_found", "سؤال در بانک پیدا نشد.");
        var imageFile = CentQuestionImages.Apply(source.ImageFile, input.Image);
        var releaseQuestions = db.Set<CentExamReleaseQuestion>();
        var isOfficialQuestion = await releaseQuestions.AnyAsync(q => q.QuestionId == id, ct);
        if (officialReleaseId is not null && !await releaseQuestions.AnyAsync(q => q.ReleaseId == officialReleaseId &&
                (q.QuestionId == id || copy && q.QuestionId == input.CopyId), ct)) throw Conflict();
        CentModule.Check((officialReleaseId is null && (copy || !isOfficialQuestion)) || options.Length == 5,
            "سؤال آزمون رسمی باید دقیقاً پنج گزینه داشته باشد.");
        CentModule.Check(ValidKind(source.Kind) || officialReleaseId is not null, "کاربرد این سؤال با آزمون قابل ویرایش سازگار نیست.", 409);
        var row = source;
        var revision = exam?.Revision;
        if (copy) {
            var newId = input.CopyId!.Value;
            var existing = await db.Questions.AsNoTracking().SingleOrDefaultAsync(q => q.Id == newId, ct);
            if (existing is not null) {
                CentModule.Check(existing.ImportKey is null && !existing.Active && existing.Subject == source.Subject &&
                    existing.TopicId == source.TopicId && existing.Kind == source.Kind && existing.Text == text &&
                    existing.OptionsJson == optionsJson && existing.CorrectAnswer == input.CorrectAnswer && existing.Explanation == input.Explanation &&
                    (input.Image is null || existing.ImageFile == imageFile),
                    "شناسه نسخه سؤال قبلاً استفاده شده است.", 409);
                if (officialReleaseId is not null) {
                    if (!await releaseQuestions.AnyAsync(q => q.ReleaseId == officialReleaseId && q.QuestionId == newId, ct)) throw Conflict();
                } else if (storedLinks is not null) {
                    if (!await storedLinks.AnyAsync(q => q.QuestionId == newId, ct)) throw Conflict();
                } else if (exam is not null && exam.Revision != input.Revision &&
                    References(CentExamJson.Read<Draft>(exam.DefinitionJson))?.Contains(newId) != true) throw Conflict();
                await tx.CommitAsync(ct);
                return Results.Ok(new { existing.Id, revision = exam?.Revision, existing.ImageFile });
            }
            if (exam is not null && exam.Revision != input.Revision) throw Conflict();
            row = new CentQuestion { Id = newId, Subject = source.Subject, Topic = source.Topic, TopicId = source.TopicId,
                Difficulty = source.Difficulty, Kind = source.Kind, FigureSvg = source.FigureSvg, Active = false };
            db.Questions.Add(row);
            if (storedLinks is not null && !await storedLinks.AnyAsync(q => q.QuestionId == id, ct)) throw Conflict();
            if (exam is not null && officialReleaseId is null && storedLinks is null) {
                var draft = CentExamJson.Read<Draft>(exam.DefinitionJson);
                var ids = References(draft);
                if (ids?.Contains(id) != true) throw Conflict();
                var remaining = ids.Where(current => current != id).ToArray();
                CentModule.Check(draft.QuestionIds is not null ||
                    await db.Questions.CountAsync(q => remaining.Contains(q.Id), ct) == remaining.Length,
                    "بعضی از سؤال‌های قدیمی این آزمون به بانک متصل نیستند.", 409, "question_unavailable");
                var json = CentExamJson.Write(draft with { Questions = null, QuestionIds = ids.Select(current => current == id ? newId : current).ToArray() });
                // This operation changes only the bank reference and the optimistic revision.
                var changed = await db.ExamVersions.Where(v => v.Id == exam.Id && v.Revision == exam.Revision)
                    .ExecuteUpdateAsync(set => set.SetProperty(v => v.DefinitionJson, json).SetProperty(v => v.Revision, v => v.Revision + 1), ct);
                if (changed != 1) throw Conflict();
                revision++;
            }
        }
        row.ImageFile = imageFile;
        row.Text = text; row.OptionsJson = optionsJson; row.CorrectAnswer = input.CorrectAnswer; row.Explanation = input.Explanation;
        CentAdminEndpoints.Audit(db, actor, copy ? "COPY_EXAM_QUESTION" : "UPDATE_SHARED_EXAM_QUESTION", row.Id);
        await db.SaveChangesAsync(ct);
        if (copy && (officialReleaseId is not null || storedLinks is not null)) {
            var changed = officialReleaseId is not null
                ? await releaseQuestions.Where(q => q.ReleaseId == officialReleaseId && q.QuestionId == id)
                    .ExecuteUpdateAsync(set => set.SetProperty(q => q.QuestionId, row.Id), ct)
                : await storedLinks!.Where(q => q.QuestionId == id).ExecuteUpdateAsync(set => set.SetProperty(q => q.QuestionId, row.Id), ct);
            if (changed == 0) throw Conflict();
            changed = await db.ExamVersions.Where(v => v.Id == exam!.Id && v.Revision == exam.Revision)
                .ExecuteUpdateAsync(set => set.SetProperty(v => v.Revision, v => v.Revision + 1), ct);
            if (changed != 1) throw Conflict();
            revision++;
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { row.Id, revision, row.ImageFile });
    }

    internal static Guid[]? References(Draft draft) => draft.QuestionIds ??
        (draft.Questions is { } questions && questions.All(q => q.BankQuestionId.HasValue)
            ? questions.Select(q => q.BankQuestionId!.Value).ToArray() : null);

    internal static async Task<Draft> Resolve(Draft draft, Func<Guid[], CancellationToken, Task<CentQuestion[]>> load, CancellationToken ct)
    {
        var ids = draft.QuestionIds?.Select(id => (Guid?)id).ToArray() ?? draft.Questions?.Select(q => q.BankQuestionId).ToArray();
        if (ids is null) return draft;
        var bank = (await load(ids.OfType<Guid>().Distinct().ToArray(), ct)).ToDictionary(q => q.Id);
        var questions = ids.Select((id, position) => {
            if (id is { } questionId && bank.TryGetValue(questionId, out var q)) return FromBank(q);
            return draft.Questions?[position] ?? throw new CentException(409, "question_unavailable", "سؤال آزمون در بانک پیدا نشد.");
        }).ToArray();
        return draft with { Questions = questions };
    }

    internal static Task<CentQuestion[]> LoadBank(CentDbContext db, Guid[] ids, CancellationToken ct) =>
        db.Questions.AsNoTracking().Where(q => ids.Contains(q.Id)).ToArrayAsync(ct);

    internal static async Task<bool> IsReferenced(Guid id, CentDbContext db, CancellationToken ct)
    {
        if (await db.Set<CentExamReleaseQuestion>().AnyAsync(q => q.QuestionId == id, ct)) return true;
        if (await db.Set<CentExamVersionQuestion>().AnyAsync(q => q.QuestionId == id, ct)) return true;
        var idText = id.ToString();
        var definitions = await db.ExamVersions.Where(v => v.Id.StartsWith(IdPrefix) && v.Title == null && v.DefinitionJson.Contains(idText))
            .Select(v => v.DefinitionJson).ToArrayAsync(ct);
        return definitions.Select(CentExamJson.Read<Draft>).Any(draft => References(draft)?.Contains(id) == true ||
            draft.Questions?.Any(q => q.BankQuestionId == id) == true);
    }

    private static async Task<Template> LoadTemplate(string kind, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(ValidKind(kind), "کاربرد آزمون معتبر نیست.");
        var row = await db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == TemplatePrefix + kind, ct);
        if (row is not null) return row.ExamKind is null ? CentExamJson.Read<Template>(row.DefinitionJson) :
            new Template(kind, row.Revision, (await LoadSections(db, row.Id, ct)).Select(ReadSection).ToArray());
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
        row.ExamKind = template.Kind;
        row.DefinitionJson = "{}";
        await ReplaceSections(db, id, template, defaults: true, ct);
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

    private static async Task<(Input Input, IFormFileCollection Files)> ReadExcelRequest(HttpContext http, CancellationToken ct)
    {
        var form = await CentQuestionImport.ReadForm(http, 24 * 1024 * 1024 + 65536, ct);
        CentModule.Check(form.Files.Count is > 0 and <= 20 && form.Files.Sum(file => file.Length) <= 24 * 1024 * 1024,
            "یک فایل اکسل برای هر بخش انتخاب کنید. حجم مجموع فایل‌ها نباید از ۲۴ مگابایت بیشتر باشد.");
        try {
            return (CentExamJson.Read<Input>(form["draft"].ToString()), form.Files);
        } catch (Exception ex) when (ex is JsonException or InvalidOperationException) {
            throw new CentException(400, "invalid_exam_import", "اطلاعات آزمون معتبر نیست.");
        }
    }

    private static async Task<(Draft Draft, CentQuestion[] Questions)> BuildExcel(Input input, IFormFileCollection files, CentDbContext db, CancellationToken ct)
    {
        var label = CentAdminManagement.Required(input.Label, 120, "عنوان آزمون");
        var template = await LoadTemplate(input.Kind, db, ct);
        CentModule.Check(input.RequestId != Guid.Empty && template.Revision == input.TemplateRevision,
            "ساختار آزمون تغییر کرده است. فرم را دوباره باز کنید.", 409);
        CheckSelections(template, input.Sections);
        var titles = await ValidateCourseLinks(template.Sections, db, ct);
        var uploads = new Dictionary<string, IFormFile>(StringComparer.Ordinal);
        foreach (var file in files)
            CentModule.Check(titles.ContainsKey(file.Name) && uploads.TryAdd(file.Name, file), "فایل اکسل باید به یکی از بخش‌های آزمون تعلق داشته باشد.");

        var rows = new List<CentQuestion>();
        var selections = input.Sections.ToArray();
        for (var index = 0; index < template.Sections.Length; index++) {
            var section = template.Sections[index];
            if (!uploads.TryGetValue(section.SubjectId, out var file)) continue;
            var title = titles[section.SubjectId];
            List<CentQuestionImport.Entry> entries;
            List<CentQuestionImport.RowError> errors;
            try {
                (entries, errors, _) = await CentQuestionImport.ReadFile(file, $"exam-import:{input.RequestId:N}:{section.SubjectId}", ct,
                    new(section.SubjectId, input.Kind, section.Topic, section.TopicId));
            } catch (CentException ex) {
                throw new CentException(400, "invalid_exam_excel", $"{title} — {ex.Message}");
            }
            if (errors.Count == 0)
                CentModule.Check(selections[index].QuestionIds.Length + entries.Count == section.QuestionCount,
                    $"بخش {title} باید دقیقاً {section.QuestionCount} سؤال داشته باشد. {entries.Count} سؤال از اکسل و {selections[index].QuestionIds.Length} سؤال از بانک انتخاب شده است.");
            foreach (var entry in entries) {
                var question = entry.Input;
                if (question.Subject != section.SubjectId || question.Kind != input.Kind ||
                    (section.TopicId is { } topicId ? question.TopicId != topicId : section.Topic is not null && question.TopicId is null && question.Topic != section.Topic))
                    errors.Add(new(entry.Row, "درس، کاربرد یا مبحث سؤال با این بخش مطابقت ندارد."));
            }
            var resolved = errors.Count == 0 ? await CentQuestionImport.ResolveRows(entries, db, errors, ct) : [];
            if (section.TopicId is null && section.Topic is { } topic && errors.Count == 0) {
                foreach (var (question, entry) in resolved.Zip(entries))
                    if (question.Topic != topic) errors.Add(new(entry.Row, "مبحث سؤال با این بخش مطابقت ندارد."));
            }
            if (errors.Count != 0)
                throw new CentException(400, "invalid_exam_excel", $"{title} — " +
                    string.Join("\n", errors.OrderBy(error => error.Row).Take(20).Select(error => $"سطر {error.Row}: {error.Message}")) +
                    (errors.Count > 20 ? $"\n{errors.Count - 20} خطای دیگر" : ""));
            rows.AddRange(resolved);
            selections[index] = selections[index] with { QuestionIds = [.. selections[index].QuestionIds, .. resolved.Select(q => q.Id)] };
        }
        return (await Snapshot(label, template, selections, db, ct, rows), rows.ToArray());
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

    private static void CheckSelections(Template template, Selection[]? selected) =>
        CentModule.Check(selected is not null && selected.Length == template.Sections.Length &&
            selected.All(s => s is not null && s.QuestionIds is not null) &&
            selected.Select(s => s.SubjectId).SequenceEqual(template.Sections.Select(s => s.SubjectId)),
            "بخش‌های آزمون باید با ساختار انتخاب‌شده مطابقت داشته باشند.");

    private static async Task<Draft> Snapshot(string label, Template template, Selection[]? selected, CentDbContext db, CancellationToken ct,
        IReadOnlyCollection<CentQuestion>? imported = null)
    {
        CheckSelections(template, selected);
        var courseTitles = await ValidateCourseLinks(template.Sections, db, ct);
        var ids = new HashSet<Guid>();
        foreach (var (section, selection) in template.Sections.Zip(selected!)) {
            CentModule.Check(selection.QuestionIds.Length == section.QuestionCount,
                $"بخش {courseTitles[section.SubjectId]} باید دقیقاً {section.QuestionCount} سؤال داشته باشد.");
            CentModule.Check(selection.QuestionIds.All(id => id != Guid.Empty && ids.Add(id)),
                "هر سؤال بانک فقط یک بار می‌تواند به آزمون اضافه شود.");
        }
        var bank = await db.Questions.AsNoTracking().Where(q => ids.Contains(q.Id)).ToDictionaryAsync(q => q.Id, ct);
        if (imported is not null)
            foreach (var question in imported)
                CentModule.Check(bank.TryAdd(question.Id, question), "شناسه سؤال اکسل قبلاً در بانک ثبت شده است.", 409);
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
                    source.FigureSvg, source.Subject, source.TopicId, ImageFile: source.ImageFile));
            }
        }
        return new(label, template.Sections.Sum(s => s.DurationMinutes), questions.ToArray(), template);
    }

    private static async Task<IResult> Save(string id, Input input, bool create, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct,
        IFormFileCollection? files = null)
    {
        CentModule.Check(create ? input.RequestId != Guid.Empty : input.Revision is > 0, "شناسه یا بازبینی پیش‌نویس معتبر نیست.");
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var row = create ? await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id, ct) : await Find(id, db, ct);
        if (create && row is not null) return Results.Ok(new { row.Id, row.Revision });
        if (!create && (row!.Status != "DRAFT" || row.Revision != input.Revision)) throw Conflict();
        if (input.Kind == "diagnostic" && (row is null || (row.ExamKind ?? ReadDraft(row).Template?.Kind) != "diagnostic") &&
            await FindActiveDiagnostic(db, ct) is not null) throw ActiveDiagnosticConflict();
        Draft draft;
        if (files is null) draft = await Build(input, db, ct);
        else {
            var imported = await BuildExcel(input, files, db, ct);
            db.Questions.AddRange(imported.Questions);
            CentAdminEndpoints.Audit(db, actor, "IMPORT_EXAM_QUESTIONS_EXCEL", input.RequestId);
            await db.SaveChangesAsync(ct);
            draft = imported.Draft;
        }
        if (row is null) {
            row = new CentExamVersion { Id = id, ConfigurationRevision = id };
            db.ExamVersions.Add(row);
        } else {
            var previous = ReadDraft(row);
            var price = StorePrice(row, previous);
            draft = draft with { SubscriptionOnly = previous.SubscriptionOnly };
            row.StorePriceRial = price.Price;
            row.StoreDiscountPriceRial = price.Discount;
            row.Revision++;
        }
        SetDraftDefinition(row, draft);
        await ReplaceSections(db, id, draft.Template!, defaults: false, ct);
        await ReplaceLinks(db, id, draft.Questions!, ct);
        try { await SaveChange(db, actor, create ? "CREATE_CUSTOM_EXAM" : "EDIT_CUSTOM_EXAM", ct); }
        catch (DbUpdateException) when (create) {
            await tx.RollbackAsync(ct);
            var existing = await db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, ct);
            if (existing is null) throw;
            return Results.Ok(new { existing.Id, existing.Revision });
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { row.Id, row.Revision });
    }

    private static async Task<IResult> Publish(string id, PriceInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
        var row = await Find(id, db, ct);
        if (row.Status == "PUBLISHED") return Results.Ok(new { row.Id, row.Status, row.Revision });
        if (row.Status != "DRAFT" || row.Revision != input.Revision) throw Conflict();
        if ((row.ExamKind ?? ReadDraft(row).Template?.Kind) == "diagnostic" &&
            await FindActiveDiagnostic(db, ct) is not null) throw ActiveDiagnosticConflict();
        var draft = await LoadDraft(row, db, ct);
        ValidateAccess(input, draft.Template?.Kind);
        CentModule.Check(draft.Template is { Sections.Length: > 0 } && draft.Template.Sections.All(s => s.QuestionCount > 0),
            "ابتدا برای هر بخش آزمون سؤال انتخاب کنید.", 409);
        var template = draft.Template!;
        var checkedDraft = await Snapshot(draft.Label, template, template.Sections.Select(s => new Selection(s.SubjectId,
            draft.Questions!.Where(q => q.SubjectId == s.SubjectId).Select(q => q.Id).ToArray())).ToArray(), db, ct);
        SetDraftDefinition(row, draft with { SubscriptionOnly = input.SubscriptionOnly });
        await ReplaceSections(db, id, template, defaults: false, ct);
        await ReplaceLinks(db, id, checkedDraft.Questions!, ct);
        SetPricing(row, input);
        await SetProduct(db, id, draft.Label, input.PriceRial, input.DiscountPriceRial, ct);
        row.Status = "PUBLISHED";
        row.AvailableForNewStarts = true;
        row.Revision++;
        try { await SaveChange(db, actor, "PUBLISH_CUSTOM_EXAM", ct); }
        catch (DbUpdateException e) when (e.InnerException is Microsoft.Data.SqlClient.SqlException sql &&
            (sql.Number is 2601 or 2627) && sql.Message.Contains(ActiveDiagnosticIndex, StringComparison.Ordinal)) {
            throw ActiveDiagnosticConflict();
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { row.Id, row.Status, row.Revision });
    }

    private static async Task<IResult> UpdateSimulatorPricing(string id, PriceInput input, ClaimsPrincipal actor,
        CentDbContext db, CancellationToken ct)
    {
        var row = await Find(id, db, ct);
        if (row.Status is not ("DRAFT" or "PUBLISHED") || row.Revision != input.Revision) throw Conflict();
        var draft = ReadDraft(row);
        var kind = row.ExamKind ?? draft.Template?.Kind;
        CentModule.Check(kind == "simulator" && HasProductId(id), "این آزمون قابل قیمت‌گذاری نیست.", 409);
        ValidateAccess(input, kind);
        if (row.Status == "PUBLISHED")
            await SetProduct(db, id, draft.Label, input.PriceRial, input.DiscountPriceRial, ct);
        SetPricing(row, input);
        row.Revision++;
        await SaveChange(db, actor, "UPDATE_SIMULATOR_ACCESS", ct);
        return Results.Ok(new { row.Revision });
    }

    private static void ValidateAccess(PriceInput input, string? kind)
    {
        CentModule.Check(!input.PackageOnly || (kind == "simulator" && !input.SubscriptionOnly),
            "روش دسترسی آزمون معتبر نیست.");
        ValidatePrice(input.PriceRial, input.DiscountPriceRial, input.SubscriptionOnly || input.PackageOnly);
    }

    private static void SetPricing(CentExamVersion row, PriceInput input)
    {
        row.StorePriceRial = input.PriceRial;
        row.StoreDiscountPriceRial = input.DiscountPriceRial;
        row.SubscriptionOnly = input.SubscriptionOnly;
        row.PackageOnly = input.PackageOnly;
    }

    internal static void ValidatePrice(long price, long? discount, bool restricted) =>
        CentModule.Check(price is >= 0 and <= 2_000_000_000 && (!restricted || price == 0) &&
            (discount is null || discount > 0 && discount < price),
            "قیمت تک‌آزمون معتبر نیست. قیمت با تخفیف باید از قیمت اصلی کمتر باشد.");

    internal static async Task SetProduct(CentDbContext db, string id, string label, long price, long? discount, CancellationToken ct)
    {
        var product = await db.Products.SingleOrDefaultAsync(p => p.Id == ProductId(id), ct);
        CentModule.Check(product is null || product.Kind == PaidKind, "شناسه محصول آزمون تکراری است.", 409);
        if (price == 0) {
            if (product is not null) product.Active = false;
            return;
        }
        if (product is null) {
            product = new CentProduct { Id = ProductId(id), Kind = PaidKind };
            db.Products.Add(product);
        }
        product.Title = label;
        product.PriceRial = discount ?? price;
        product.Active = true;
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

    private static async Task<IResult> Unarchive(string id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var row = await Find(id, db, ct);
        CentModule.Check((row.ExamKind ?? ReadDraft(row).Template?.Kind) == "simulator",
            "خروج از بایگانی فقط برای آزمون شبیه‌ساز در دسترس است.", 409, "exam_unavailable");
        if (row.Status == "PUBLISHED" && row.AvailableForNewStarts)
            return Results.Ok(new { row.Id, row.Status, row.AvailableForNewStarts });
        CentModule.Check(row.Status == "ARCHIVED", "فقط آزمون بایگانی‌شده را می‌توان بازگرداند.", 409, "exam_unavailable");

        var draft = await LoadDraft(row, db, ct);
        CentExamAssembly.Ready(draft.Template is { Sections.Length: > 0 } &&
            draft.Questions is { Length: > 0 } && draft.Questions.All(q =>
                q.Options is { Length: > 0 } && q.CorrectAnswer >= 0 && q.CorrectAnswer < q.Options.Length));
        var definition = Definition(row, draft);
        CentExamAssembly.Assemble(actor.UserId(), Guid.NewGuid(), definition, Manifest(definition, draft),
            BankPolicy, DateTimeOffset.UtcNow, bankExam: true);

        var price = StorePrice(row, draft);
        await SetProduct(db, id, draft.Label, price.Price, price.Discount, ct);
        row.Status = "PUBLISHED";
        row.AvailableForNewStarts = true;
        row.Revision++;
        await SaveChange(db, actor, "UNARCHIVE_CUSTOM_EXAM", ct);
        return Results.Ok(new { row.Id, row.Status, row.AvailableForNewStarts });
    }

    internal static ExamDefinition Definition(CentExamVersion row, Draft draft) => new(row.Id, draft.Label, row.ConfigurationRevision,
        new(2000, 1, 1), new(9999, 12, 31), draft.Template!.Sections.Select((s, i) =>
            new ExamSectionDefinition(s.SubjectId, i + 1, s.SubjectId, s.QuestionCount, s.DurationMinutes * 60)).ToArray(),
        new(), SubmissionPolicyId: "expired-feedback-v1");

    internal static ExamContentManifest Manifest(ExamDefinition definition, Draft draft)
    {
        var questions = draft.Questions!.Select(q => {
            var options = q.Options.Select((text, index) => new ExamOption(index.ToString(System.Globalization.CultureInfo.InvariantCulture), text)).ToArray();
            return new ExamQuestion(q.Id, q.Id.ToString("N"), q.SubjectId!, q.TopicId ?? Guid.Empty,
                "", q.Text, options, options[q.CorrectAnswer].Id, q.Explanation, Media: q.FigureSvg, ImageFile: q.ImageFile);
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
