using System.Data;
using System.Globalization;
using System.IO.Compression;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using ExcelDataReader;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

internal static class CentQuestionImport
{
    internal const int MaxFileBytes = 4 * 1024 * 1024;
    private const int MaxRows = 500;
    private static readonly string[] RequiredHeaders =
        ["subject", "difficulty", "kind", "question", "option_1", "option_2", "option_3", "correct_option"];
    private static readonly string[] OptionalHeaders = ["topic", "topic_id", "option_4", "option_5", "explanation", "active", "image"];

    internal sealed record Entry(int Row, Guid Id, QuestionInput Input);
    internal sealed record RowError(int Row, string Message);
    internal sealed record Defaults(string Subject, string Kind, string? Topic, Guid? TopicId);

    static CentQuestionImport() => Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);

    internal static async Task<IResult> Import(ClaimsPrincipal actor, HttpContext http, CentDbContext db, CancellationToken ct)
    {
        var form = await ReadForm(http, MaxFileBytes + 65536, ct);
        CentModule.Check(form.Files.Count == 1, "یک فایل اکسل انتخاب کنید.");
        var (entries, errors, digest) = await ReadFile(form.Files.GetFile("file"), "question-import", ct);
        if (errors.Count != 0) return Rejected(errors);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var ids = entries.Select(entry => entry.Id).ToArray();
        var rows = await db.Questions.AsNoTracking().Where(q => ids.Contains(q.Id)).ToDictionaryAsync(q => q.Id, ct);
        var pending = entries.Where(entry => !rows.ContainsKey(entry.Id)).ToArray();
        var added = await ResolveRows(pending, db, errors, ct);
        if (errors.Count != 0) return Rejected(errors);
        if (added.Length != 0) {
            db.Questions.AddRange(added);
            CentAdminEndpoints.Audit(db, actor, "IMPORT_QUESTIONS_EXCEL", Curriculum.CurriculumIdentity.Id($"question-import:{digest}"));
            await db.SaveChangesAsync(ct);
            foreach (var row in added) rows.Add(row.Id, row);
        }
        await tx.CommitAsync(ct);
        return Results.Ok(new { inserted = added.Length, alreadyImported = entries.Count - added.Length,
            errors, questions = entries.Select(entry => {
                var q = rows[entry.Id];
                return new { q.Id, q.Subject, q.Topic, q.TopicId, q.Difficulty, q.Text, q.OptionsJson, q.CorrectAnswer,
                    q.Explanation, q.FigureSvg, q.ImageFile, q.Kind, q.Active, managedByRelease = q.ImportKey is not null };
            }) });
    }

    internal static async Task<IFormCollection> ReadForm(HttpContext http, int requestLimit, CancellationToken ct)
    {
        CentModule.Check(http.Request.HasFormContentType, "یک فایل اکسل با پسوند xlsx انتخاب کنید.");
        CentModule.Check(http.Request.ContentLength is null || http.Request.ContentLength <= requestLimit, "حجم فایل‌های اکسل بیش از حد مجاز است.", 413);
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = requestLimit;
        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions {
            MemoryBufferThreshold = requestLimit, MultipartBodyLengthLimit = requestLimit
        }));
        try { return await http.Request.ReadFormAsync(ct); }
        catch (InvalidDataException) { throw new CentException(400, "invalid_excel_upload", "فایل اکسل قابل دریافت نیست."); }
    }

    internal static async Task<(List<Entry> Entries, List<RowError> Errors, string Digest)> ReadFile(IFormFile? file, string scope, CancellationToken ct, Defaults? defaults = null)
    {
        CentModule.Check(file is { Length: > 0 and <= MaxFileBytes } &&
            string.Equals(Path.GetExtension(file.FileName), ".xlsx", StringComparison.OrdinalIgnoreCase),
            "یک فایل اکسل xlsx با حجم حداکثر ۴ مگابایت انتخاب کنید.");
        var bytes = new byte[(int)file!.Length];
        await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, ct);
        var digest = Convert.ToHexString(SHA256.HashData(bytes));
        var errors = new List<RowError>();
        List<Entry> entries;
        try { entries = ReadWorkbook(bytes, $"{scope}:{digest}", errors, defaults, ct); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or XmlException or FormatException or ArgumentException or IndexOutOfRangeException or NotSupportedException
            or ExcelDataReader.Exceptions.ExcelReaderException) {
            throw new CentException(400, "invalid_excel", "فایل اکسل قابل خواندن نیست. از فایل نمونه استفاده کنید.");
        }
        CentModule.Check(entries.Count > 0 || errors.Count > 0, "برگه Questions هیچ سؤالی برای ورود ندارد.");
        return (entries, errors, digest);
    }

    internal static async Task<CentQuestion[]> ResolveRows(IReadOnlyCollection<Entry> entries, CentDbContext db, List<RowError> errors, CancellationToken ct)
    {
        var subjects = entries.Select(entry => entry.Input.Subject).Distinct().ToArray();
        var courses = (await db.Courses.AsNoTracking().Where(c => c.Active && subjects.Contains(c.Code))
            .Select(c => c.Code).ToListAsync(ct)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var topicIds = entries.Select(entry => entry.Input.TopicId).OfType<Guid>().Distinct().ToArray();
        var topics = await db.Topics.AsNoTracking().Where(t => topicIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, ct);
        var rows = new List<CentQuestion>();
        foreach (var entry in entries) {
            var input = entry.Input;
            if (!courses.Contains(input.Subject)) {
                errors.Add(new(entry.Row, "کد درس در ستون subject معتبر یا فعال نیست."));
                continue;
            }
            if (input.TopicId is { } topicId) {
                if (!topics.TryGetValue(topicId, out var topic) || !string.Equals(topic.CourseCode, input.Subject, StringComparison.OrdinalIgnoreCase)) {
                    errors.Add(new(entry.Row, "شناسه مبحث به درس این سؤال تعلق ندارد."));
                    continue;
                }
                input = input with { Topic = topic.Title };
            }
            var row = new CentQuestion { Id = entry.Id };
            CentPracticeEndpoints.ApplyQuestion(row, input);
            rows.Add(row);
        }
        return rows.ToArray();
    }

    private static IResult Rejected(List<RowError> errors) =>
        Results.Ok(new { inserted = 0, alreadyImported = 0, questions = Array.Empty<object>(), errors });

    private static List<Entry> ReadWorkbook(byte[] bytes, string digest, List<RowError> errors, Defaults? defaults, CancellationToken ct)
    {
        using var workbook = new MemoryStream(bytes, writable: false);
        using (var zip = new ZipArchive(workbook, ZipArchiveMode.Read, leaveOpen: true)) {
            const string oversized = "ساختار فایل اکسل بیش از حد بزرگ است.";
            CentModule.Check(zip.Entries.Count <= 256, oversized);
            long remaining = 32 * 1024 * 1024;
            Span<byte> buffer = stackalloc byte[8192];
            foreach (var entry in zip.Entries) {
                CentModule.Check(entry.Length <= remaining, oversized);
                using var contents = entry.Open();
                for (int read; (read = contents.Read(buffer)) != 0;) {
                    ct.ThrowIfCancellationRequested();
                    remaining -= read;
                    CentModule.Check(remaining >= 0, oversized);
                }
            }
        }
        workbook.Position = 0;
        using var reader = ExcelReaderFactory.CreateOpenXmlReader(workbook);
        while (!string.Equals(reader.Name, "Questions", StringComparison.OrdinalIgnoreCase) && reader.NextResult()) { }
        CentModule.Check(string.Equals(reader.Name, "Questions", StringComparison.OrdinalIgnoreCase) && reader.Read() && reader.FieldCount <= 64,
            "برگه Questions یا سطر عنوان فایل نمونه پیدا نشد.");
        var columns = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < reader.FieldCount; index++) {
            var name = CellText(reader.GetValue(index));
            if (name.Length == 0) continue;
            CentModule.Check(RequiredHeaders.Concat(OptionalHeaders).Contains(name, StringComparer.OrdinalIgnoreCase) && columns.TryAdd(name, index),
                "عنوان ستون‌ها را با فایل نمونه مطابقت دهید. عنوان تکراری یا ناشناخته وجود دارد.");
        }
        CentModule.Check(RequiredHeaders.All(key => columns.ContainsKey(key) || defaults is not null && key is ("subject" or "kind")),
            "یک یا چند ستون ضروری فایل نمونه وجود ندارد.");
        var images = new Dictionary<int, string>();
        if (columns.TryGetValue("image", out var imageColumn)) {
            using var imageArchive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
            images = CentQuestionWorkbookImages.Read(imageArchive, imageColumn, errors);
        }
        if (errors.Count != 0) return [];
        var entries = new List<Entry>();
        var rowNumber = 1;
        while (reader.Read()) {
            ct.ThrowIfCancellationRequested();
            rowNumber++;
            CentModule.Check(rowNumber <= 10001, "سؤال‌ها را در ۱۰٬۰۰۰ سطر اول برگه وارد کنید.");
            var cells = Enumerable.Range(0, reader.FieldCount).Select(index => CellText(reader.GetValue(index))).ToArray();
            if (cells.All(value => value.Length == 0) && !images.ContainsKey(rowNumber)) continue;
            CentModule.Check(entries.Count + errors.Count < MaxRows, "هر فایل حداکثر ۵۰۰ سؤال می‌تواند داشته باشد.");
            string Read(string key) => columns.TryGetValue(key, out var index) ? cells[index] : "";
            try {
                CentModule.Check(cells.Select((value, index) => (value, index)).All(cell => cell.value.Length == 0 || columns.ContainsValue(cell.index)),
                    "برای یکی از ستون‌های حاوی داده عنوان وارد نشده است.");
                CentModule.Check(Read("image").Length == 0, "در ستون image تصویر را با گزینه Place over Cells درج کنید.");
                var image = images.Remove(rowNumber, out var dataUrl) ? new QuestionImageInput(dataUrl) : null;
                var options = Enumerable.Range(1, 5).Select(i => Read($"option_{i}")).ToArray();
                var last = Array.FindLastIndex(options, value => value.Length != 0);
                var answerIndex = "12345".IndexOf(NormalizeNumber(Read("correct_option")), StringComparison.Ordinal);
                CentModule.Check(Read("correct_option").Length == 1 && answerIndex >= 0, "شماره گزینه صحیح باید از ۱ تا ۵ باشد.");
                var active = NormalizeNumber(Read("active")).ToLowerInvariant();
                CentModule.Check(active is "" or "0" or "1" or "true" or "false", "مقدار active باید TRUE یا FALSE باشد.");
                var topicText = Read("topic_id");
                var topicId = Guid.TryParse(topicText, out var topic) && topic != Guid.Empty ? topic : (Guid?)null;
                CentModule.Check(topicText.Length == 0 || topicId is not null, "شناسه مبحث معتبر نیست.");
                var subject = Read("subject").ToLowerInvariant();
                var kind = Read("kind").ToLowerInvariant();
                var topicName = Read("topic");
                if (defaults is not null && topicId is null && topicName.Length == 0) {
                    topicId = defaults.TopicId;
                    topicName = defaults.Topic ?? "";
                }
                var input = new QuestionInput(subject.Length == 0 ? defaults?.Subject ?? "" : subject, topicName, Read("difficulty").ToLowerInvariant(),
                    Read("question"), options[..(last + 1)], answerIndex, Read("explanation"),
                    kind.Length == 0 ? defaults?.Kind ?? "" : kind, active is "1" or "true", topicId, image);
                CentPracticeEndpoints.ValidateQuestion(input);
                entries.Add(new(rowNumber, Curriculum.CurriculumIdentity.Id($"{digest}:{rowNumber}"), input));
            } catch (CentException ex) { errors.Add(new(rowNumber, ex.Message)); }
        }
        foreach (var row in images.Keys)
            errors.Add(new(row, "برای این تصویر سطر سؤال پیدا نشد."));
        return entries;
    }

    private static string CellText(object? value) => (Convert.ToString(value, CultureInfo.InvariantCulture) ?? "").Trim();

    private static string NormalizeNumber(string value) => string.Concat(value.Select(c => c switch {
        >= '۰' and <= '۹' => (char)('0' + c - '۰'),
        >= '٠' and <= '٩' => (char)('0' + c - '٠'),
        _ => c
    }));
}
