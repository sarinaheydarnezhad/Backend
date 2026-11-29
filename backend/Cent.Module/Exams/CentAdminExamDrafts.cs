using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module.Exams;

internal static class CentAdminExamDrafts
{
    private const string IdPrefix = "custom-";
    internal static bool IsCustom(string id) => id.StartsWith(IdPrefix, StringComparison.OrdinalIgnoreCase);

    internal sealed record Draft(string Label, int? DurationMinutes, DraftQuestion[] Questions);
    internal sealed record DraftQuestion(Guid Id, Guid? BankQuestionId, string Text, string[] Options,
        int CorrectAnswer, string Explanation, string? FigureSvg = null);
    internal sealed record Input(Guid RequestId, int? Revision, string Label, int? DurationMinutes, QuestionInput[] Questions);
    internal sealed record QuestionInput(Guid Id, Guid? BankQuestionId, string? Text, string[]? Options, int? CorrectAnswer, string? Explanation);

    internal static void MapDrafts(RouteGroupBuilder admin)
    {
        var drafts = admin.MapGroup("/assessment-drafts").RequireAuthorization("CentAdmin:exams");
        drafts.MapPost("/", (Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(IdPrefix + input.RequestId.ToString("N"), input, true, actor, db, ct));
        drafts.MapPut("/{id}", (string id, Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) =>
            Save(id, input, false, actor, db, ct));
        drafts.MapDelete("/{id}", async (string id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var row = await Find(id, db, ct);
            db.ExamVersions.Remove(row);
            try { return await CentAdminManagement.Save(db, actor, "DELETE_CUSTOM_EXAM", Guid.Empty, ct); }
            catch (DbUpdateConcurrencyException) { throw Conflict(); }
        });
    }

    private static async Task<CentExamVersion> Find(string id, CentDbContext db, CancellationToken ct)
    {
        var row = IsCustom(id) ? await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id && v.Status == "DRAFT", ct) : null;
        return row ?? throw new CentException(404, "not_found", "پیش‌نویس آزمون پیدا نشد.");
    }

    private static async Task<IResult> Save(string id, Input input, bool create, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        CentModule.Check(create ? input.RequestId != Guid.Empty : input.Revision is > 0, "شناسه یا بازبینی پیش‌نویس معتبر نیست.");
        CentModule.Check(input.DurationMinutes is null or (>= 1 and <= 240), "زمان آزمون باید بین ۱ تا ۲۴۰ دقیقه باشد.");
        var label = CentAdminManagement.Required(input.Label, 120, "عنوان آزمون");
        CentModule.Check(input.Questions is { Length: >= 1 and <= 100 } &&
            input.Questions.All(q => q is not null && q.Id != Guid.Empty) &&
            input.Questions.Select(q => q.Id).Distinct().Count() == input.Questions.Length, "آزمون باید بین ۱ تا ۱۰۰ سؤال مجزا داشته باشد.");
        var row = create ? await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id, ct) : await Find(id, db, ct);
        if (create && row is not null) return Results.Ok(new { row.Id, row.Revision });
        if (!create && row!.Revision != input.Revision) throw Conflict();

        var previous = row is null ? new Dictionary<Guid, DraftQuestion>() :
            CentExamJson.Read<Draft>(row.DefinitionJson).Questions.ToDictionary(q => q.Id);
        var bankIds = input.Questions.Where(q => q.BankQuestionId.HasValue).Select(q => q.BankQuestionId!.Value).ToArray();
        CentModule.Check(bankIds.Distinct().Count() == bankIds.Length, "هر سؤال بانک فقط یک‌بار می‌تواند به آزمون اضافه شود.");
        var newBankIds = input.Questions.Where(q => q.BankQuestionId.HasValue &&
            (!previous.TryGetValue(q.Id, out var saved) || saved.BankQuestionId != q.BankQuestionId))
            .Select(q => q.BankQuestionId!.Value).ToArray();
        var bank = await db.Questions.AsNoTracking().Where(q => newBankIds.Contains(q.Id)).ToDictionaryAsync(q => q.Id, ct);

        var questions = new List<DraftQuestion>(input.Questions.Length);
        foreach (var q in input.Questions) {
            if (q.BankQuestionId is { } bankId) {
                if (previous.TryGetValue(q.Id, out var saved) && saved.BankQuestionId == bankId) {
                    questions.Add(saved);
                    continue;
                }
                if (!bank.TryGetValue(bankId, out var source))
                    throw new CentException(409, "question_unavailable", "یکی از سؤال‌های انتخاب‌شده دیگر در بانک سؤال نیست.");
                var options = CentExamJson.Read<string[]>(source.OptionsJson);
                ValidateAnswers(options, source.CorrectAnswer, 2, questions.Count + 1);
                questions.Add(new(q.Id, bankId, source.Text, options, source.CorrectAnswer, source.Explanation, source.FigureSvg));
            } else {
                var text = CentAdminManagement.Required(q.Text, 8000, $"متن سؤال {questions.Count + 1}");
                var explanation = q.Explanation?.Trim() ?? "";
                CentModule.Check(explanation.Length <= 8000, "توضیح پاسخ بیش از حد طولانی است.");
                ValidateAnswers(q.Options, q.CorrectAnswer, 3, questions.Count + 1);
                questions.Add(new(q.Id, null, text, q.Options!.Select(option => option.Trim()).ToArray(), q.CorrectAnswer!.Value, explanation));
            }
        }

        if (row is null) {
            row = new CentExamVersion { Id = id, ConfigurationRevision = id };
            db.ExamVersions.Add(row);
        } else {
            row.Revision++;
        }
        row.DefinitionJson = CentExamJson.Write(new Draft(label, input.DurationMinutes, questions.ToArray()));
        try { await CentAdminManagement.Save(db, actor, create ? "CREATE_CUSTOM_EXAM" : "EDIT_CUSTOM_EXAM", Guid.Empty, ct); }
        catch (DbUpdateConcurrencyException) { throw Conflict(); }
        catch (DbUpdateException) when (create) {
            var existing = await db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, ct);
            if (existing is null) throw;
            return Results.Ok(new { existing.Id, existing.Revision });
        }
        return Results.Ok(new { row.Id, row.Revision });
    }

    private static void ValidateAnswers(string[]? options, int? correctAnswer, int minimum, int position) =>
        CentModule.Check(options is not null && options.Length >= minimum && correctAnswer is >= 0 && correctAnswer < options.Length &&
            options.All(option => option is { Length: <= 1000 } && !string.IsNullOrWhiteSpace(option)),
            $"گزینه‌ها یا پاسخ صحیح سؤال {position} معتبر نیست.");

    private static CentException Conflict() =>
        new(409, "revision_conflict", "پیش‌نویس در پنجره دیگری تغییر کرده است. آن را دوباره باز کنید.");
}
