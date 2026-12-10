using Cent.Module.Curriculum;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

// Metadata only: outline requests must not load question text or image payloads.
internal static class CentPracticeBank
{
    internal static async Task<Guid[]> AvailableIds(CentDbContext db, CancellationToken ct)
    {
        var package = CentCurriculumImporter.Bundled();
        var frozen = package.Questions.Where(q => package.Release?.Reviews.Any(r => r.Key == q.Key && r.Status == "academically-reviewed") == true)
            .ToDictionary(q => CurriculumIdentity.Id("question:" + q.Key));
        var reviewed = await CentReviewedContent.Imported(db, ct);
        var canonical = CentReviewedContent.Content.QuestionBank.Where(q => q.Kind != "package-only").Select(q => q.Id).ToHashSet();
        var rows = await db.Questions.AsNoTracking().Where(q => q.Active && (q.Kind == "practice" || q.Kind == "both") &&
            db.Courses.Any(c => c.Code == q.Subject && c.Active))
            .Select(q => new { q.Id, q.Subject, q.TopicId, q.ChapterId, q.Kind, q.ImportKey, q.Origin }).ToListAsync(ct);
        return rows.Where(q => frozen.TryGetValue(q.Id, out var f) && q.Subject == f.Course &&
                q.TopicId == CurriculumIdentity.Id("topic:" + f.TopicKey) || reviewed && canonical.Contains(q.Id) ||
                q.Kind == "practice" && q.ImportKey == null && q.Origin == "manual" && (q.TopicId != null || q.ChapterId != null))
            .Select(q => q.Id).ToArray();
    }
}
