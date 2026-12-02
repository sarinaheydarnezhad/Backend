using System.Data;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

internal static class CentDocumentReplacement
{
    public sealed record Input(Guid DraftId, string Title, int SortOrder, CentAdminEndpoints.SectionInput[] Sections);
    internal const string StagePrefix = "STAGE_PDF:";
    private const string ApplyPrefix = "REPLACE_PDF:";
    internal static string StageAction(Guid targetId) => StagePrefix + targetId.ToString("N");

    // Only a completed replacement switches an imported lesson to PDF delivery.
    // Its source identity remains available for curriculum and access checks.
    internal static async Task<bool> UsesImportedHtml(CentDbContext db, CentDocument doc, CancellationToken ct) =>
        doc.SourceId is not null && doc.OriginalFileHash is null && !(await db.Pages.AnyAsync(p => p.DocumentId == doc.Id, ct) &&
            await db.Audit.AnyAsync(a => a.EntityId == doc.Id && a.Action.StartsWith(ApplyPrefix), ct));

    public static async Task CheckAllowed(CentDbContext db, CentDocument document, CancellationToken ct)
    {
        CentModule.Check(!await db.Audit.AnyAsync(a => a.EntityId == document.Id && a.Action.StartsWith(StagePrefix), ct),
            "این فایل پیش‌نویس جایگزینی است. ویرایش را از درس اصلی ادامه دهید.", 409, "replacement_draft");
        CentModule.Check(!await db.Notes.AnyAsync(x => x.DocumentId == document.Id, ct),
            "جایگزینی PDF ممکن نیست. دانشجویان برای این درس یادداشت ثبت کرده‌اند.", 409, "replacement_blocked");
        CentModule.Check(!await db.Progress.AnyAsync(x => x.DocumentId == document.Id, ct),
            "جایگزینی PDF ممکن نیست. این درس سابقه پیشرفت مطالعه دارد.", 409, "replacement_blocked");
    }

    public static async Task<IResult> Apply(Guid id, Input input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct)
    {
        var title = CentAdminManagement.Required(input.Title, 200, "عنوان درس");
        CentModule.Check(input.SortOrder is >= 0 and <= 10000 && input.DraftId != id, "پیش‌نویس یا ترتیب نمایش نامعتبر است.");
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var document = await CentAdminManagement.Find(db.Documents, id, "درس", ct);
        var action = $"{ApplyPrefix}{input.DraftId:N}";
        var draft = await db.Documents.SingleOrDefaultAsync(x => x.Id == input.DraftId, ct);
        if (draft is null && await db.Audit.AnyAsync(x => x.EntityId == id && x.Action == action, ct))
            return Results.Ok(document);
        var stageAction = StageAction(id);
        CentModule.Check(draft is { Published: false, SourceId: null } && draft.TrainingId == document.TrainingId &&
            await db.Audit.AnyAsync(a => a.EntityId == input.DraftId && a.Action == stageAction, ct),
            "پیش‌نویس PDF باید متعلق به همین آموزش باشد.", 409, "invalid_replacement_draft");
        await CheckAllowed(db, document, ct);
        var draftPages = db.Pages.Where(p => p.DocumentId == input.DraftId);
        CentModule.Check(await draftPages.CountAsync(p => p.Number >= 1 && p.Number <= draft!.PageCount, ct) == draft!.PageCount,
            "همه صفحات PDF جدید باید بارگذاری شوند.", 409, "replacement_incomplete");

        await db.Pages.Where(x => x.DocumentId == id).ExecuteDeleteAsync(ct);
        await db.Sections.Where(x => x.DocumentId == id).ExecuteDeleteAsync(ct);
        var copied = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO [cent_document_pages] ([DocumentId], [Number], [Image], [Width], [Height])
            SELECT {id}, [Number], [Image], [Width], [Height] FROM [cent_document_pages] WHERE [DocumentId] = {input.DraftId}
            """, ct);
        CentModule.Check(copied == draft!.PageCount, "صفحات PDF جدید کامل نیستند.", 409, "replacement_incomplete");
        await draftPages.ExecuteDeleteAsync(ct);
        await db.DocumentOriginals.Where(x => x.DocumentId == id).ExecuteDeleteAsync(ct);
        db.Documents.Remove(draft!);
        document.PageCount = draft.PageCount;
        document.OriginalFileHash = null;
        document.OriginalFileName = null;
        document.Title = title;
        document.SortOrder = input.SortOrder;
        CentAdminEndpoints.AddSections(db, document, input.Sections);
        CentAdminEndpoints.Audit(db, actor, action, id);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(document);
    }
}
