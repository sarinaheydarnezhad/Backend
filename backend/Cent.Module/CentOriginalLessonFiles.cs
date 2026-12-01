using System.Data;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

internal static class CentOriginalLessonFiles
{
    private const int MaxBytes = 40 * 1024 * 1024;
    private const string ResourcePrefix = "Cent.Module.Content.Sources.";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<Dictionary<Guid, FileInfo>> Bundled = new(() => CentCurriculumImporter.Bundled().Sources
        .ToDictionary(source => Curriculum.CurriculumIdentity.Id("source:" + source.Key), source => new FileInfo(
            source.File.Split('/')[^1], "html", source.Sha256, ResourcePrefix + source.File.Replace('/', '.'))));
    public sealed record FileInfo(string Name, string Format, string Revision, string? EmbeddedResource = null);
    public sealed record UploadInfo(Guid TrainingId, string Title, int SortOrder, int PageCount,
        CentAdminEndpoints.SectionInput[] Sections, Guid? ReplaceDocumentId, Guid? DocumentId);

    internal static void Map(RouteGroupBuilder group)
    {
        group.MapGet("/documents/{id:guid}/original", ReadStudent).RequireAuthorization("CentUser").RequireRateLimiting("cent-pages");
        var admin = group.MapGroup("/admin").RequireAuthorization("CentAdmin:content");
        admin.MapPost("/lesson-files", Upload);
        admin.MapGet("/lesson-files/{id:guid}", ReadAdmin).RequireRateLimiting("cent-pages");
    }

    internal static async Task<FileInfo?> Resolve(CentDbContext db, CentDocument doc, IConfiguration config, CancellationToken ct)
    {
        if (doc.OriginalFileHash is { } revision && doc.OriginalFileName is { } name)
            return new(name, Path.GetExtension(name).Equals(".pdf", StringComparison.OrdinalIgnoreCase) ? "pdf" : "html", revision);

        if (!config.GetValue("Cent:ContentFiles:PreferBundledHtml", true) || doc.SourceId is not { } sourceId
            || !Bundled.Value.TryGetValue(sourceId, out var source)
            || !await CentDocumentReplacement.UsesImportedHtml(db, doc.Id, sourceId, ct)) return null;
        return source;
    }

    private static async Task<IResult> ReadStudent(Guid id, ClaimsPrincipal actor, CentAccess access, CentDbContext db,
        CentReaderProtection protection, IConfiguration config, IWebHostEnvironment host, HttpContext http, CancellationToken ct)
    {
        var doc = await access.RequireDocument(actor.UserId(), id, ct);
        await using var permit = await protection.Enter(actor.UserId(), http.Connection.RemoteIpAddress?.ToString() ?? "unknown", id, false, ct);
        await Serve(db, doc, config, host, http, ct);
        return Results.Empty;
    }

    private static async Task<IResult> ReadAdmin(Guid id, CentDbContext db, IConfiguration config, IWebHostEnvironment host,
        HttpContext http, CancellationToken ct)
    {
        var doc = await CentAdminManagement.Find(db.Documents, id, "درس", ct);
        await Serve(db, doc, config, host, http, ct);
        return Results.Empty;
    }

    private static async Task Serve(CentDbContext db, CentDocument doc, IConfiguration config, IWebHostEnvironment host,
        HttpContext http, CancellationToken ct)
    {
        var source = await Resolve(db, doc, config, ct) ?? throw Missing();
        await Serve(source, config, host, http);
    }

    internal static async Task Serve(FileInfo source, IConfiguration config, IWebHostEnvironment host, HttpContext http)
    {
        var stream = source.EmbeddedResource is { } resource
            ? typeof(CentOriginalLessonFiles).Assembly.GetManifestResourceStream(resource)
            : OpenStored(Root(config, host), source.Revision);
        if (stream is null) throw Missing();
        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        // This URL is a byte endpoint. Active HTML belongs only in the isolated viewer.
        await Results.File(stream, "application/octet-stream", source.Name).ExecuteAsync(http);
    }

