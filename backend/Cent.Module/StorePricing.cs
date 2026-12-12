using System.Security.Claims;
using System.Text.Json;
using Cent.Module.Exams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed record SalePlan(int Months, long PriceRial, long? SalePriceRial)
{
    public long PayableRial => SalePriceRial ?? PriceRial;
}

public sealed record StorePackage(string Id, string Title, string[] SubjectIds, SalePlan[] Plans, bool Active,
    string[] ExamVersionIds, string[] ExamTitles, bool ExamsAvailable);
public sealed record CartSelection(string Id, int Months, bool IsPackage);
public sealed record CartQuoteItem(CartSelection Selection, string Title, string[] SubjectIds, SalePlan Plan, string[]? ExamVersionIds = null);

internal static class CentStorePricing
{
    private sealed record CoursePricingInput(SalePlan[] Plans);
    private sealed record PackageInput(string Title, string[] SubjectIds, SalePlan[] Plans, bool Active, string[]? ExamVersionIds = null);
    private sealed record ExamPriceInput(int Revision, long PriceRial, long? DiscountPriceRial, bool PackageOnly);
    private sealed record ExamOffer(string Id, string Title, int Revision, long PriceRial, long? DiscountPriceRial,
        bool PackageOnly, bool Available);

    public static SalePlan[] CoursePlans(string? json, long legacyPrice) =>
        json is null ? [new(12, legacyPrice, null)] : Read<SalePlan[]>(json);

    private static async Task<ExamOffer[]> ExamOffers(CentDbContext db, CancellationToken ct) =>
        (await db.ExamVersions.AsNoTracking().Where(v => v.Id.StartsWith("custom-") &&
            (v.Status == "PUBLISHED" || v.Status == "ARCHIVED")).ToArrayAsync(ct))
        .Where(v => CentAdminExamDrafts.HasProductId(v.Id))
        .Select(v => (Version: v, Draft: CentAdminExamDrafts.ReadDraft(v)))
        .Where(x => (x.Version.ExamKind ?? x.Draft.Template?.Kind) == "simulator" && !x.Draft.SubscriptionOnly)
        .Select(x => {
            var price = CentAdminExamDrafts.StorePrice(x.Version, x.Draft);
            return new ExamOffer(x.Version.Id, x.Draft.Label, x.Version.Revision, price.Price, price.Discount,
                x.Version.PackageOnly, x.Version.Status == "PUBLISHED" && x.Version.AvailableForNewStarts);
        })
        .OrderBy(x => x.Title).ThenBy(x => x.Id).ToArray();

    public static async Task<StorePackage[]> Packages(CentDbContext db, CancellationToken ct)
    {
        var bundles = await db.Set<CentRecommendedBundle>().AsNoTracking().Where(b => b.PlansJson != null)
            .OrderBy(b => b.Title).ThenBy(b => b.Id).ToArrayAsync(ct);
        var offers = bundles.Any(b => b.ExamVersionIdsJson != null)
            ? (await ExamOffers(db, ct)).ToDictionary(e => e.Id) : new Dictionary<string, ExamOffer>();
        return bundles.Select(b => {
            var exams = b.ExamVersionIdsJson is null ? [] : Read<string[]>(b.ExamVersionIdsJson);
            return new StorePackage(b.Id, b.Title, Read<string[]>(b.SubjectsJson), Read<SalePlan[]>(b.PlansJson!), b.Active, exams,
                exams.Select(id => offers.GetValueOrDefault(id)?.Title ?? "آزمون شبیه‌ساز").ToArray(),
                exams.All(id => offers.GetValueOrDefault(id)?.Available == true));
        }).ToArray();
    }

