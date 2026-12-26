using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed class CentAccess(CentDbContext db, Microsoft.Extensions.Configuration.IConfiguration? configuration = null,
    Microsoft.Extensions.Hosting.IHostEnvironment? environment = null)
{
    public Guid[] LocalReviewDocuments(Guid user) => CentLocalDraftReview.Documents(user, configuration, environment);
    public async Task<HashSet<Guid>> ReviewedSources(Guid user, Guid training, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var releases = await (from a in db.Set<CentSubjectAccess>() join e in db.Entitlements on a.EntitlementId equals e.Id
            join c in db.Courses on a.SubjectId equals c.Code where a.UserId == user && c.TrainingId == training &&
            a.RevokedAt == null && e.RevokedAt == null && a.StartsAt <= now && (a.ExpiresAt == null || a.ExpiresAt > now) select a.ContentReleaseId).Distinct().ToListAsync(ct);
        var snapshots = await db.CurriculumRevisions.AsNoTracking().Where(r => releases.Contains(r.Id)).Select(r => r.PayloadJson).ToListAsync(ct);
        var reviewed = snapshots.Select(s => System.Text.Json.JsonSerializer.Deserialize<Curriculum.CurriculumRelease>(s, Curriculum.CurriculumReleases.Json)!)
            .SelectMany(r => r.Resources).Where(r => r.Kind == "lesson" && r.ReviewStatus is "academically-reviewed" or "agent-reviewed")
            .Select(r => Curriculum.CurriculumIdentity.Id("section:" + r.Key)).ToHashSet();
        var sections = await db.SourceSections.AsNoTracking().Where(s => db.Sources.Any(src => src.Id == s.SourceId &&
            db.Courses.Any(c => c.Code == src.CourseCode && c.TrainingId == training))).Select(s => new { s.Id, s.SourceId }).ToListAsync(ct);
        return sections.GroupBy(s => s.SourceId).Where(g => g.All(s => reviewed.Contains(s.Id))).Select(g => g.Key).ToHashSet();
    }
    private IQueryable<CentSubjectAccess> ActiveSubjectAccess(Guid userId)
    {
        var now = DateTimeOffset.UtcNow;
        return from a in db.Set<CentSubjectAccess>() join e in db.Entitlements on a.EntitlementId equals e.Id
            where a.UserId == userId && a.RevokedAt == null && e.RevokedAt == null &&
                a.StartsAt <= now && (a.ExpiresAt == null || a.ExpiresAt > now) select a;
    }

    public Task<bool> HasSubject(Guid userId, string subjectId, CancellationToken ct) =>
        ActiveSubjectAccess(userId).AnyAsync(a => a.SubjectId == subjectId, ct);

    internal Task<bool> HasPublishedCourseAccess(Guid userId, Guid trainingId, CancellationToken ct) =>
        (from a in ActiveSubjectAccess(userId) join c in db.Courses on a.SubjectId equals c.Code
            where c.TrainingId == trainingId && a.ContentReleaseId == CentSubjectCatalog.PublishedCourseContent
            select a.Id).AnyAsync(ct);
    public async Task<bool> HasSubscription(Guid userId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        return await db.Entitlements.AnyAsync(e => e.UserId == userId && e.Kind == "SUBSCRIPTION" &&
            e.RevokedAt == null && e.StartsAt <= now && e.ExpiresAt > now, ct);
    }

    public async Task<bool> CanRead(Guid userId, Guid trainingId, CancellationToken ct)
    {
        var training = await db.Trainings.AsNoTracking().SingleOrDefaultAsync(t => t.Id == trainingId && t.Published, ct);
        if (training is null) return false;
        var now = DateTimeOffset.UtcNow;
        var subject = await db.Courses.Where(c => c.TrainingId == trainingId).Select(c => c.Code).SingleOrDefaultAsync(ct);
        return (subject is not null && await HasSubject(userId, subject, ct)) || await db.Entitlements.AnyAsync(e => e.UserId == userId && e.RevokedAt == null && e.StartsAt <= now &&
            (e.ExpiresAt == null || e.ExpiresAt > now) &&
            ((e.Kind == "TRAINING" && e.TrainingId == trainingId) || (training.IncludedInSubscription && e.Kind == "SUBSCRIPTION")), ct);
    }

    public async Task<CentDocument> RequireDocument(Guid userId, Guid documentId, CancellationToken ct)
    {
        var review = LocalReviewDocuments(userId);
        var document = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == documentId && (d.Published || review.Contains(d.Id)), ct);
        CentModule.Check(document is not null, "این درس پیدا نشد.", 404);
        CentModule.Check(await CanRead(userId, document!.TrainingId, ct), "برای مطالعه این آموزش، خرید یا اشتراک فعال لازم است.", 403, "access_required");
        var now = DateTimeOffset.UtcNow;
        var legacy = await db.Entitlements.AnyAsync(e => e.UserId == userId && e.RevokedAt == null && e.StartsAt <= now &&
            (e.ExpiresAt == null || e.ExpiresAt > now) && ((e.Kind == "TRAINING" && e.TrainingId == document.TrainingId) ||
            (e.Kind == "SUBSCRIPTION" && db.Trainings.Any(t => t.Id == document.TrainingId && t.IncludedInSubscription))), ct);
        if (!legacy && !review.Contains(document.Id) && !await HasPublishedCourseAccess(userId, document.TrainingId, ct)) {
            // Existing release-scoped orders retain their original document access.
            var sources = await ReviewedSources(userId, document.TrainingId, ct);
            CentModule.Check(document.SourceId is { } source && sources.Contains(source),
                "این منبع هنوز بازبینی نهایی نشده است.", 403, "content_review_pending");
        }
        return document;
    }
}

