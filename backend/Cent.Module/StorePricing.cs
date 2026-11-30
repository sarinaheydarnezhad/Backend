using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed record SalePlan(int Months, long PriceRial, long? SalePriceRial)
{
    public long PayableRial => SalePriceRial ?? PriceRial;
}

public sealed record StorePackage(string Id, string Title, string[] SubjectIds, SalePlan[] Plans, bool Active);
public sealed record CartSelection(string Id, int Months, bool IsPackage);
public sealed record CartQuoteItem(CartSelection Selection, string Title, string[] SubjectIds, SalePlan Plan);

internal static class CentStorePricing
{
    private sealed record CoursePricingInput(SalePlan[] Plans);
    private sealed record PackageInput(string Title, string[] SubjectIds, SalePlan[] Plans, bool Active);

    public static SalePlan[] CoursePlans(string? json, long legacyPrice) =>
        json is null ? [new(12, legacyPrice, null)] : Read<SalePlan[]>(json);

    public static async Task<StorePackage[]> Packages(CentDbContext db, CancellationToken ct) =>
        (await db.Set<CentRecommendedBundle>().AsNoTracking().Where(b => b.PlansJson != null)
            .OrderBy(b => b.Title).ThenBy(b => b.Id).ToListAsync(ct))
        .Select(b => new StorePackage(b.Id, b.Title, Read<string[]>(b.SubjectsJson), Read<SalePlan[]>(b.PlansJson!), b.Active)).ToArray();

    public static async Task<CartQuoteItem[]> Resolve(CentDbContext db, CartSelection[]? selections,
        SubjectCatalogItem[] catalog, CancellationToken ct)
    {
        CentModule.Check(selections is { Length: >= 1 } && selections.Length <= catalog.Length &&
            selections.All(s => s is not null && !string.IsNullOrWhiteSpace(s.Id) && s.Months is >= 0 and <= 12),
            "سبد خرید معتبر نیست.", 400, "invalid_cart");
        var packages = selections!.Any(s => s.IsPackage) ? await Packages(db, ct) : [];
        var items = new List<CartQuoteItem>();
        var subjects = new HashSet<string>();
        foreach (var selection in selections!) {
            var package = selection.IsPackage ? packages.SingleOrDefault(p => p.Id == selection.Id && p.Active) : null;
            var course = selection.IsPackage ? null : catalog.SingleOrDefault(s => s.SubjectId == selection.Id && s.Available);
            var ids = package?.SubjectIds ?? (course is null ? [] : [course.SubjectId]);
            var plans = package?.Plans ?? course?.Plans ?? [];
            var plan = plans.SingleOrDefault(p => p.Months == selection.Months);
            CentModule.Check(plan is not null && ids.All(id => catalog.Any(s => s.SubjectId == id && s.Available)),
                "یکی از گزینه‌های سبد خرید دیگر قابل خرید نیست.", 409, "subject_unavailable");
            CentModule.Check(ids.All(subjects.Add), "هر درس فقط یک بار می‌تواند در سبد خرید باشد.", 400, "duplicate_subject");
            items.Add(new(selection, package?.Title ?? course!.Title, ids, plan!));
        }
        return items.ToArray();
    }

    private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, CentSubjectCommerce.Json)!;
    private static string Write<T>(T value) => JsonSerializer.Serialize(value, CentSubjectCommerce.Json);

    private static string ValidatePlans(SalePlan[]? plans, int minimum, bool required)
    {
        CentModule.Check(plans is { Length: <= 13 } && (!required || plans.Length > 0) &&
            plans.All(p => p is not null && p.Months is >= 0 and <= 12 && p.PriceRial >= minimum && p.PriceRial <= 1_000_000_000_000 &&
                (p.SalePriceRial is null || p.SalePriceRial >= minimum && p.SalePriceRial < p.PriceRial)) &&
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
        admin.MapPut("/store-packages/{id:guid}", async (Guid id, PackageInput input,
            ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            var title = input.Title?.Trim();
            var ids = input.SubjectIds;
            CentModule.Check(id != Guid.Empty && title is { Length: > 0 and <= 200 } && ids is { Length: >= 2 } &&
                ids.Distinct().Count() == ids.Length, "عنوان بسته و دست‌کم دو درس را وارد کنید.");
            var courses = await db.Set<CentSubjectOffer>().Where(o => ids!.Contains(o.SubjectId)).CountAsync(ct);
            CentModule.Check(courses == ids!.Length, "یکی از درس‌های بسته معتبر نیست.");
            var plans = ValidatePlans(input.Plans, ids.Length, true);
            var key = id.ToString();
            var row = await db.Set<CentRecommendedBundle>().FindAsync([key], ct);
            CentModule.Check(row is null || row.PlansJson is not null, "شناسهٔ بسته تکراری است.", 409);
            if (row is null) { row = new() { Id = key }; db.Add(row); }
            row.Title = title!;
            row.SubjectsJson = Write(ids.Order(StringComparer.Ordinal));
            row.PlansJson = plans;
            row.Active = input.Active;
            CentAdminEndpoints.Audit(db, actor, "UPDATE_STORE_PACKAGE", id);
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        });
    }
}
