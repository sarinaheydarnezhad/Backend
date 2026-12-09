using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

internal static class CentOriginalLessonFiles
{
    private const int MaxBytes = 40 * 1024 * 1024;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<HashSet<Guid>> BundledSourceIds = new(() => CentCurriculumImporter.Bundled().Sources
        .Select(source => Curriculum.CurriculumIdentity.Id("source:" + source.Key)).ToHashSet());
    public sealed record FileInfo(string Name, string Format, string Revision, Guid? SourceId = null);
    public sealed record UploadInfo(Guid TrainingId, string Title, int SortOrder, int PageCount,
        CentAdminEndpoints.SectionInput[] Sections, Guid? ReplaceDocumentId, Guid? DocumentId);

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapPost("/documents/{id:guid}/reader-content", ReadStudent).RequireAuthorization("CentUser").RequireRateLimiting("cent-pages");
        var admin = group.MapGroup("/admin").RequireAuthorization("CentAdmin:content");
        admin.MapPost("/lesson-files", Upload);
    }

    internal static async Task<FileInfo?> Resolve(CentDbContext db, CentDocument doc, IConfiguration config, CancellationToken ct)
    {
        if (doc.OriginalFileHash is { } revision && doc.OriginalFileName is { } name)
            return new(name, Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "pdf" : "html", revision);

        if (!config.GetValue("Cent:ContentFiles:PreferBundledHtml", true) || doc.SourceId is not { } sourceId
            || !BundledSourceIds.Value.Contains(sourceId)
            || !await CentDocumentReplacement.UsesImportedHtml(db, doc, ct)) return null;
        var source = await db.Sources.Where(x => x.Id == sourceId && x.OriginalHtml != "")
            .Select(x => new { x.FileName, x.Sha256 }).SingleOrDefaultAsync(ct);
        return source is null ? null : new(Path.GetFileName(source.FileName), "html", source.Sha256, sourceId);
    }

    private static async Task<IResult> ReadStudent(Guid id, ClaimsPrincipal actor, CentAccess access, CentDbContext db,
        CentReaderProtection protection, IConfiguration config, HttpContext http, CancellationToken ct)
    {
        var doc = await access.RequireDocument(actor.UserId(), id, ct);
        await using var permit = await protection.Enter(actor.UserId(), http.Connection.RemoteIpAddress?.ToString() ?? "unknown", id, false, ct, original: true);
        return await ServeReader(doc, db, config, http, ct);
    }

    internal static async Task<IResult> ServeReader(CentDocument document, CentDbContext db, IConfiguration config, HttpContext http, CancellationToken ct)
    {
        var source = await Resolve(db, document, config, ct) ?? throw Missing();
        var payload = await ReadBytes(source, document.Id, db, ct);
        // The study viewer consumes JSON. Returning an attachment here hands the fetch to download managers.
        await Results.Ok(new { source.Revision, payload }).ExecuteAsync(http);
        return Results.Empty;
    }

    internal static async Task Serve(FileInfo source, Guid documentId, CentDbContext db, HttpContext http, CancellationToken ct)
    {
        var bytes = await ReadBytes(source, documentId, db, ct);
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        // Only the explicit admin download returns an attachment.
        await Results.File(bytes, "application/octet-stream", source.Name).ExecuteAsync(http);
    }

    private static async Task<byte[]> ReadBytes(FileInfo source, Guid documentId, CentDbContext db, CancellationToken ct)
    {
        byte[]? bytes;
        if (source.SourceId is { } sourceId) {
            var html = await db.Sources.Where(x => x.Id == sourceId && x.Sha256 == source.Revision)
                .Select(x => x.OriginalHtml).SingleOrDefaultAsync(ct);
            bytes = html is null ? null : Encoding.UTF8.GetBytes(html);
        } else {
            bytes = await (from original in db.DocumentOriginals
                           join document in db.Documents on original.DocumentId equals document.Id
                           where document.Id == documentId && document.OriginalFileHash == source.Revision
                           select original.Bytes).SingleOrDefaultAsync(ct);
        }
        return bytes ?? throw Missing();
    }

    private static async Task<IResult> Upload(ClaimsPrincipal actor, CentDbContext db, HttpContext http, CancellationToken ct)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBytes + 65536;
        CentModule.Check(http.Request.HasFormContentType && http.Request.ContentLength is > 0 and <= MaxBytes + 65536,
            "یک فایل HTML یا PDF با حجم حداکثر ۴۰ مگابایت انتخاب کنید.", 413);
        http.Features.Set<IFormFeature>(new FormFeature(http.Request, new FormOptions {
            MemoryBufferThreshold = MaxBytes + 65536,
            MultipartBodyLengthLimit = MaxBytes + 65536
        }));
        var form = await http.Request.ReadFormAsync(ct);
        var file = form.Files.GetFile("file");
        var name = file?.FileName.Replace('\\', '/').Split('/')[^1];
        var extension = Path.GetExtension(name)?.ToLowerInvariant();
        CentModule.Check(file is { Length: > 0 and <= MaxBytes } && form.Files.Count == 1 && name is { Length: > 0 and <= 240 }
            && !name.Any(char.IsControl) && extension is ".html" or ".htm" or ".pdf", "فایل درس معتبر نیست.");
        UploadInfo input;
        try { input = JsonSerializer.Deserialize<UploadInfo>(form["lesson"].ToString(), Json) ?? throw new JsonException(); }
        catch (JsonException) { throw new CentException(400, "invalid_lesson", "اطلاعات درس معتبر نیست."); }
        var title = CentAdminManagement.Required(input.Title, 200, "عنوان درس");
        CentModule.Check(input.SortOrder is >= 0 and <= 10000 && input.PageCount is >= 1 and <= 200 && input.Sections is { Length: <= 100 }
            && (extension == ".pdf" || input.PageCount == 1), "ترتیب یا تعداد صفحات درس معتبر نیست.");

        var bytes = new byte[(int)file!.Length];
        await using (var stream = file.OpenReadStream()) await stream.ReadExactlyAsync(bytes, ct);
        var prefix = Encoding.UTF8.GetString(bytes, 0, Math.Min(bytes.Length, 1024));
        CentModule.Check(extension == ".pdf" ? prefix.Contains("%PDF-", StringComparison.Ordinal)
            : prefix.Contains('<') && !prefix.Contains('\0'), "?????? ???? ?? ??? ?????????? ?????? ????.");
        var hash = Convert.ToHexStringLower(SHA256.HashData(bytes));
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        CentModule.Check(await db.Trainings.AnyAsync(t => t.Id == input.TrainingId, ct), "آموزش پیدا نشد.", 404);
        if (input.ReplaceDocumentId is null && input.DocumentId is { } uploadId) {
            CentModule.Check(uploadId != Guid.Empty, "شناسهٔ درس معتبر نیست.");
            var existing = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == uploadId, ct);
            if (existing is not null) {
                CentModule.Check(existing.TrainingId == input.TrainingId && existing.OriginalFileHash == hash
                    && existing.Title == title && existing.SortOrder == input.SortOrder && existing.PageCount == input.PageCount,
                    "شناسهٔ بارگذاری برای فایل دیگری استفاده شده است.", 409);
                await tx.CommitAsync(ct);
                return Results.Ok(existing);
            }
        }
        var doc = input.ReplaceDocumentId is { } id
            ? await CentAdminManagement.Find(db.Documents, id, "درس", ct)
            : new CentDocument { Id = input.DocumentId ?? Guid.NewGuid(), TrainingId = input.TrainingId };
        var sameFile = doc.OriginalFileHash == hash && doc.PageCount == input.PageCount;
        if (input.ReplaceDocumentId is not null) {
            CentModule.Check(doc.TrainingId == input.TrainingId, "درس به آموزش دیگری تعلق دارد.", 409);
            if (!sameFile) await CentDocumentReplacement.CheckAllowed(db, doc, ct);
        } else db.Documents.Add(doc);

        if (!sameFile && input.ReplaceDocumentId is not null) {
            var sections = db.Sections.Where(section => section.DocumentId == doc.Id);
            if (input.Sections.Length == 0) sections = sections.Where(section => section.StartPage > input.PageCount);
            await sections.ExecuteDeleteAsync(ct);
        }
        doc.Title = title;
        doc.SortOrder = input.SortOrder;
        doc.PageCount = input.PageCount;
        doc.Published = true;
        doc.OriginalFileName = name;
        doc.OriginalFileHash = hash;
        if (!sameFile) CentAdminEndpoints.AddSections(db, doc, input.Sections);
        if (input.ReplaceDocumentId is not null) {
            var original = db.DocumentOriginals.Where(x => x.DocumentId == doc.Id);
            var stored = sameFile
                ? await original.AnyAsync(ct)
                : await original.ExecuteUpdateAsync(row => row.SetProperty(x => x.Bytes, bytes), ct) != 0;
            if (!stored) db.DocumentOriginals.Add(new() { DocumentId = doc.Id, Bytes = bytes });
        } else {
            db.DocumentOriginals.Add(new() { DocumentId = doc.Id, Bytes = bytes });
        }
        CentAdminEndpoints.Audit(db, actor, "SAVE_ORIGINAL_LESSON_FILE", doc.Id);
        await db.SaveChangesAsync(ct);
        if (input.ReplaceDocumentId is not null)
            await db.Pages.Where(x => x.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(doc);
    }

    private static CentException Missing() => new(404, "original_missing", "فایل اصلی درس در دسترس نیست.");
}