public static class CentContentEndpoints
{
    public sealed record NoteInput(Guid DocumentId, int Page, double AnchorY, string Body, long Revision, string? AnchorJson = null);
    public sealed record ProgressInput(int Page);

    public static void MapCentContent(this RouteGroupBuilder group)
    {
        group.MapGet("/catalog", async (CentDbContext db, CancellationToken ct) => {
            var subjects = await CentSubjectCatalog.Read(db, ct, activeOnly: true);
            var ids = subjects.Select(s => s.TrainingId).ToArray();
            var trainings = await db.Trainings.AsNoTracking().Where(t => t.Published && ids.Contains(t.Id)).OrderBy(t => t.Title).ToListAsync(ct);
            var pricedSubjects = subjects.Where(s => s.Available && s.Plans.Length > 0 && s.ProductId.HasValue)
                .ToDictionary(s => s.ProductId!.Value);
            var pricedIds = pricedSubjects.Keys.ToArray();
            var products = (await db.Products.AsNoTracking().Where(p => p.Active &&
                p.Kind == "SUBJECT" && pricedIds.Contains(p.Id)).ToArrayAsync(ct)).Select(p => {
                    var subject = pricedSubjects[p.Id];
                    return new { p.Id, p.Kind, p.TrainingId, p.DurationDays, p.Active,
                        subject.Title, subject.PriceRial };
                });
            var bundles = await db.Set<CentRecommendedBundle>().AsNoTracking().Where(b => b.Active).ToListAsync(ct);
            var packages = (await CentStorePricing.Packages(db, ct)).Where(p => p.Active).ToArray();
            return Results.Ok(new { trainings, products, subjects, packages, bundles = bundles.Where(b => b.PlansJson is null).Select(b => new { b.Id, b.Title, subjectIds = System.Text.Json.JsonSerializer.Deserialize<string[]>(b.SubjectsJson), b.Rationale }),
                currency = "IRR", accessMonths = 12, pricingVersion = CentSubjectPricing.Version });
        });
        var me = group.MapGroup("/me").RequireAuthorization("CentUser");
        me.MapGet("/library", async (ClaimsPrincipal p, CentDbContext db, CentAccess access, CancellationToken ct) => {
            var userId = p.UserId();
            var localReview = access.LocalReviewDocuments(userId);
            var grants = await db.Entitlements.AsNoTracking().Where(e => e.UserId == userId).ToListAsync(ct);
            var progress = await db.Progress.AsNoTracking().Where(x => x.UserId == userId).ToListAsync(ct);
            var notes = await db.Notes.AsNoTracking().Where(n => n.UserId == userId).GroupBy(n => n.DocumentId)
                .Select(g => new { documentId = g.Key, count = g.Count() }).ToListAsync(ct);
            var hasSubscription = await access.HasSubscription(userId, ct);
            var ownedIds = grants.Where(e => e.Kind == "TRAINING").Select(e => e.TrainingId).ToArray();
            var subjectIds = await db.Set<CentSubjectAccess>().Where(a => a.UserId == userId).Select(a => a.SubjectId).Distinct().ToListAsync(ct);
            var subjectTrainingIds = db.Courses.Where(c => subjectIds.Contains(c.Code)).Select(c => c.TrainingId);
            var visitedDocs = progress.Select(x => x.DocumentId).Concat(notes.Select(n => n.documentId)).ToArray();
            var visitedTrainings = db.Documents.Where(d => visitedDocs.Contains(d.Id)).Select(d => d.TrainingId);
            var trainings = await db.Trainings.AsNoTracking().Where(t => ownedIds.Contains(t.Id) || subjectTrainingIds.Contains(t.Id) || visitedTrainings.Contains(t.Id) ||
                (hasSubscription && t.IncludedInSubscription && t.Published)).OrderBy(t => t.Title).ToListAsync(ct);
            var ids = trainings.Select(t => t.Id).ToArray();
            var documents = await db.Documents.AsNoTracking().Where(d => ids.Contains(d.TrainingId) && (d.Published || localReview.Contains(d.Id)) && (d.SourceId == null || !db.CurriculumImports.Any(i => i.PackageHash == CentReviewedContent.Hash) || !CentReviewedContent.Content.ArchivedSourceIds.Contains(d.SourceId.Value) || visitedDocs.Contains(d.Id)))
                .OrderBy(d => d.SortOrder).Select(d => new { d.Id, d.TrainingId, d.SourceId, d.Title, d.PageCount, d.SortOrder, d.Published }).ToListAsync(ct);
            var readable = new List<Guid>();
            foreach (var t in trainings) if (await access.CanRead(userId, t.Id, ct)) readable.Add(t.Id);
            var readableDocuments = new List<Guid>(); var now = DateTimeOffset.UtcNow;
            foreach (var t in trainings.Where(t => readable.Contains(t.Id))) {
                var legacy = grants.Any(e => e.RevokedAt == null && e.StartsAt <= now && (e.ExpiresAt == null || e.ExpiresAt > now) &&
                    ((e.Kind == "TRAINING" && e.TrainingId == t.Id) || (e.Kind == "SUBSCRIPTION" && t.IncludedInSubscription)));
                var allPublished = legacy || await access.HasPublishedCourseAccess(userId, t.Id, ct);
                var sources = allPublished ? [] : await access.ReviewedSources(userId, t.Id, ct);
                readableDocuments.AddRange(documents.Where(d => d.TrainingId == t.Id &&
                    (allPublished || localReview.Contains(d.Id) || d.SourceId is { } src && sources.Contains(src))).Select(d => d.Id));
            }
            var subjectAccess = await (from a in db.Set<CentSubjectAccess>().AsNoTracking() join e in db.Entitlements on a.EntitlementId equals e.Id
                where a.UserId == userId select new { a.Id, a.SubjectId, a.StartsAt, a.ExpiresAt, revokedAt = a.RevokedAt ?? e.RevokedAt }).ToListAsync(ct);
            var packageExamAccess = await Exams.CentExamStore.PackageAccess(db, userId, now.UtcDateTime)
                .Select(a => new { a.ExamVersionId, a.ExpiresAtUtc }).ToListAsync(ct);
            return Results.Ok(new { trainings, documents, progress, notes, entitlements = grants, subjectAccess, packageExamAccess, hasSubscription, readableTrainingIds = readable, readableDocumentIds = readableDocuments });
        });
        me.MapGet("/notes", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) =>
            Results.Ok(await (from n in db.Notes.AsNoTracking() join d in db.Documents on n.DocumentId equals d.Id
                where n.UserId == p.UserId() orderby n.UpdatedAt descending
                select new { n.Id, n.DocumentId, documentTitle = d.Title, n.Page, n.AnchorY, n.AnchorJson, n.Body, n.Revision, n.UpdatedAt }).Take(1000).ToListAsync(ct)));