    public static async Task<CartQuoteItem[]> Resolve(CentDbContext db, CartSelection[]? selections,
        SubjectCatalogItem[] catalog, CancellationToken ct)
    {
        CentModule.Check(selections is { Length: >= 1 } &&
            selections.All(s => s is not null && !string.IsNullOrWhiteSpace(s.Id) && s.Months is >= 0 and <= 12),
            "سبد خرید معتبر نیست.", 400, "invalid_cart");
        var packages = selections!.Any(s => s.IsPackage) ? await Packages(db, ct) : [];
        CentModule.Check(selections!.Length <= catalog.Length + packages.Length,
            "سبد خرید معتبر نیست.", 400, "invalid_cart");
        var items = new List<CartQuoteItem>();
        var subjects = new HashSet<string>();
        var exams = new HashSet<string>();
        foreach (var selection in selections!) {
            var package = selection.IsPackage ? packages.SingleOrDefault(p => p.Id == selection.Id && p.Active) : null;
            var course = selection.IsPackage ? null : catalog.SingleOrDefault(s => s.SubjectId == selection.Id && s.Available);
            var ids = package?.SubjectIds ?? (course is null ? [] : [course.SubjectId]);
            var examIds = package?.ExamVersionIds ?? [];
            var plans = package?.Plans ?? course?.Plans ?? [];
            var plan = plans.SingleOrDefault(p => p.Months == selection.Months);
            CentModule.Check(plan is not null && package?.ExamsAvailable != false && ids.All(id => catalog.Any(s => s.SubjectId == id && s.Available)),
                "یکی از گزینه‌های سبد خرید دیگر قابل خرید نیست.", 409, "subject_unavailable");
            CentModule.Check(ids.All(subjects.Add), "هر درس فقط یک بار می‌تواند در سبد خرید باشد.", 400, "duplicate_subject");
            CentModule.Check(examIds.All(exams.Add), "هر آزمون فقط یک بار می‌تواند در سبد خرید باشد.", 400, "duplicate_exam");
            items.Add(new(selection, package?.Title ?? course!.Title, ids, plan!, examIds.Length > 0 ? examIds : null));
        }
        return items.ToArray();
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, CentSubjectCommerce.Json)!;
    private static string Write<T>(T value) => JsonSerializer.Serialize(value, CentSubjectCommerce.Json);

    private static string ValidatePlans(SalePlan[]? plans, int minimum, bool required, bool allowFree = false)
    {
        CentModule.Check(plans is { Length: <= 13 } && (!required || plans.Length > 0) &&
            plans.All(p => p is not null && p.Months is >= 0 and <= 12 &&
                (p.PriceRial >= minimum || allowFree && p.PriceRial == 0) && p.PriceRial <= 1_000_000_000_000 &&
                (p.SalePriceRial is null || (p.SalePriceRial >= minimum || allowFree && p.SalePriceRial == 0) && p.SalePriceRial < p.PriceRial)) &&
            plans.Select(p => p.Months).Distinct().Count() == plans.Length,
            "برای هر مدت یک قیمت اصلی معتبر و در صورت نیاز یک قیمت تخفیفی کمتر وارد کنید.");
        return Write(plans!.OrderBy(p => p.Months == 0 ? 13 : p.Months));
    }

