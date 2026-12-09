namespace Cent.Module.Exams;

public static class CentExamReleaseContent
{
    internal sealed record Selection(ExamPassage[] Passages, ExamGroup[] Groups, ExamEligibility[] Eligibility);

    internal static Selection ReadSelection(CentExamContentRelease release) =>
        CentExamJson.Read<Selection>(release.SelectionJson);

    public static CentExamContentRelease Create(string id, ExamContentManifest manifest) => new() {
        Id = id,
        ExamVersionId = manifest.ExamVersionId,
        SyllabusRevisionId = manifest.SyllabusRevisionId ?? throw new InvalidOperationException("Official selection requires a syllabus."),
        SelectionJson = CentExamJson.Write(new Selection(manifest.Passages, manifest.Groups, manifest.Eligibility)),
        Questions = manifest.Questions.Select((q, position) => new CentExamReleaseQuestion {
            ReleaseId = id, QuestionId = q.QuestionId, Position = position, RevisionId = q.QuestionRevisionId,
            GroupRevisionId = q.GroupRevisionId, PassageRevisionId = q.PassageRevisionId
        }).ToList()
    };

    internal static async Task<ExamContentManifest> Resolve(CentExamContentRelease release,
        Func<Guid[], CancellationToken, Task<CentQuestion[]>> loadBank, CancellationToken ct)
    {
        var selection = ReadSelection(release);
        var bank = (await loadBank(release.Questions.Select(q => q.QuestionId).ToArray(), ct)).ToDictionary(q => q.Id);
        var questions = release.Questions.OrderBy(q => q.Position).Select(link => {
            CentExamAssembly.Ready(bank.TryGetValue(link.QuestionId, out var question));
            var choices = CentExamJson.Read<string[]>(question!.OptionsJson);
            CentExamAssembly.Ready(choices.Length == 5 && question.CorrectAnswer >= 0 && question.CorrectAnswer < choices.Length);
            var options = choices.Select((text, index) => new ExamOption(((char)('a' + index)).ToString(), text)).ToArray();
            return new ExamQuestion(question.Id, link.RevisionId, question.Subject, question.TopicId ?? Guid.Empty,
                question.Difficulty, question.Text, options, options[question.CorrectAnswer].Id, question.Explanation,
                link.GroupRevisionId, link.PassageRevisionId, question.FigureSvg, question.ImageFile);
        }).ToArray();
        return new(release.ExamVersionId, release.SyllabusRevisionId, questions, selection.Passages, selection.Groups, selection.Eligibility);
    }
}