        var documents = group.MapGroup("/documents").RequireAuthorization("CentUser");
        documents.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal p, CentDbContext db, CentAccess access, Microsoft.Extensions.Configuration.IConfiguration config, CancellationToken ct) => {
            var document = await access.RequireDocument(p.UserId(), id, ct);
            var original = await CentOriginalLessonFiles.Resolve(db, document, config, ct);
            var sections = await db.Sections.AsNoTracking().Where(s => s.DocumentId == id).OrderBy(s => s.StartPage).ToListAsync(ct);
            if (original?.Format != "pdf" && await CentDocumentReplacement.UsesImportedHtml(db, document, ct)) {
                var sourceSections = await db.SourceSections.AsNoTracking().Where(s => s.SourceId == document.SourceId).OrderBy(s => s.SortOrder).ToListAsync(ct);
                sections = sourceSections.Select((s, i) => new CentSection { Title = s.Heading, StartPage = i + 1 }).ToList();
            } else {
                // The reader uses this field to select the delivery format. The
                // stored document and its curriculum link are still intact.
                document.SourceId = null;
            }
            var notes = await db.Notes.AsNoTracking().Where(n => n.DocumentId == id && n.UserId == p.UserId()).OrderBy(n => n.Page).ToListAsync(ct);
            var progress = await db.Progress.AsNoTracking().SingleOrDefaultAsync(x => x.UserId == p.UserId() && x.DocumentId == id, ct);
            // Every HTML lesson uses an opaque private audit mapping, including compatibility mode.
            var trace = new CentAuditEvent { ActorId = p.UserId(), EntityId = id, Action = "READER_DOCUMENT_OPEN" };
            db.Audit.Add(trace); await db.SaveChangesAsync(ct);
            return Results.Ok(new { document, sections, notes, progress,
                originalFile = original is null ? null : new { original.Name, original.Format, original.Revision },
                watermark = "IT-" + trace.Id.ToString("N") });
        });
        documents.MapGet("/{id:guid}/pages/{page:int}", async (Guid id, int page, ClaimsPrincipal p, CentDbContext db, CentAccess access,
            Microsoft.Extensions.Configuration.IConfiguration config, CentReaderProtection protection, HttpContext http, CancellationToken ct) => {
            var doc = await access.RequireDocument(p.UserId(), id, ct);
            var secured = await CentReaderRollout.General(db, config, doc, ct);
            // Imported HTML cannot expose equivalent PDF/image pages as a bulk-delivery escape hatch.
            CentModule.Check(!secured || !await CentDocumentReplacement.UsesImportedHtml(db, doc, ct),
                "HTML lessons use protected section delivery.", 404);
            var contentId = Curriculum.CurriculumIdentity.Id($"page:{id}:{page}");
            await using var permit = secured ? await protection.Enter(p.UserId(), http.Connection.RemoteIpAddress?.ToString() ?? "unknown", contentId, false, ct) : null;
            CentModule.Check(page >= 1 && page <= doc.PageCount, "صفحه پیدا نشد.", 404);
            var bytes = await db.Pages.Where(x => x.DocumentId == id && x.Number == page).Select(x => x.Image).SingleOrDefaultAsync(ct);
            CentModule.Check(bytes is not null, "صفحه پیدا نشد.", 404);
            http.Response.Headers["Content-Disposition"] = "inline";
            await Results.Bytes(bytes!, "image/webp", enableRangeProcessing: false).ExecuteAsync(http);
            return Results.Empty;
        }).RequireRateLimiting("cent-pages");
        documents.MapPut("/{id:guid}/progress", async (Guid id, ProgressInput input, ClaimsPrincipal p, CentDbContext db, CentAccess access, CancellationToken ct) => {
            var doc = await access.RequireDocument(p.UserId(), id, ct);
            CentModule.Check(input.Page >= 1 && input.Page <= doc.PageCount, "شماره صفحه معتبر نیست.");
            var row = await db.Progress.SingleOrDefaultAsync(x => x.UserId == p.UserId() && x.DocumentId == id, ct);
            if (row is null) { row = new CentProgress { UserId = p.UserId(), DocumentId = id }; db.Progress.Add(row); }
            row.LastPage = input.Page; row.FurthestPage = Math.Max(row.FurthestPage, input.Page); row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct); return Results.Ok(row);
        });
        group.MapPut("/notes/{id:guid}", async (Guid id, NoteInput input, ClaimsPrincipal p, CentDbContext db, CentAccess access, CancellationToken ct) => {
            var doc = await access.RequireDocument(p.UserId(), input.DocumentId, ct);
            CentModule.Check(id != Guid.Empty && input.Page >= 1 && input.Page <= doc.PageCount && double.IsFinite(input.AnchorY) && input.AnchorY >= 0 && input.AnchorY <= 1,
                "محل یادداشت معتبر نیست.");
            CentModule.Check(!string.IsNullOrWhiteSpace(input.Body) && input.Body.Length <= 4000, "یادداشت باید بین ۱ تا ۴۰۰۰ نویسه باشد.");
            CentReaderPilot.ValidateAnchor(input.AnchorJson);
            var note = await db.Notes.SingleOrDefaultAsync(n => n.Id == id, ct);
            if (note is not null) {
                CentModule.Check(note.UserId == p.UserId(), "یادداشت پیدا نشد.", 404);
                CentModule.Check(note.DocumentId == input.DocumentId && note.Page == input.Page, "محل یادداشت قابل تغییر نیست.");
                if (note.Body == input.Body.Trim() && note.AnchorY == input.AnchorY && (input.AnchorJson == null || note.AnchorJson == input.AnchorJson)) return Results.Ok(note);
                CentModule.Check(note.Revision == input.Revision, "یادداشت تغییر کرده؛ دوباره بارگذاری کنید.", 409, "revision_conflict");
                note.Revision++;
            } else {
                CentModule.Check(input.Revision == 0, "این یادداشت حذف شده است.", 409);
                note = new CentNote { Id = id, UserId = p.UserId(), DocumentId = input.DocumentId, Page = input.Page }; db.Notes.Add(note);
            }
            note.AnchorJson = input.AnchorJson ?? note.AnchorJson;
            note.Body = input.Body.Trim(); note.AnchorY = input.AnchorY; note.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct); return Results.Ok(note);
        }).RequireAuthorization("CentUser");
        group.MapDelete("/notes/{id:guid}", async (Guid id, long revision, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            var deleted = await db.Notes.Where(n => n.Id == id && n.UserId == p.UserId() && n.Revision == revision).ExecuteDeleteAsync(ct);
            return deleted == 1 ? Results.NoContent() : Results.Conflict(new { message = "یادداشت تغییر کرده یا حذف شده است." });
        }).RequireAuthorization("CentUser");
    }
}