    public static void Map(RouteGroupBuilder group)
    {
        var admin = group.MapGroup("/admin").RequireAuthorization("CentAdmin:finance");
        admin.MapPut("/subject-offers/{subjectId}/pricing", async (string subjectId, CoursePricingInput input,
            ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var offer = await db.Set<CentSubjectOffer>().FindAsync([subjectId], ct)
                ?? throw new CentException(404, "offer_not_found", "محصول درسی پیدا نشد.");
            offer.PlansJson = ValidatePlans(input.Plans, 1, false);
            CentAdminEndpoints.Audit(db, actor, "UPDATE_COURSE_PRICING", offer.ProductId);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
        admin.MapGet("/store-packages", async (CentDbContext db, CancellationToken ct) =>
            Results.Ok(await Packages(db, ct)));
        admin.MapGet("/simulator-products", async (CentDbContext db, CancellationToken ct) => Results.Ok(await ExamOffers(db, ct)));
        admin.MapPut("/simulator-products/{id}/pricing", async (string id, ExamPriceInput input, ClaimsPrincipal actor,
            CentDbContext db, CancellationToken ct) => {
            CentAdminExamDrafts.ValidatePrice(input.PriceRial, input.DiscountPriceRial, input.PackageOnly);
            CentModule.Check(CentAdminExamDrafts.HasProductId(id), "آزمون شبیه‌ساز منتشرشده پیدا نشد.", 404);
            var row = await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == id && v.Status == "PUBLISHED", ct)
                ?? throw new CentException(404, "exam_not_found", "آزمون شبیه‌ساز منتشرشده پیدا نشد.");
            var draft = CentAdminExamDrafts.ReadDraft(row);
            CentModule.Check((row.ExamKind ?? draft.Template?.Kind) == "simulator" && !draft.SubscriptionOnly, "این آزمون قابل قیمت‌گذاری نیست.", 409);
            CentModule.Check(row.Revision == input.Revision, "آزمون تغییر کرده است. صفحه را دوباره بارگذاری کنید.", 409);
            await CentAdminExamDrafts.SetProduct(db, id, draft.Label, input.PriceRial, input.DiscountPriceRial, ct);
            row.StorePriceRial = input.PriceRial;
            row.StoreDiscountPriceRial = input.DiscountPriceRial;
            row.PackageOnly = input.PackageOnly;
            row.Revision++;
            CentAdminEndpoints.Audit(db, actor, "UPDATE_SIMULATOR_PRICING", CentAdminExamDrafts.ProductId(id));
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateConcurrencyException) { throw new CentException(409, "revision_conflict", "آزمون تغییر کرده است. صفحه را دوباره بارگذاری کنید."); }
            return Results.NoContent();
        });
        admin.MapPut("/store-packages/{id:guid}", async (Guid id, PackageInput input,
            ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var title = input.Title?.Trim();
            var ids = input.SubjectIds ?? [];
            var exams = input.ExamVersionIds ?? [];
            CentModule.Check(id != Guid.Empty && title is { Length: > 0 and <= 200 } &&
                (ids.Length == 0 ? exams.Length > 0 : ids.Length + exams.Length >= 2) &&
                ids.Distinct().Count() == ids.Length && exams.Distinct().Count() == exams.Length,
                "عنوان بسته و دست‌کم یک آزمون یا دو مورد شامل درس و آزمون را وارد کنید.");
            if (ids.Length > 0) {
                var courses = await db.Set<CentSubjectOffer>().Where(o => ids.Contains(o.SubjectId)).CountAsync(ct);
                CentModule.Check(courses == ids.Length, "یکی از درس‌های بسته معتبر نیست.");
            }
            if (exams.Length > 0) {
                var offers = await ExamOffers(db, ct);
                CentModule.Check(exams.All(id => offers.Any(e => e.Id == id && (e.Available || !input.Active))), "یکی از آزمون‌های بسته در دسترس نیست.");
            }
            var plans = ValidatePlans(input.Plans, Math.Max(1, ids.Length), required: true, allowFree: true);
            var key = id.ToString();
            var row = await db.Set<CentRecommendedBundle>().FindAsync([key], ct);
            CentModule.Check(row is null || row.PlansJson is not null, "شناسهٔ بسته تکراری است.", 409);
            if (row is null) { row = new() { Id = key }; db.Add(row); }
            row.Title = title!;
            row.SubjectsJson = Write(ids.Order(StringComparer.Ordinal));
            row.ExamVersionIdsJson = exams.Length > 0 ? Write(exams.Order(StringComparer.Ordinal)) : null;
            row.PlansJson = plans;
            row.Active = input.Active;
            CentAdminEndpoints.Audit(db, actor, "UPDATE_STORE_PACKAGE", id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}
