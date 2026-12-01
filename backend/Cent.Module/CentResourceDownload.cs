using System.IO.Compression;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

internal static class CentResourceDownload
{
    public static async Task<IResult> Download(Guid id, ClaimsPrincipal actor, CentDbContext db, IConfiguration config,
        IWebHostEnvironment host, HttpContext http, CancellationToken ct)
    {
        var document = await db.Documents.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct)
            ?? throw new CentException(404, "not_found", "منبع پیدا نشد.");

        if (await CentOriginalLessonFiles.Resolve(db, document, config, ct) is { } original) {
            await RecordDownload(db, actor, id, ct);
            await CentOriginalLessonFiles.Serve(original, config, host, http);
            return Results.Empty;
        }
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        if (document.SourceId is { } sourceId && await CentDocumentReplacement.UsesImportedHtml(db, id, sourceId, ct)) {
            var html = await db.Sources.AsNoTracking().Where(x => x.Id == sourceId).Select(x => x.OriginalHtml).SingleOrDefaultAsync(ct);
            CentModule.Check(!string.IsNullOrWhiteSpace(html), "فایل منبع در دسترس نیست.", 404, "resource_file_missing");
            await RecordDownload(db, actor, id, ct);
            return Results.File(Encoding.UTF8.GetBytes(html!), "text/html; charset=utf-8", $"resource-{id}.html");
        }

        var path = Path.Combine(Path.GetTempPath(), $"cent-resource-{Guid.NewGuid():N}.zip");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try {
            var pageCount = 0;
            using (var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true)) {
                var pages = db.Pages.AsNoTracking().Where(x => x.DocumentId == id).OrderBy(x => x.Number)
                    .Select(x => new { x.Number, x.Image }).AsAsyncEnumerable();
                await foreach (var page in pages.WithCancellation(ct)) {
                    var entry = archive.CreateEntry($"page-{page.Number:D3}.webp", CompressionLevel.NoCompression);
                    await using var entryStream = entry.Open();
                    await entryStream.WriteAsync(page.Image, ct);
                    pageCount++;
                }
            }
            CentModule.Check(pageCount > 0, "هنوز صفحه‌ای برای این منبع بارگذاری نشده است.", 404, "resource_file_missing");
            await RecordDownload(db, actor, id, ct);
            file.Position = 0;
            return Results.File(file, "application/zip", $"resource-{id}.zip");
        } catch {
            await file.DisposeAsync();
            throw;
        }
    }

    private static async Task RecordDownload(CentDbContext db, ClaimsPrincipal actor, Guid id, CancellationToken ct)
    {
        CentAdminEndpoints.Audit(db, actor, "ADMIN_RESOURCE_DOWNLOAD", id);
        await db.SaveChangesAsync(ct);
    }
}
