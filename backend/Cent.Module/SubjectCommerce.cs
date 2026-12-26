using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

public sealed record SubjectQuoteLine(string SubjectId, Guid ProductId, string Title, string ContentReleaseId,
    long ListRial, long DiscountRial, long PayableRial, DateTimeOffset? CurrentAccessEnd, int Months = 12);
public sealed record SubjectQuote(Guid Id, string[] SubjectIds, int DistinctCount, long SubtotalRial, int DiscountPercent,
    long DiscountRial, long PayableRial, string Currency, string PricingVersion, string TermPolicy,
    DateTimeOffset ExpiresAt, SubjectQuoteLine[] Lines, CartQuoteItem[]? Items = null, CentAppliedDiscount? CodeDiscount = null,
    SimulatorBonus? SimulatorBonus = null);
public static class CentSubjectPricing
{
    public const string Version = "subject-irr-2026-v1";
    public const string TermPolicy = "utc-paid-or-contiguous-end-plus-12-calendar-months-v1";
    public const string CartVersion = "store-cart-v1";
    public const string CartTermPolicy = "utc-calendar-months-or-permanent-v1";
}

public sealed class CentSubjectCommerce(CentDbContext db, CentGateway gateway)
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public async Task<SubjectQuote> Quote(Guid owner, string[] subjects, CancellationToken ct)
    {
        CentModule.Check(subjects is { Length: >= 1 }, "حداقل یک درس انتخاب کنید.", 400, "invalid_subject_count");
        CentModule.Check(subjects!.Distinct(StringComparer.Ordinal).Count() == subjects.Length, "هر درس فقط یک بار قابل انتخاب است.", 400, "duplicate_subject");
        var catalog = await CentSubjectCatalog.Read(db, ct);
        CentModule.Check(subjects.All(id => catalog.Any(s => s.SubjectId == id)), "درس انتخاب‌شده معتبر نیست.", 400, "unknown_subject");
        return await QuoteCart(owner, subjects.Order(StringComparer.Ordinal).Select(id => new CartSelection(id, 12, false)).ToArray(), catalog, ct);
    }

    public async Task<SubjectQuote> QuoteCart(Guid owner, CartSelection[] selections, CancellationToken ct) =>
        await QuoteCart(owner, selections, await CentSubjectCatalog.Read(db, ct), ct);

    private async Task<SubjectQuote> QuoteCart(Guid owner, CartSelection[] selections, SubjectCatalogItem[] catalog, CancellationToken ct)
    {
        var items = await CentStorePricing.Resolve(db, selections, catalog, ct);
        await CheckSimulatorPackages(owner, items, ct);
        var bonus = await CentStorePricing.Bonus(db, ct);
        if (bonus is not null && selections.Any(s => s.IsPackage && s.Id == bonus.PackageId))
            CentModule.Check(!await CentStorePricing.HasReceivedExam(db, owner, bonus.ExamVersionId, ct),
                "این آزمون رایگان قبلاً به حساب شما اضافه شده است.", 409, "already_owned");
        if (bonus is not null && (items.Any(i => (i.ExamVersionIds ?? []).Contains(bonus.ExamVersionId)) ||
            await CentStorePricing.HasReceivedExam(db, owner, bonus.ExamVersionId, ct))) bonus = null;
        var lines = new List<SubjectQuoteLine>();
        foreach (var item in items) {
            var count = item.SubjectIds.Length;
            var discount = item.Plan.PriceRial - item.Plan.PayableRial;
            for (var i = 0; i < count; i++) {
                var subject = catalog.Single(s => s.SubjectId == item.SubjectIds[i]);
                await CheckCourseNotOwned(db, owner, subject.TrainingId, ct);
                // Allocate the package total exactly across its course records.
                var payable = item.Plan.PayableRial / count + (i < item.Plan.PayableRial % count ? 1 : 0);
                var off = discount / count + (i < discount % count ? 1 : 0);
                lines.Add(new(subject.SubjectId, subject.ProductId!.Value, subject.Title, subject.ContentReleaseId,
                    payable + off, off, payable, null, item.Plan.Months));
            }
        }
        return await SaveQuote(owner, new(Guid.NewGuid(), lines.Select(l => l.SubjectId).ToArray(), lines.Count,
            items.Sum(i => i.Plan.PriceRial), 0, items.Sum(i => i.Plan.PriceRial - i.Plan.PayableRial), items.Sum(i => i.Plan.PayableRial), "IRR",
            CentSubjectPricing.CartVersion, CentSubjectPricing.CartTermPolicy, DateTimeOffset.UtcNow.AddMinutes(15), lines.ToArray(), items,
            SimulatorBonus: bonus), ct);
    }

    private async Task<SubjectQuote> SaveQuote(Guid owner, SubjectQuote quote, CancellationToken ct)
    {
        db.Add(new CentSubjectQuote { Id = quote.Id, UserId = owner, ExpiresAt = quote.ExpiresAt, PayloadJson = JsonSerializer.Serialize(quote, Json) });
        await db.SaveChangesAsync(ct);
        return quote;
    }

    public async Task<SubjectQuote> ApplyDiscount(Guid owner, Guid quoteId, string? code, CancellationToken ct)
    {
        var row = await db.Set<CentSubjectQuote>().AsNoTracking().SingleOrDefaultAsync(q => q.Id == quoteId && q.UserId == owner, ct)
            ?? throw new CentException(404, "quote_not_found", "پیش‌فاکتور پیدا نشد.");
        var quote = JsonSerializer.Deserialize<SubjectQuote>(row.PayloadJson, Json)!;
        CentModule.Check(row.OrderId is null && row.ExpiresAt > DateTimeOffset.UtcNow && quote.CodeDiscount is null,
            "برای اعمال کد تخفیف، پیش‌فاکتور تازه بگیرید.", 409, "quote_expired");
        var discount = await CentDiscountCodes.Preview(db, owner, code, quote.PayableRial, ct);
        // Allocate the adjustment across the order lines without losing any rial to rounding.
        long runningPayable = 0, allocated = 0;
        var lines = quote.Lines.Select(line => {
            runningPayable += line.PayableRial;
            var cumulativeDiscount = (long)((decimal)runningPayable * discount.AmountRial / quote.PayableRial);
            var share = cumulativeDiscount - allocated;
            allocated = cumulativeDiscount;
            return line with { PayableRial = line.PayableRial - share, DiscountRial = line.DiscountRial + share };
        }).ToArray();
        return await SaveQuote(owner, quote with { Id = Guid.NewGuid(), Lines = lines, CodeDiscount = discount,
            DiscountRial = quote.DiscountRial + discount.AmountRial, PayableRial = quote.PayableRial - discount.AmountRial }, ct);
    }

    private async Task CheckSimulatorPackages(Guid owner, CartQuoteItem[] items, CancellationToken ct)
    {
        var packages = items.Where(i => i.SubjectIds.Length == 0 && i.ExamVersionIds is { Length: > 0 }).ToArray();
        if (packages.Length == 0) return;
        var active = await Exams.CentExamStore.PackageAccess(db, owner, DateTime.UtcNow)
            .Select(a => a.ExamVersionId).ToHashSetAsync(ct);
        CentModule.Check(!packages.Any(p => p.ExamVersionIds!.All(active.Contains)),
            "به همهٔ آزمون‌های این بسته از قبل دسترسی داری.", 409, "already_owned");
    }

    private static async Task CheckCourseNotOwned(CentDbContext db, Guid owner, Guid? trainingId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var owned = await db.Entitlements.AnyAsync(e => e.UserId == owner && e.Kind == "TRAINING" &&
            e.TrainingId == trainingId && e.RevokedAt == null && (e.ExpiresAt == null || e.ExpiresAt > now), ct) ||
            await (from a in db.Set<CentSubjectAccess>() join e in db.Entitlements on a.EntitlementId equals e.Id
                join c in db.Courses on a.SubjectId equals c.Code
                where a.UserId == owner && c.TrainingId == trainingId && a.RevokedAt == null &&
                    e.RevokedAt == null && (a.ExpiresAt == null || a.ExpiresAt > now) select a.Id).AnyAsync(ct);
        CentModule.Check(!owned, "برای این درس از قبل دسترسی داری.", 409, "already_owned");
    }

    private static async Task CheckPendingCourseOrder(CentDbContext db, Guid owner, Guid? trainingId, CancellationToken ct)
    {
        var pending = await db.Orders.AnyAsync(o => o.UserId == owner && o.Status == "PENDING" &&
            o.Kind == "TRAINING" && o.TrainingId == trainingId && o.Authority != null, ct) ||
            await (from l in db.Set<CentSubjectOrderLine>() join o in db.Orders on l.OrderId equals o.Id
                join c in db.Courses on l.SubjectId equals c.Code
                where o.UserId == owner && o.Status == "PENDING" && c.TrainingId == trainingId
                select o.Id).AnyAsync(ct);
        CentModule.Check(!pending, "برای این درس یک پرداخت در انتظار داری؛ ابتدا همان سفارش را بررسی کن.", 409, "pending_subject_order");
    }

    private async Task<DateTimeOffset?> CurrentEnd(Guid user, string subject, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var rows = await (from a in db.Set<CentSubjectAccess>().AsNoTracking() join e in db.Entitlements on a.EntitlementId equals e.Id
            where a.UserId == user && a.SubjectId == subject && a.RevokedAt == null && e.RevokedAt == null && a.ExpiresAt > now
            select a).ToListAsync(ct);
        // Only contiguous coverage can postpone a renewal; a separated future
        // interval cannot consume time paid for today.
        var end = now;
        foreach (var row in rows.OrderBy(a => a.StartsAt)) if (row.StartsAt <= end && row.ExpiresAt is { } expires && expires > end) end = expires;
        return end > now ? end : null;
    }
    public async Task<object> Checkout(Guid owner, Guid quoteId, Guid requestId, bool acceptRenewal, string email, CancellationToken ct)
    {
        CentModule.Check(requestId != Guid.Empty, "شناسه درخواست لازم است.");
        CentOrder order;
        await using (var tx = await db.Database.BeginTransactionAsync(ct)) {
            await Lock(owner, ct);
            var prior = await db.Orders.SingleOrDefaultAsync(o => o.UserId == owner && o.RequestId == requestId, ct);
            var row = await db.Set<CentSubjectQuote>().SingleOrDefaultAsync(q => q.Id == quoteId && q.UserId == owner, ct);
            CentModule.Check(row is not null, "پیش‌فاکتور پیدا نشد.", 404, "quote_not_found");
            if (prior is not null) {
                CentModule.Check(await db.Set<CentSubjectOrder>().AnyAsync(s => s.OrderId == prior.Id && s.QuoteId == quoteId, ct), "شناسه درخواست برای خرید دیگری استفاده شده است.", 409, "request_conflict");
                order = prior;
            } else if (row!.OrderId is { } existingId) order = await db.Orders.SingleAsync(o => o.Id == existingId && o.UserId == owner, ct);
            else {
                CentModule.Check(row!.ExpiresAt > DateTimeOffset.UtcNow, "اعتبار پیش‌فاکتور تمام شده؛ قیمت را دوباره دریافت کن.", 409, "quote_expired");
                var q = JsonSerializer.Deserialize<SubjectQuote>(row.PayloadJson, Json)!;
                var bonus = await CentStorePricing.Bonus(db, ct);
                if (bonus is not null && q.Items?.Any(i => i.Selection.IsPackage && i.Selection.Id == bonus.PackageId) == true)
                    CentModule.Check(!await CentStorePricing.HasReceivedExam(db, owner, bonus.ExamVersionId, ct),
                        "این آزمون رایگان قبلاً به حساب شما اضافه شده است.", 409, "already_owned");
                var catalog = await CentSubjectCatalog.Read(db, ct);
                CentModule.Check(q.Lines.All(l => catalog.Any(s => s.SubjectId == l.SubjectId && s.Available &&
                    s.ProductId == l.ProductId && s.ContentReleaseId == l.ContentReleaseId)), "وضعیت درس تغییر کرده؛ دوباره انتخاب کن.", 409, "subject_unavailable");
                if (q.Items is { } items) {
                    await CheckSimulatorPackages(owner, items, ct);
                    var current = await CentStorePricing.Resolve(db, items.Select(i => i.Selection).ToArray(), catalog, ct);
                    CentModule.Check(items.Zip(current).All(pair => pair.First.Plan == pair.Second.Plan &&
                        pair.First.SubjectIds.SequenceEqual(pair.Second.SubjectIds) &&
                        (pair.First.ExamVersionIds ?? []).SequenceEqual(pair.Second.ExamVersionIds ?? [])),
                        "قیمت یا محتوای سبد تغییر کرده؛ دوباره پیش‌فاکتور بگیر.", 409, "cart_changed");
                }
                foreach (var line in q.Lines) {
                    var trainingId = catalog.Single(s => s.SubjectId == line.SubjectId).TrainingId;
                    await CheckCourseNotOwned(db, owner, trainingId, ct);
                    await CheckPendingCourseOrder(db, owner, trainingId, ct);
                }
                var title = string.Join("، ", q.Items?.Select(i => i.Title) ?? q.Lines.Select(l => l.Title));
                if (q.CodeDiscount is { } discount) {
                    var current = await CentDiscountCodes.Reserve(db, owner, discount.Id, q.PayableRial + discount.AmountRial, ct);
                    CentModule.Check(current == discount, "مبلغ تخفیف تغییر کرده است. کد را دوباره اعمال کنید.", 409, "discount_changed");
                }
                var provider = q.PayableRial == 0 ? CentGateway.NoPaymentProvider : gateway.Provider;
                gateway.CheckReady(provider, q.PayableRial);
                order = new CentOrder { UserId = owner, ProductId = q.Lines.FirstOrDefault()?.ProductId, RequestId = requestId,
                    Kind = "SUBJECT_ORDER", Title = title.Length <= 200 ? title : title[..199] + "…", AmountRial = q.PayableRial,
                    Provider = provider, DiscountCodeId = q.CodeDiscount?.Id };
                db.Orders.Add(order); row.OrderId = order.Id;
                db.Add(new CentSubjectOrder { OrderId = order.Id, QuoteId = q.Id, PayloadJson = row.PayloadJson });
                foreach (var l in q.Lines) db.Add(new CentSubjectOrderLine { OrderId = order.Id, SubjectId = l.SubjectId,
                    ProductId = l.ProductId, ContentReleaseId = l.ContentReleaseId, ListRial = l.ListRial, DiscountRial = l.DiscountRial, PayableRial = l.PayableRial });
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        return await Initiate(owner, order.Id, email, ct);
    }
    public async Task<object> Initiate(Guid owner, Guid orderId, string email, CancellationToken ct)
    {
        CentOrder order;
        await using (var tx = await db.Database.BeginTransactionAsync(ct)) {
            await Lock(owner, ct);
            order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId && o.UserId == owner, ct)
                ?? throw new CentException(404, "order_not_found", "سفارش پیدا نشد.");
            var companion = await db.Set<CentSubjectOrder>().SingleAsync(s => s.OrderId == orderId, ct);
            if (order.Provider == CentGateway.NoPaymentProvider && order.Status == "PENDING") {
                order = await new CentPayments(db, gateway).Fulfill(order, null, ct);
                await tx.CommitAsync(ct);
                return new { order.Id, order.Status, order.AmountRial, order.Provider, redirectUrl = gateway.OrderResultUrl(order) };
            }
            if (order.Authority is null && order.Status == "PENDING") {
                gateway.CheckReady(order.Provider, order.AmountRial);
                CentModule.Check(companion.InitiationState == "NOT_STARTED", "نتیجه اتصال قبلی به درگاه مشخص نیست؛ این سفارش نیاز به بررسی پشتیبانی دارد.", 409, "initiation_uncertain");
                companion.InitiationState = "REQUESTING";
                await db.SaveChangesAsync(ct);
            }
            await tx.CommitAsync(ct);
        }
        if (order.Authority is null && order.Status == "PENDING") {
            // REQUESTING commits before the external side effect. A crash or
            // uncertain response cannot silently create a second authority.
            try {
                var authority = await gateway.Request(order, email, ct);
                await db.Orders.Where(o => o.Id == order.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Authority, authority), ct);
                await db.Set<CentSubjectOrder>().Where(s => s.OrderId == order.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.InitiationState, "READY"), ct);
                db.PaymentEvents.Add(new() { OrderId = order.Id, Action = "REQUEST", Code = 100 }); await db.SaveChangesAsync(ct);
                order.Authority = authority;
            } catch (CentException e) when (e.Code == "gateway_rejected") {
                await db.Set<CentSubjectOrder>().Where(s => s.OrderId == order.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.InitiationState, "NOT_STARTED"), ct); throw;
            }
        }
        return new { order.Id, order.Status, order.AmountRial, order.Provider, redirectUrl = order.Status != "PENDING" ? gateway.OrderResultUrl(order) :
            order.Provider == "MOCK" ? gateway.DevelopmentUrl(order.Id) : gateway.CheckoutUrl(order) };
    }
    internal Task<int> Lock(Guid owner, CancellationToken ct) => db.Users.Where(u => u.Id == owner)
        .ExecuteUpdateAsync(u => u.SetProperty(x => x.PurchaseVersion, x => x.PurchaseVersion + 1), ct);
    // Called inside the existing CentPayments transaction and user lock.
    internal async Task Grant(CentOrder order, DateTimeOffset paidAt, CancellationToken ct)
    {
        var snapshot = await db.Set<CentSubjectOrder>().AsNoTracking().SingleAsync(o => o.OrderId == order.Id, ct);
        var q = JsonSerializer.Deserialize<SubjectQuote>(snapshot.PayloadJson, Json)!;
        var lines = await db.Set<CentSubjectOrderLine>().Where(l => l.OrderId == order.Id).ToListAsync(ct);
        var validTerms = q.PricingVersion == CentSubjectPricing.Version && q.TermPolicy == CentSubjectPricing.TermPolicy &&
                q.Lines.All(l => l.Months == 12) ||
            q.PricingVersion == CentSubjectPricing.CartVersion && q.TermPolicy == CentSubjectPricing.CartTermPolicy &&
                q.Lines.All(l => l.Months is >= 0 and <= 12);
        var examOnlyPayable = q.Items?.Where(item => item.SubjectIds.Length == 0 && item.ExamVersionIds is { Length: > 0 })
            .Sum(item => item.Plan.PayableRial) ?? 0;
        if (examOnlyPayable > 0 && q.CodeDiscount is { } discount) {
            var beforeDiscount = q.PayableRial + discount.AmountRial;
            // Course lines receive the rounded-down share. The rest applies to simulator-only packages.
            var courseShare = (long)((decimal)(beforeDiscount - examOnlyPayable) * discount.AmountRial / beforeDiscount);
            examOnlyPayable -= discount.AmountRial - courseShare;
        }
        CentModule.Check(q.Currency == "IRR" && validTerms &&
            q.PayableRial == order.AmountRial && lines.Count == q.DistinctCount &&
            lines.Sum(l => l.PayableRial) + examOnlyPayable == order.AmountRial &&
            q.Lines.All(l => lines.Any(s => s.SubjectId == l.SubjectId && s.ProductId == l.ProductId && s.PayableRial == l.PayableRial && s.ContentReleaseId == l.ContentReleaseId)),
            "اطلاعات سفارش نیاز به بررسی دارد.", 409, "order_integrity_error");
        var parent = new CentEntitlement { UserId = order.UserId, OrderId = order.Id, Kind = "SUBJECT_ORDER", StartsAt = paidAt };
        db.Entitlements.Add(parent);
        foreach (var line in q.Lines) {
            var end = line.Months == 0 ? null : await CurrentEnd(order.UserId, line.SubjectId, ct);
            var starts = end > paidAt ? end.Value : paidAt;
            db.Add(new CentSubjectAccess { EntitlementId = parent.Id, OrderId = order.Id, UserId = order.UserId,
                SubjectId = line.SubjectId, ContentReleaseId = line.ContentReleaseId, StartsAt = starts,
                ExpiresAt = line.Months == 0 ? null : starts.AddMonths(line.Months) });
        }
        var currentBonus = await CentStorePricing.Bonus(db, ct);
        foreach (var item in q.Items ?? [])
            foreach (var versionId in item.ExamVersionIds ?? []) {
                if (versionId == currentBonus?.ExamVersionId &&
                    await CentStorePricing.HasReceivedExam(db, order.UserId, versionId, ct)) continue;
                db.Add(new CentPackageExamAttempt { OrderId = order.Id, ExamVersionId = versionId,
                    ExpiresAtUtc = item.Plan.Months == 0 ? null : paidAt.UtcDateTime.AddMonths(item.Plan.Months) });
            }
        // Payment fulfillment holds the user lock. Recheck here because another order
        // may have completed after this quote was created.
        if (q.SimulatorBonus is { } bonus &&
            !await CentStorePricing.HasReceivedExam(db, order.UserId, bonus.ExamVersionId, ct))
            db.Add(new CentPackageExamAttempt { OrderId = order.Id, ExamVersionId = bonus.ExamVersionId });
    }
}

