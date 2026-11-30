using Cent.Module.Curriculum;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed record ContentCounts(int Chapters, int Topics, int Lessons, int Exercises, int Questions);
public sealed record SubjectCatalogItem(string SubjectId, string Title, string EnglishTitle, string Description,
    Guid? TrainingId, long PriceRial, string Currency, int AccessMonths, bool Available, string Status,
    ContentCounts Published, ContentCounts Reviewed, ContentCounts Draft, string ContentReleaseId,
    SalePlan[] Plans, Guid? ProductId);

public static class CentSubjectCatalog
{
    // New orders use publication status. A stored release ID still identifies an older, release-scoped grant.
    internal const string PublishedCourseContent = "published-course";

    // Counts are always computed from imported rows and their publication/review
    // companions, never from authoring totals or marketing constants.
    public static async Task<SubjectCatalogItem[]> Read(CentDbContext db, CancellationToken ct, bool activeOnly = false)
    {
        var corpus = CentCurriculumImporter.Bundled();
        var release = corpus.Release!;
        var stored = await db.Set<CentCurriculumRevision>().AsNoTracking().SingleOrDefaultAsync(r => r.Id == release.Id, ct);
        var verifiedRelease = stored?.PayloadJson == System.Text.Json.JsonSerializer.Serialize(release, CurriculumReleases.Json);
        var courses = await db.Courses.AsNoTracking().Where(c => !activeOnly || c.Active).OrderBy(c => c.SortOrder).ThenBy(c => c.Code).ToListAsync(ct);
        var offers = await db.Set<CentSubjectOffer>().AsNoTracking().ToListAsync(ct);
        var products = await db.Products.AsNoTracking().ToListAsync(ct);
        var trainings = await db.Trainings.AsNoTracking().ToListAsync(ct);
        var docs = await db.Documents.AsNoTracking()
            .Select(d => new { d.TrainingId, d.SourceId, d.Published }).ToListAsync(ct);
        var archivedSources = await db.CurriculumImports.AnyAsync(i => i.PackageHash == CentReviewedContent.Hash, ct)
            ? CentReviewedContent.Content.ArchivedSourceIds.ToHashSet() : [];
        var sources = await db.Sources.AsNoTracking().Select(s => new { s.Id, s.CourseCode }).ToListAsync(ct);
        var chapters = await db.Chapters.AsNoTracking().ToListAsync(ct);
        var topics = await db.Topics.AsNoTracking().ToListAsync(ct);
        var lessons = await db.SourceSections.AsNoTracking().Select(s => new { s.Id, s.SourceId, s.TopicId, s.ImportKey }).ToListAsync(ct);
        var exercises = await db.SourceExercises.AsNoTracking().Select(e => new { e.Id, e.SourceSectionId, e.ImportKey, e.Status }).ToListAsync(ct);
        var questions = await db.Questions.AsNoTracking().Select(q => new { q.Id, q.Subject, q.SourceSectionId, q.Active, q.ImportKey }).ToListAsync(ct);
        var reviewedLessons = release.Resources.Where(r => r.Kind == "lesson" && r.ReviewStatus is "academically-reviewed" or "agent-reviewed").Select(r => CurriculumIdentity.Id("section:" + r.Key)).ToHashSet();
        var reviewedExercises = release.Resources.Where(r => r.Kind == "exercise" && r.ReviewStatus is "academically-reviewed" or "agent-reviewed").Select(r => CurriculumIdentity.Id("exercise:" + r.Key)).ToHashSet();
        var reviewedQuestions = release.Reviews.Where(r => r.Status == "academically-reviewed").Select(r => CurriculumIdentity.Id("question:" + r.Key)).ToHashSet();
        return courses.Select(course => {
            var offer = offers.SingleOrDefault(o => o.SubjectId == course.Code);
            var product = products.SingleOrDefault(p => p.Id == offer?.ProductId);
            var sourceIds = sources.Where(s => s.CourseCode == course.Code).Select(s => s.Id).ToHashSet();
            var trainingPublished = trainings.Any(t => t.Id == course.TrainingId && t.Published);
            var courseDocuments = docs.Where(d => d.TrainingId == course.TrainingId).ToArray();
            var publishedDocuments = courseDocuments.Where(d => trainingPublished && d.Published &&
                (d.SourceId is not { } source || sourceIds.Contains(source) && !archivedSources.Contains(source))).ToArray();
            var publishedSources = publishedDocuments.Where(d => d.SourceId.HasValue).Select(d => d.SourceId!.Value).ToHashSet();
            var publishedPdfs = publishedDocuments.Count(d => d.SourceId is null);
            var pubLessons = lessons.Where(l => sourceIds.Contains(l.SourceId) && publishedSources.Contains(l.SourceId)).ToArray();
            var pubIds = pubLessons.Select(l => l.Id).ToHashSet();
            var rs = verifiedRelease ? pubLessons.Where(l => reviewedLessons.Contains(l.Id)).ToArray() : [];
            var rt = rs.Where(l => l.TopicId != null).Select(l => l.TopicId!.Value).ToHashSet();
            var pubCh = chapters.Where(c => c.CourseCode == course.Code && publishedSources.Contains(c.SourceId)).ToArray();
            var pubChIds = pubCh.Select(c => c.Id).ToHashSet();
            var pubTopics = topics.Where(t => t.CourseCode == course.Code && pubChIds.Contains(t.ChapterId)).ToArray();
            var published = new ContentCounts(pubCh.Length, pubTopics.Length, pubLessons.Length + publishedPdfs,
                exercises.Count(e => pubIds.Contains(e.SourceSectionId) && e.Status != "quarantined"),
                questions.Count(q => q.Subject == course.Code && q.Active && q.SourceSectionId is { } id && pubIds.Contains(id)));
            var reviewed = new ContentCounts(pubCh.Count(ch => pubTopics.Any(t => t.ChapterId == ch.Id && rt.Contains(t.Id))),
                pubTopics.Count(t => rt.Contains(t.Id)), rs.Length,
                verifiedRelease ? exercises.Count(e => pubIds.Contains(e.SourceSectionId) && e.Status != "quarantined" && reviewedExercises.Contains(e.Id)) : 0,
                verifiedRelease ? questions.Count(q => q.Subject == course.Code && q.Active && q.SourceSectionId is { } id && pubIds.Contains(id) && reviewedQuestions.Contains(q.Id)) : 0);
            var allIds = lessons.Where(l => sourceIds.Contains(l.SourceId)).Select(l => l.Id).ToHashSet();
            var draft = new ContentCounts(chapters.Count(c => c.CourseCode == course.Code) - published.Chapters,
                topics.Count(t => t.CourseCode == course.Code) - published.Topics,
                allIds.Count - pubLessons.Length + courseDocuments.Count(d => d.SourceId is null) - publishedPdfs,
                exercises.Count(e => allIds.Contains(e.SourceSectionId)) - published.Exercises,
                questions.Count(q => q.Subject == course.Code) - published.Questions);
            var available = course.Active && offer is { Available: true } && product is { Active: true, Kind: "SUBJECT" } &&
                product.TrainingId == course.TrainingId && publishedDocuments.Length > 0;
            var plans = product is null ? [] : CentStorePricing.CoursePlans(offer!.PlansJson, product.PriceRial);
            var lowest = plans.MinBy(plan => plan.PayableRial);
            return new SubjectCatalogItem(course.Code, course.Title, course.EnglishTitle,
                "منابع آموزشی منتشرشدهٔ " + course.Title + ".",
                course.TrainingId, lowest?.PayableRial ?? 0, "IRR", lowest?.Months ?? 0, available,
                available ? "available" : "unavailable", published, reviewed, draft, PublishedCourseContent, plans, product?.Id);
        }).ToArray();
    }

