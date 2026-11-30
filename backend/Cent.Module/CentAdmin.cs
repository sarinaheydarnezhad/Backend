using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

public static class CentAdminEndpoints
{
    public sealed record TrainingInput(string Title, string Description, bool IncludedInSubscription, bool Published, string? CourseCode = null);
    public sealed record ProductInput(string Title, string Kind, Guid? TrainingId, long PriceRial, int? DurationDays, bool Active);
    public sealed record DocumentInput(Guid TrainingId, string Title, int PageCount, int SortOrder, Guid? ReplaceDocumentId = null);
    public sealed record SectionInput(string Title, int StartPage);
    public sealed record PublishInput(SectionInput[] Sections, string? Title = null, int? SortOrder = null);

    public static void MapCentAdmin(this RouteGroupBuilder group)
    {
        group.MapContentPreview();
        var admin = group.MapGroup("/admin").RequireAuthorization("CentAdmin:content");
        admin.MapPost("/documents/{id:guid}/replace", CentDocumentReplacement.Apply);
        admin.MapGet("/trainings", async (CentDbContext db, CancellationToken ct) => Results.Ok(new {
            trainings = await db.Trainings.AsNoTracking().OrderBy(t => t.Title).Take(200).ToListAsync(ct),
            documents = await db.Documents.AsNoTracking().OrderBy(d => d.SortOrder).Take(500).ToListAsync(ct)
        }));
        admin.MapGet("/training-parents", async (CentDbContext db, CancellationToken ct) => Results.Ok(
            await db.Courses.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Code)
                .Select(c => new { c.Code, c.Title, c.TrainingId,
                    trainingTitle = db.Trainings.Where(t => t.Id == c.TrainingId).Select(t => t.Title).FirstOrDefault()
                }).ToArrayAsync(ct)));
        admin.MapPut("/trainings/{id:guid}", async (Guid id, TrainingInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(id != Guid.Empty && !string.IsNullOrWhiteSpace(input.Title) && input.Title.Length <= 200 && input.Description is { Length: <= 8000 }, "عنوان یا توضیح آموزش معتبر نیست.");
            await using var transaction = input.CourseCode is null ? null :
                await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            if (input.CourseCode is { } code) {
                var course = await db.Courses.SingleOrDefaultAsync(c => c.Code == code, ct);
                CentModule.Check(course is not null, "محتوای مادر پیدا نشد.", 404);
                CentModule.Check(course!.TrainingId is null || course.TrainingId == id,
                    "این محتوا قبلاً به یک آموزش وصل شده است.", 409, "course_already_linked");
                CentModule.Check(!await db.Courses.AnyAsync(c => c.TrainingId == id && c.Code != course.Code, ct),
                    "این آموزش قبلاً به محتوای دیگری وصل شده است.", 409, "training_already_linked");
                course.TrainingId = id;
            }
            var row = await db.Trainings.SingleOrDefaultAsync(t => t.Id == id, ct);
            if (row is null) { row = new CentTraining { Id = id }; db.Trainings.Add(row); }
            row.Title = input.Title.Trim(); row.Description = input.Description.Trim(); row.IncludedInSubscription = input.IncludedInSubscription; row.Published = input.Published;
            Audit(db, p, "SAVE_TRAINING", id); await db.SaveChangesAsync(ct);
            if (transaction is not null) await transaction.CommitAsync(ct);
            return Results.Ok(row);
        });
        group.MapPut("/admin/products/{id:guid}", async (Guid id, ProductInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(id != Guid.Empty && !string.IsNullOrWhiteSpace(input.Title) && input.Title.Length <= 200 && input.PriceRial is > 0 and <= 1_000_000_000_000,
                "عنوان و قیمت معتبر (به ریال) وارد کنید.");
            CentModule.Check((input.Kind == "TRAINING" && input.TrainingId is not null && input.DurationDays is null) ||
                (input.Kind == "SUBSCRIPTION" && input.TrainingId is null && input.DurationDays is >= 1 and <= 366), "نوع دسترسی معتبر نیست.");
            if (input.TrainingId is not null) CentModule.Check(await db.Trainings.AnyAsync(t => t.Id == input.TrainingId, ct), "آموزش پیدا نشد.", 404);
            if (input.Active && input.Kind == "TRAINING")
                CentModule.Check(await db.Courses.AnyAsync(c => c.TrainingId == input.TrainingId, ct),
                    "ابتدا آموزش را در منابع آموزشی به محتوای مادر وصل کنید.", 409, "training_parent_required");
            var row = await db.Products.SingleOrDefaultAsync(x => x.Id == id, ct);
            CentModule.Check(row?.Kind != "SUBJECT", "قیمت درس را در بخش قیمت و مدت دسترسی دوره‌های تکی ویرایش کنید.", 409);
            CentModule.Check(row?.Kind != Exams.CentAdminExamDrafts.PaidKind, "قیمت تک‌آزمون هنگام انتشار آزمون تعیین می‌شود.", 409);
            if (row is null) { row = new CentProduct { Id = id }; db.Products.Add(row); }
            CentModule.Check(!await db.Orders.AnyAsync(o => o.ProductId == id, ct) || (row.Kind == input.Kind && row.TrainingId == input.TrainingId),
                "نوع محصول فروخته‌شده را عوض نکنید؛ محصول جدید بسازید.", 409);
            row.Title = input.Title.Trim(); row.Kind = input.Kind; row.TrainingId = input.TrainingId;
            row.PriceRial = input.PriceRial; row.DurationDays = input.DurationDays; row.Active = input.Active;
            Audit(db, p, "SAVE_PRODUCT", id); await db.SaveChangesAsync(ct); return Results.Ok(row);
        }).RequireAuthorization("CentAdmin:finance");
        admin.MapPost("/documents", async (DocumentInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(input.Title is { Length: > 0 and <= 200 } && input.PageCount is >= 1 and <= 200 && input.SortOrder is >= 0 and <= 10000,
                "عنوان، تعداد صفحات (حداکثر ۲۰۰) و ترتیب درس معتبر نیست.");
            CentModule.Check(await db.Trainings.AnyAsync(t => t.Id == input.TrainingId, ct), "آموزش پیدا نشد.", 404);
            if (input.ReplaceDocumentId is { } replacedId) {
                var original = await CentAdminManagement.Find(db.Documents, replacedId, "درس", ct);
                CentModule.Check(original.TrainingId == input.TrainingId, "درس به آموزش دیگری تعلق دارد.", 409);
                await CentDocumentReplacement.CheckAllowed(db, original, ct);
            }
            var document = new CentDocument { TrainingId = input.TrainingId, Title = input.Title.Trim(), PageCount = input.PageCount, SortOrder = input.SortOrder };
            db.Documents.Add(document);
            Audit(db, p, input.ReplaceDocumentId is { } target ? CentDocumentReplacement.StageAction(target) : "CREATE_DOCUMENT", document.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(document);
        });
        admin.MapGet("/documents/{id:guid}/upload-state", async (Guid id, CentDbContext db, CancellationToken ct) => {
            var document = await db.Documents.AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
            CentModule.Check(document is not null, "پیش‌نویس پیدا نشد.", 404);
            return Results.Ok(new { document!.Published, uploadedPages = await db.Pages.Where(p => p.DocumentId == id).Select(p => p.Number).ToListAsync(ct) });
        });
        admin.MapPut("/documents/{id:guid}/pages/{page:int}", async (Guid id, int page, int width, int height, HttpContext http, CentDbContext db, IConfiguration config, CancellationToken ct) => {
            var document = await db.Documents.SingleOrDefaultAsync(d => d.Id == id, ct);
            CentModule.Check(document is not null && !document.Published, "فقط صفحات درس پیش‌نویس قابل بارگذاری هستند.", 409);
            CentModule.Check(page >= 1 && page <= document!.PageCount && width is >= 100 and <= 2400 && height is >= 100 and <= 6000, "ابعاد صفحه معتبر نیست.");
            const int maxBytes = 1_500_000;
            CentModule.Check(http.Request.ContentType == "image/webp" && http.Request.ContentLength is > 0 and <= maxBytes, "هر صفحه باید تصویر WebP با حجم حداکثر ۱٫۵ مگابایت باشد.", 413);
            using var stream = new MemoryStream();
            var buffer = new byte[16384]; int count;
            while ((count = await http.Request.Body.ReadAsync(buffer, ct)) > 0) {
                CentModule.Check(stream.Length + count <= maxBytes, "حجم صفحه بیش از حد مجاز است.", 413);
                stream.Write(buffer, 0, count);
            }
            var bytes = stream.ToArray();
            CentModule.Check(bytes.Length >= 20 && Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP", "تصویر WebP معتبر نیست.");
            var row = await db.Pages.SingleOrDefaultAsync(x => x.DocumentId == id && x.Number == page, ct);
            var existingBytes = row?.Image.LongLength ?? 0;
            var documentBytes = await db.Pages.Where(x => x.DocumentId == id).SumAsync(x => (long?)x.Image.Length, ct) ?? 0;
            CentModule.Check(documentBytes - existingBytes + bytes.LongLength <= 60L * 1024 * 1024, "مجموع صفحات این درس بیش از ۶۰ مگابایت است؛ فایل را به چند درس تقسیم کنید.", 413);
            var totalBytes = await db.Pages.SumAsync(x => (long?)x.Image.Length, ct) ?? 0;
            var maximum = await CentAdminSettings.ContentStorageLimit(db, config, ct);
            CentModule.Check(totalBytes - existingBytes + bytes.LongLength <= maximum, "ظرفیت تعیین‌شده برای محتوای Cent تکمیل شده است. تنظیم ظرفیت را بررسی کنید.", 413);
            if (row is null) { row = new CentDocumentPage { DocumentId = id, Number = page }; db.Pages.Add(row); }
            row.Image = bytes; row.Width = width; row.Height = height; await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
        admin.MapPost("/documents/{id:guid}/publish", async (Guid id, PublishInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            var document = await db.Documents.SingleOrDefaultAsync(d => d.Id == id, ct);
            CentModule.Check(document is not null && !document.Published, "درس پیدا نشد یا قبلاً منتشر شده است.", 409);
            CentModule.Check(!await db.Audit.AnyAsync(a => a.EntityId == id && a.Action.StartsWith(CentDocumentReplacement.StagePrefix), ct),
                "این پیش‌نویس برای جایگزینی PDF یک درس موجود است.", 409, "replacement_draft");
            var complete = document!.SourceId is {} sourceId
                ? await db.SourceSections.CountAsync(s => s.SourceId == sourceId, ct) == document.PageCount
                : await db.Pages.CountAsync(x => x.DocumentId == id, ct) == document.PageCount;
            CentModule.Check(complete, "همه صفحات باید پیش از انتشار بارگذاری شوند.", 409);
            if (document.SourceId is {} htmlSource) {
                var source = await db.Sources.SingleAsync(s => s.Id == htmlSource, ct);
                foreach (var section in await db.SourceSections.Where(s => s.SourceId == htmlSource).ToArrayAsync(ct))
                    CentEducationalContent.Fragment(section.Html, source.ImportKey);
            }
            if (input.Title is not null) document.Title = CentAdminManagement.Required(input.Title, 200, "عنوان درس");
            if (input.SortOrder is { } order) {
                CentModule.Check(order is >= 0 and <= 10000, "ترتیب نمایش باید بین ۰ و ۱۰۰۰۰ باشد.");
                document.SortOrder = order;
            }
            AddSections(db, document, input.Sections);
            document.Published = true; Audit(db, p, "PUBLISH_DOCUMENT", id); await db.SaveChangesAsync(ct); return Results.Ok(document);
        });
        admin.MapDelete("/documents/{id:guid}", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var row = await CentAdminManagement.Find(db.Documents, id, "منبع", ct);
            CentAdminManagement.Block(await db.Notes.AnyAsync(x => x.DocumentId == id, ct), "یادداشت‌های دانشجویان");
            CentAdminManagement.Block(await db.Progress.AnyAsync(x => x.DocumentId == id, ct), "پیشرفت مطالعه دانشجویان");
            CentAdminManagement.Block(row.SourceId != null, "منبع واردشده از بسته محتوا");
            if (row.Published) CentAdminManagement.Block(await db.Entitlements.AnyAsync(x => x.TrainingId == row.TrainingId, ct) ||
                await db.Trainings.AnyAsync(x => x.Id == row.TrainingId && x.IncludedInSubscription && db.Entitlements.Any(e => e.Kind == "SUBSCRIPTION"), ct), "دسترسی خریداری‌شده به آموزش یا اشتراک مطالعه");
            await db.Pages.Where(x => x.DocumentId == id).ExecuteDeleteAsync(ct);
            await db.Sections.Where(x => x.DocumentId == id).ExecuteDeleteAsync(ct);
            db.Documents.Remove(row); Audit(db, p, row.Published ? "DELETE_DOCUMENT" : "DELETE_DRAFT", id); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return Results.NoContent();
        });
        group.MapPost("/admin/entitlements/{id:guid}/revoke", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            var count = await db.Entitlements.Where(e => e.Id == id && e.RevokedAt == null).ExecuteUpdateAsync(u => u.SetProperty(e => e.RevokedAt, DateTimeOffset.UtcNow), ct);
            CentModule.Check(count == 1, "دسترسی پیدا نشد.", 404); Audit(db, p, "REVOKE_ENTITLEMENT_OK", id); await db.SaveChangesAsync(ct); await transaction.CommitAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization("CentAdmin:finance");
        group.MapCentAdminConsole();
    }

    internal static void Audit(CentDbContext db, ClaimsPrincipal p, string action, Guid entityId) =>
        db.Audit.Add(new CentAuditEvent { ActorId = p.UserId(), Action = action, EntityId = entityId });

    internal static void AddSections(CentDbContext db, CentDocument document, SectionInput[]? sections)
    {
        CentModule.Check(sections is { Length: <= 200 } && sections.All(s => s?.Title is { Length: > 0 and <= 200 } &&
            s.StartPage >= 1 && s.StartPage <= document.PageCount), "فهرست بخش‌ها معتبر نیست.");
        foreach (var section in sections!) db.Sections.Add(new CentSection { DocumentId = document.Id, Title = section.Title.Trim(), StartPage = section.StartPage });
    }
}