    private static async Task<IResult> Upload(ClaimsPrincipal actor, CentDbContext db, IConfiguration config,
        IWebHostEnvironment host, HttpContext http, CancellationToken ct)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = MaxBytes + 65536;
        CentModule.Check(http.Request.HasFormContentType && http.Request.ContentLength is > 0 and <= MaxBytes + 65536,
            "یک فایل HTML یا PDF با حجم حداکثر ۴۰ مگابایت انتخاب کنید.", 413);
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

        var root = Root(config, host);
        Directory.CreateDirectory(root);
        var staging = Path.Combine(root, Guid.NewGuid().ToString("N") + ".upload");
        try {
            string hash;
            await using (var buffer = new FileStream(staging, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None)) {
                await file!.CopyToAsync(buffer, ct);
                buffer.Position = 0;
                var header = new byte[Math.Min((int)buffer.Length, 1024)];
                await buffer.ReadExactlyAsync(header, ct);
                var prefix = Encoding.UTF8.GetString(header);
                CentModule.Check(extension == ".pdf" ? prefix.Contains("%PDF-", StringComparison.Ordinal)
                    : prefix.Contains('<') && !prefix.Contains('\0'), "محتوای فایل با نوع انتخاب‌شده سازگار نیست.");
                buffer.Position = 0;
                hash = Convert.ToHexStringLower(await SHA256.HashDataAsync(buffer, ct));
            }
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            CentModule.Check(await db.Trainings.AnyAsync(t => t.Id == input.TrainingId, ct), "آموزش پیدا نشد.", 404);
            if (input.ReplaceDocumentId is null && input.DocumentId is { } uploadId) {
                CentModule.Check(uploadId != Guid.Empty, "شناسهٔ درس معتبر نیست.");
                var existing = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == uploadId, ct);
                if (existing is not null) {
                    CentModule.Check(existing.TrainingId == input.TrainingId && existing.OriginalFileHash == hash
                        && existing.Title == title && existing.SortOrder == input.SortOrder && existing.PageCount == input.PageCount,
                        "شناسهٔ بارگذاری برای فایل دیگری استفاده شده است.", 409);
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

            if (!sameFile && input.ReplaceDocumentId is not null)
                await db.Sections.Where(section => section.DocumentId == doc.Id).ExecuteDeleteAsync(ct);
            doc.Title = title;
            doc.SortOrder = input.SortOrder;
            doc.PageCount = input.PageCount;
            doc.Published = true;
            doc.OriginalFileName = name;
            doc.OriginalFileHash = hash;
            if (!sameFile) CentAdminEndpoints.AddSections(db, doc, input.Sections);
            var path = Path.Combine(root, hash);
            try { File.Move(staging, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { /* An identical upload already installed the immutable bytes. */ }
            CentAdminEndpoints.Audit(db, actor, "SAVE_ORIGINAL_LESSON_FILE", doc.Id);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Ok(doc);
        } finally { File.Delete(staging); }
    }

    private static string Root(IConfiguration config, IWebHostEnvironment host)
    {
        var root = Path.GetFullPath(config["Cent:ContentFiles:Path"] ?? "App_Data/cent-lesson-files", host.ContentRootPath);
        if (!string.IsNullOrEmpty(host.WebRootPath)) {
            var relative = Path.GetRelativePath(host.WebRootPath, root);
            if (!Path.IsPathRooted(relative) && relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                throw new InvalidOperationException("Cent lesson files must be outside the public web root.");
        }
        return root;
    }

    private static Stream? OpenStored(string root, string revision)
    {
        if (revision.Length != 64 || !revision.All(Uri.IsHexDigit)) return null;
        try { return File.OpenRead(Path.Combine(root, revision)); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static CentException Missing() => new(404, "original_missing", "فایل اصلی درس در دسترس نیست.");
}