    public static async Task PrepareOffers(CentDbContext db, CancellationToken ct = default)
    {
        var courses = await db.Courses.AsNoTracking().Where(c => c.TrainingId != null).OrderBy(c => c.SortOrder).ThenBy(c => c.Code).ToListAsync(ct);
        var existing = await db.Set<CentSubjectOffer>().AsNoTracking().Select(o => o.SubjectId).ToHashSetAsync(ct);
        foreach (var course in courses) {
            var code = course.Code;
            if (existing.Contains(code)) continue;
            // The product requires a positive amount. Course checkout uses the explicitly configured plans.
            var product = new CentProduct { Id = CurriculumIdentity.Id("subject-offer-v1:" + code), Title = course.Title,
                Kind = "SUBJECT", TrainingId = course.TrainingId, PriceRial = 1 };
            db.Products.Add(product);
            db.Set<CentSubjectOffer>().Add(new() { SubjectId = code, ProductId = product.Id, ContentReleaseId = CurriculumReleases.BundledReleaseId, PlansJson = "[]" });
        }
        var blueprintSubjects = Exams.CentExamBlueprints.Current.Sections.Select(section => section.SubjectId).ToArray();
        if (blueprintSubjects.All(code => courses.Any(c => c.Code == code)) &&
            !await db.Set<CentRecommendedBundle>().AnyAsync(b => b.Id == "complete-six-v1", ct)) db.Set<CentRecommendedBundle>().Add(new() {
            Id = "complete-six-v1", Title = "آمادگی هر شش درس", SubjectsJson = System.Text.Json.JsonSerializer.Serialize(blueprintSubjects),
            Rationale = "انتخاب هر شش درسِ ساختار فعلی آزمون؛ قابل شخصی‌سازی، بدون تخفیف اضافه.", Evidence = "Existing current six-section CEnT blueprint; no degree-specific admission claim.", Active = true
        });
        await db.SaveChangesAsync(ct);
    }
}
