using System.Data;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

internal static class CentAdminManagement
{
    public sealed record NameInput(string Name);
    public sealed record TitleInput(string Title);
    public sealed record ResourceInput(string Title, int SortOrder);
    public sealed record CourseInput(string Title, string EnglishTitle, int SortOrder, bool Active);
    public sealed record CreateCourseInput(string Code, string Title, string EnglishTitle, int SortOrder, bool Active);
    public sealed record SubscriptionInput(DateTimeOffset StartsAt, DateTimeOffset ExpiresAt);

    public static void Map(RouteGroupBuilder admin)
    {
        var users = admin.MapGroup("/users").RequireAuthorization("CentAdmin:users");
        users.MapPut("/{id:guid}", async (Guid id, NameInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var name = Required(input.Name, 120, "نام کاربر");
            var user = await Find(db.Users, id, "کاربر", ct);
            CentModule.Check(user.Role == "STUDENT" || CentAdminSecurity.Allows(actor.FindFirstValue(ClaimTypes.Role), "roles"), "ویرایش حساب مدیر به مجوز مدیر ارشد نیاز دارد.", 403);
            user.Name = name;
            return await Save(db, actor, "UPDATE_USER", id, ct);
        });
        users.MapDelete("/{id:guid}", async (Guid id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var user = await Find(db.Users, id, "کاربر", ct);
            CentModule.Check(id != actor.UserId(), "حساب خودتان قابل حذف نیست.", 409, "delete_blocked");
            CentModule.Check(user.Role == "STUDENT", "این حساب نقش مدیریتی دارد. ابتدا نقش حساب را از بخش نقش‌ها تغییر دهید.", 409, "delete_blocked");
            Block(await db.Orders.AnyAsync(x => x.UserId == id, ct), "سفارش‌های خرید");
            Block(await db.Entitlements.AnyAsync(x => x.UserId == id, ct) || await db.Set<CentSubjectAccess>().AnyAsync(x => x.UserId == id, ct), "اشتراک‌ها یا دسترسی‌های خریداری‌شده");
            Block(await db.Attempts.AnyAsync(x => x.UserId == id, ct), "سوابق آزمون و تمرین");
            Block(await db.Notes.AnyAsync(x => x.UserId == id, ct) || await db.Progress.AnyAsync(x => x.UserId == id, ct), "یادداشت‌ها یا پیشرفت مطالعه");
            Block(await db.Set<CentSubjectQuote>().AnyAsync(x => x.UserId == id, ct), "پیش‌فاکتورهای خرید");
            Block(await db.ExamContentReleases.AnyAsync(x => x.ReviewedBy == id, ct) || await db.Audit.AnyAsync(x => x.ActorId == id, ct), "سوابق بازبینی یا ممیزی");
            // Authentication records belong to the account and are removed with it.
            await db.Sessions.Where(x => x.UserId == id).ExecuteDeleteAsync(ct);
            await db.GoogleAttempts.Where(x => x.LinkUserId == id).ExecuteDeleteAsync(ct);
            await db.Set<CentSmsChallenge>().Where(x => x.LinkUserId == id).ExecuteDeleteAsync(ct);
            db.Users.Remove(user);
            await Save(db, actor, "DELETE_USER", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });

        var content = admin.MapGroup("").RequireAuthorization("CentAdmin:content");
        content.MapPut("/resources/{id:guid}", async (Guid id, ResourceInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var document = await Find(db.Documents, id, "منبع", ct);
            document.Title = Required(input.Title, 200, "عنوان منبع");
            CentModule.Check(input.SortOrder is >= -1 and <= 10000, "ترتیب نمایش باید بین منفی ۱ و ۱۰۰۰۰ باشد.");
            document.SortOrder = input.SortOrder;
            return await Save(db, actor, "UPDATE_DOCUMENT", id, ct);
        });
        content.MapDelete("/trainings/{id:guid}", async (Guid id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await Find(db.Trainings, id, "آموزش", ct);
            Block(await db.Documents.AnyAsync(x => x.TrainingId == id, ct), "منابع آموزشی");
            Block(await db.Courses.AnyAsync(x => x.TrainingId == id, ct), "درس‌های نقشه محتوا");
            Block(await db.Products.AnyAsync(x => x.TrainingId == id, ct), "محصولات فروشگاه");
            Block(await db.Orders.AnyAsync(x => x.TrainingId == id, ct) || await db.Entitlements.AnyAsync(x => x.TrainingId == id, ct), "سفارش‌ها یا دسترسی‌های خریداری‌شده");
            db.Trainings.Remove(row);
            await Save(db, actor, "DELETE_TRAINING", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        content.MapPost("/curriculum/courses", async (CreateCourseInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var code = input.Code?.Trim().ToLowerInvariant();
            CentModule.Check(code is { Length: > 0 and <= 24 } && char.IsAsciiLetterLower(code[0]) &&
                code.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-'),
                "شناسه محتوا باید با حرف انگلیسی شروع شود و فقط حروف انگلیسی، عدد و خط تیره داشته باشد.");
            var course = new CentCourse { Code = code!, Title = Required(input.Title, 256, "عنوان درس"),
                EnglishTitle = input.EnglishTitle?.Trim() ?? "", SortOrder = input.SortOrder, Active = input.Active };
            CentModule.Check(course.EnglishTitle.Length <= 256 && course.SortOrder is >= -1 and <= 10000,
                "عنوان انگلیسی یا ترتیب نمایش معتبر نیست.");
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            CentModule.Check(!await db.Courses.AnyAsync(c => c.Code == code, ct), "شناسه محتوا قبلاً ثبت شده است.", 409);
            db.Courses.Add(course);
            await Save(db, actor, $"CREATE_COURSE:{code}", Guid.Empty, ct);
            await transaction.CommitAsync(ct);
            return Results.Ok(course);
        });
        content.MapPut("/curriculum/courses/{code}", async (string code, CourseInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var course = await Find(db.Courses, code, "درس", ct);
            course.Title = Required(input.Title, 256, "عنوان درس");
            CentModule.Check(input.EnglishTitle is { Length: <= 256 }, "عنوان انگلیسی باید حداکثر ۲۵۶ نویسه باشد.");
            course.EnglishTitle = input.EnglishTitle.Trim();
            CentModule.Check(input.SortOrder is >= -1 and <= 10000, "ترتیب نمایش باید بین منفی ۱ و ۱۰۰۰۰ باشد.");
            course.SortOrder = input.SortOrder;
            course.Active = input.Active;
            return await Save(db, actor, $"UPDATE_COURSE:{course.Code}", Guid.Empty, ct);
        });
        content.MapDelete("/curriculum/courses/{code}", async (string code, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var course = await Find(db.Courses, code, "درس", ct);
            var key = course.Code;
            Block(await db.Sources.AnyAsync(x => x.CourseCode == key, ct) || await db.Chapters.AnyAsync(x => x.CourseCode == key, ct) || await db.Topics.AnyAsync(x => x.CourseCode == key, ct), "منابع، فصل‌ها یا موضوع‌های نقشه محتوا");
            Block(await db.Questions.AnyAsync(x => x.Subject == key, ct), "بانک سؤال");
            Block(await db.Set<CentSubjectOffer>().AnyAsync(x => x.SubjectId == key, ct) || await db.Set<CentSubjectAccess>().AnyAsync(x => x.SubjectId == key, ct) || await db.Set<CentSubjectOrderLine>().AnyAsync(x => x.SubjectId == key, ct), "پیشنهاد فروش، سفارش یا دسترسی موضوعی");
            Block(Curriculum.CurriculumIdentity.Courses.Any(x => x.Code == key), "ساختار اصلی برنامه درسی");
            db.Courses.Remove(course);
            await Save(db, actor, $"DELETE_COURSE:{key}", Guid.Empty, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });

        var finance = admin.MapGroup("").RequireAuthorization("CentAdmin:finance");
        finance.MapPut("/orders/{id:guid}", async (Guid id, TitleInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var order = await Find(db.Orders, id, "سفارش", ct);
            order.Title = Required(input.Title, 200, "عنوان سفارش");
            return await Save(db, actor, "UPDATE_ORDER_TITLE", id, ct);
        });
        finance.MapDelete("/orders/{id:guid}", async (Guid id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await Find(db.Orders, id, "سفارش", ct);
            Block(row.Status == "PAID" || row.PaidAt != null || row.Reference != null || row.Authority != null || await db.PaymentEvents.AnyAsync(x => x.OrderId == id, ct), "تراکنش درگاه یا سابقه پرداخت");
            Block(await db.Entitlements.AnyAsync(x => x.OrderId == id, ct) || await db.Set<CentSubjectAccess>().AnyAsync(x => x.OrderId == id, ct), "اشتراک یا دسترسی خریداری‌شده");
            Block(await db.Set<CentSubjectOrder>().AnyAsync(x => x.OrderId == id, ct) || await db.Set<CentSubjectQuote>().AnyAsync(x => x.OrderId == id, ct) || await db.Set<CentSubjectOrderLine>().AnyAsync(x => x.OrderId == id, ct), "پیش‌فاکتور یا اقلام خرید موضوعی");
            Block(row.Status == "PENDING", "فرایند پرداخت باز");
            db.Orders.Remove(row);
            await Save(db, actor, "DELETE_ORDER", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        finance.MapPut("/subscriptions/{id:guid}", async (Guid id, SubscriptionInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var row = await Find(db.Entitlements.Where(x => x.Kind == "SUBSCRIPTION"), id, "اشتراک", ct);
            CentModule.Check(input.StartsAt.Year >= 2000 && input.ExpiresAt > input.StartsAt, "تاریخ پایان باید بعد از تاریخ شروع معتبر باشد.");
            row.StartsAt = input.StartsAt;
            row.ExpiresAt = input.ExpiresAt;
            return await Save(db, actor, "UPDATE_SUBSCRIPTION_DATES", id, ct);
        });
        finance.MapDelete("/subscriptions/{id:guid}", async (Guid id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await Find(db.Entitlements.Where(x => x.Kind == "SUBSCRIPTION"), id, "اشتراک", ct);
            Block(await db.Set<CentSubjectAccess>().AnyAsync(x => x.EntitlementId == id, ct), "دسترسی‌های موضوعی");
            CentModule.Check(!await db.Orders.AnyAsync(x => x.Id == row.OrderId, ct), "این اشتراک به سابقه سفارش متصل است. برای قطع دسترسی از گزینه لغو اشتراک استفاده کنید.", 409, "delete_blocked");
            db.Entitlements.Remove(row);
            await Save(db, actor, "DELETE_SUBSCRIPTION", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        finance.MapDelete("/products/{id:guid}", async (Guid id, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await Find(db.Products, id, "محصول", ct);
            Block(await db.Orders.AnyAsync(x => x.ProductId == id, ct) || await db.Set<CentSubjectOrderLine>().AnyAsync(x => x.ProductId == id, ct), "سفارش‌ها یا اقلام خرید موضوعی");
            Block(await db.Set<CentSubjectOffer>().AnyAsync(x => x.ProductId == id, ct), "پیشنهاد فروش موضوعی");
            Block(row.Kind is not ("TRAINING" or "SUBSCRIPTION"), "قرارداد فروش موضوعی");
            db.Products.Remove(row);
            await Save(db, actor, "DELETE_PRODUCT", id, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        finance.MapDelete("/subject-offers/{code}", async (string code, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var offer = await Find(db.Set<CentSubjectOffer>(), code, "پیشنهاد فروش", ct);
            Block(await db.Orders.AnyAsync(x => x.ProductId == offer.ProductId, ct) || await db.Set<CentSubjectOrderLine>().AnyAsync(x => x.ProductId == offer.ProductId, ct) || await db.Set<CentSubjectAccess>().AnyAsync(x => x.SubjectId == offer.SubjectId, ct), "سفارش یا دسترسی خریداری‌شده؛ می‌توانید فروش را متوقف کنید");
            Block(offer.Available, "فروش فعال؛ ابتدا فروش را متوقف کنید");
            var openQuotes = db.Set<CentSubjectQuote>().AsNoTracking().Where(x => x.OrderId == null && x.ExpiresAt > DateTimeOffset.UtcNow).Select(x => x.PayloadJson);
            await foreach (var payload in openQuotes.AsAsyncEnumerable().WithCancellation(ct))
                Block(JsonSerializer.Deserialize<SubjectQuote>(payload, CentSubjectCommerce.Json)?.SubjectIds.Contains(offer.SubjectId) == true, "پیش‌فاکتور معتبر همین درس");
            db.Remove(offer);
            await Save(db, actor, $"DELETE_OFFER:{offer.SubjectId}", offer.ProductId, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }

    internal static async Task<T> Find<T>(IQueryable<T> query, Guid id, string label, CancellationToken ct) where T : class =>
        await query.SingleOrDefaultAsync(x => EF.Property<Guid>(x, "Id") == id, ct) ?? throw new CentException(404, "not_found", $"{label} پیدا نشد.");

    private static async Task<T> Find<T>(DbSet<T> rows, string key, string label, CancellationToken ct) where T : class =>
        await rows.FindAsync([key], ct) ?? throw new CentException(404, "not_found", $"{label} پیدا نشد.");

    internal static string Required(string? input, int max, string label)
    {
        var value = input?.Trim();
        CentModule.Check(!string.IsNullOrEmpty(value) && value.Length <= max, $"{label} باید بین ۱ تا {max} نویسه باشد.");
        return value!;
    }

    internal static void Block(bool related, string label) =>
        CentModule.Check(!related, $"حذف ممکن نیست. این رکورد به «{label}» مرتبط است.", 409, "delete_blocked");

    internal static async Task<IResult> Save(CentDbContext db, ClaimsPrincipal actor, string action, Guid id, CancellationToken ct)
    {
        CentAdminEndpoints.Audit(db, actor, action, id);
        await db.SaveChangesAsync(ct);
        return Results.NoContent();
    }
}