public static class CentSubjectEndpoints
{
    public sealed record QuoteInput(string[] SubjectIds);
    public sealed record CartInput(CartSelection[] Items);
    public sealed record CheckoutInput(Guid QuoteId, Guid RequestId, bool AcceptRenewal = false);
    public sealed record DevelopmentInput(string Outcome);
    public sealed record OfferActivation([property: JsonRequired] bool Available);
    public sealed record BundleInput(string Id, string Title, string[] SubjectIds, string Rationale, string Evidence, bool Active);
    public static void MapCentSubjects(this RouteGroupBuilder group)
    {
        CentStorePricing.Map(group);
        group.MapPost("/admin/subject-offers/prepare", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await CentSubjectCatalog.PrepareOffers(db, ct);
            CentAdminEndpoints.Audit(db, p, "PREPARE_SUBJECT_OFFERS", Guid.Empty); await db.SaveChangesAsync(ct);
            return Results.Ok(await CentSubjectCatalog.Read(db, ct));
        }).RequireAuthorization("CentAdmin:finance");
        group.MapPut("/admin/subject-offers/{subjectId}", async (string subjectId, OfferActivation input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            var offer = await db.Set<CentSubjectOffer>().SingleOrDefaultAsync(o => o.SubjectId == subjectId, ct);
            CentModule.Check(offer is not null, "محصول درسی پیدا نشد.", 404);
            offer!.Available = input.Available;
            (await db.Products.SingleAsync(product => product.Id == offer.ProductId, ct)).Active = input.Available;
            CentAdminEndpoints.Audit(db, p, input.Available ? "APPROVE_SUBJECT_OFFER" : "DISABLE_SUBJECT_OFFER", offer.ProductId);
            await db.SaveChangesAsync(ct); return Results.Ok(offer);
        }).RequireAuthorization("CentAdmin:finance");
        group.MapPut("/admin/recommended-bundles/{id}", async (string id, BundleInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(id == input.Id && id.Length is > 0 and <= 100 && input.Title.Length is > 0 and <= 200 &&
                input.SubjectIds is { Length: >= 1 } && input.SubjectIds.Distinct().Count() == input.SubjectIds.Length &&
                !string.IsNullOrWhiteSpace(input.Rationale) && !string.IsNullOrWhiteSpace(input.Evidence), "اطلاعات بسته یا مستندات ارتباط آموزشی کامل نیست.");
            CentModule.Check(await db.Courses.CountAsync(c => input.SubjectIds.Contains(c.Code), ct) == input.SubjectIds.Length,
                "یکی از درس‌های بسته معتبر نیست.");
            var row = await db.Set<CentRecommendedBundle>().FindAsync([id], ct);
            CentModule.Check(row?.PlansJson is null, "این بسته از بخش محصولات مدیریت می‌شود.", 409);
            if (row is null) { row = new() { Id = id }; db.Add(row); }
            row.Title = input.Title; row.SubjectsJson = JsonSerializer.Serialize(input.SubjectIds); row.Rationale = input.Rationale; row.Evidence = input.Evidence; row.Active = input.Active;
            CentAdminEndpoints.Audit(db, p, "UPDATE_RECOMMENDED_BUNDLE", Guid.Empty); await db.SaveChangesAsync(ct); return Results.Ok(row);
        }).RequireAuthorization("CentAdmin:finance");
        group.MapGet("/subject-quotes/{id:guid}", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            var quote = await db.Set<CentSubjectQuote>().AsNoTracking().SingleOrDefaultAsync(q => q.Id == id && q.UserId == p.UserId(), ct);
            CentModule.Check(quote is not null, "پیش‌فاکتور پیدا نشد.", 404);
            return Results.Content(quote!.PayloadJson, "application/json");
        }).RequireAuthorization("CentUser");
        group.MapGet("/me/orders/{id:guid}", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.UserId == p.UserId(), ct);
            CentModule.Check(order is not null, "سفارش پیدا نشد.", 404);
            var snapshot = await db.Set<CentSubjectOrder>().AsNoTracking().SingleOrDefaultAsync(o => o.OrderId == id, ct);
            return Results.Ok(new { order, quote = snapshot is null ? null : JsonSerializer.Deserialize<SubjectQuote>(snapshot.PayloadJson, CentSubjectCommerce.Json),
                access = await db.Set<CentSubjectAccess>().AsNoTracking().Where(a => a.OrderId == id && a.UserId == p.UserId()).ToListAsync(ct) });
        }).RequireAuthorization("CentUser");
        group.MapPost("/subject-quotes", async (QuoteInput input, ClaimsPrincipal p, CentSubjectCommerce service, CancellationToken ct) =>
            Results.Ok(await service.Quote(p.UserId(), input.SubjectIds, ct))).RequireAuthorization("CentUser");
        group.MapPost("/cart-quotes", async (CartInput input, ClaimsPrincipal p, CentSubjectCommerce service, CancellationToken ct) =>
            Results.Ok(await service.QuoteCart(p.UserId(), input.Items, ct))).RequireAuthorization("CentUser");
        group.MapPost("/subject-quotes/{id:guid}/discount", async (Guid id, CentDiscountCodes.ApplyInput input, ClaimsPrincipal p, CentSubjectCommerce service, CancellationToken ct) =>
            Results.Ok(await service.ApplyDiscount(p.UserId(), id, input.Code, ct))).RequireAuthorization("CentUser");
        group.MapPost("/subject-checkout", async (CheckoutInput input, ClaimsPrincipal p, CentSubjectCommerce service, CancellationToken ct) =>
            Results.Ok(await service.Checkout(p.UserId(), input.QuoteId, input.RequestId, input.AcceptRenewal, p.FindFirstValue(ClaimTypes.Email)!, ct))).RequireAuthorization("CentUser");
        group.MapPost("/me/orders/{id:guid}/resume", async (Guid id, ClaimsPrincipal p, CentSubjectCommerce s, CancellationToken ct) =>
            Results.Ok(await s.Initiate(p.UserId(), id, p.FindFirstValue(ClaimTypes.Email)!, ct))).RequireAuthorization("CentUser");
        group.MapGet("/me/subject-access", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => Results.Ok(
            await (from a in db.Set<CentSubjectAccess>().AsNoTracking() join e in db.Entitlements on a.EntitlementId equals e.Id
                where a.UserId == p.UserId() select new { a.Id, a.SubjectId, a.OrderId, a.StartsAt, a.ExpiresAt, revokedAt = a.RevokedAt ?? e.RevokedAt }).ToListAsync(ct))).RequireAuthorization("CentUser");
        group.MapPost("/development/payments/{id:guid}", async (Guid id, DevelopmentInput input, ClaimsPrincipal p, CentDbContext db, CentGateway gateway, CentPayments payments, CancellationToken ct) => {
            CentModule.Check(gateway.IsMock, "این مسیر فقط برای پرداخت آزمایشی محلی است.", 404);
            var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.UserId == p.UserId() && o.Provider == "MOCK", ct);
            CentModule.Check(order is not null && order.Authority is not null && order.Kind == "SUBJECT_ORDER", "سفارش پیدا نشد.", 404);
            CentModule.Check(input.Outcome is "success" or "failed" or "cancelled", "نتیجه معتبر نیست.");
            if (input.Outcome == "success") {
                await db.Set<CentSubjectOrder>().Where(o => o.OrderId == id).ExecuteUpdateAsync(s => s.SetProperty(o => o.DevelopmentOutcome, "success"), ct);
                await payments.Confirm(id, ct);
            } else {
                await db.Orders.Where(o => o.Id == id && o.Status == "PENDING").ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, input.Outcome == "failed" ? "FAILED" : "CANCELLED"), ct);
            }
            return Results.Ok(new { redirectUrl = gateway.ResultUrl(id) });
        }).RequireAuthorization("CentUser");
    }
}
