using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace Cent.Module;

public sealed class CentGateway(HttpClient http, IConfiguration config, IHostEnvironment environment)
{
    public const string ZibalProvider = "ZIBAL";
    public const string ZibalSandboxProvider = "ZIBAL_SANDBOX";
    public const string NoPaymentProvider = "NO_PAYMENT";
    public bool IsMock => environment.IsDevelopment() && config.GetValue<bool>("Cent:Payments:AllowDevelopmentMock");
    public bool Sandbox => config.GetValue("Cent:Payments:Sandbox", true);
    public string Provider => IsMock ? "MOCK" :
        string.Equals(config["Cent:Payments:Provider"], "Zibal", StringComparison.OrdinalIgnoreCase)
            ? config.GetValue<bool>("Cent:Payments:Zibal:UseSandbox") ? ZibalSandboxProvider : ZibalProvider
            : string.IsNullOrWhiteSpace(config["Cent:Payments:MerchantId"]) ? NoPaymentProvider : Sandbox ? "SANDBOX" : "ZARINPAL";
    public string Mode => Provider switch {
        "MOCK" => "DEVELOPMENT_MOCK",
        ZibalProvider or "ZARINPAL" => "LIVE",
        _ => Provider
    };
    internal static bool IsZibal(string provider) => provider is ZibalProvider or ZibalSandboxProvider;
    public string OrderResultUrl(CentOrder order) => order.Provider == NoPaymentProvider
        ? "/cent-s/checkout/success?order=" + order.Id : ResultUrl(order.Id);
    public string ResultUrl(Guid orderId) => BaseUrl("Cent:ClientBaseUrl") + "/checkout/success?order=" + orderId;
    public string DevelopmentUrl(Guid orderId) => BaseUrl("Cent:ClientBaseUrl") + "/checkout/development?order=" + orderId;
    private static string OrderHost(CentOrder order) => order.Provider switch {
        "SANDBOX" => "https://sandbox.zarinpal.com",
        "ZARINPAL" => "https://payment.zarinpal.com",
        _ => throw new CentException(409, "invalid_payment_provider", "نوع درگاه سفارش معتبر نیست.")
    };
    public string CheckoutUrl(CentOrder order) => IsZibal(order.Provider)
        ? CentZibalGateway.StartUrl(order.Authority)
        : OrderHost(order) + "/pg/StartPay/" + Uri.EscapeDataString(order.Authority!);
    private string BaseUrl(string key)
    {
        var value = config[key]?.TrimEnd('/') ?? "";
        CentModule.Check(Uri.TryCreate(value, UriKind.Absolute, out var uri) &&
            (uri.Scheme == "https" || (environment.IsDevelopment() && uri.IsLoopback && uri.Scheme == "http")) &&
            string.IsNullOrEmpty(uri.Query) && string.IsNullOrEmpty(uri.Fragment), "آدرس سرویس پرداخت هنوز توسط مدیر تنظیم نشده است.", 503, "payments_not_configured");
        return value;
    }
    private void RequireConfigured(string provider)
    {
        _ = BaseUrl("Cent:ClientBaseUrl");
        if (IsZibal(provider)) {
            _ = ZibalMerchant(provider);
            return;
        }
        _ = BaseUrl("Cent:PublicApiBaseUrl");
        if (provider == "MOCK") {
            CentModule.Check(IsMock, "پرداخت آزمایشی در این محیط قابل تأیید نیست.", 403, "mock_payment_disabled");
        } else {
            _ = OrderHost(new CentOrder { Provider = provider });
            CentModule.Check(Guid.TryParse(config["Cent:Payments:MerchantId"], out var merchant) && merchant != Guid.Empty,
                "درگاه پرداخت هنوز فعال نشده است.", 503, "payments_not_configured");
        }
    }
    private string ZibalMerchant(string provider)
    {
        if (provider == ZibalSandboxProvider && environment.IsDevelopment()) return CentZibalGateway.SandboxMerchant;
        var merchant = config["Cent:Payments:Zibal:MerchantId"]?.Trim() ?? "";
        CentModule.Check(provider == ZibalProvider && merchant.Length > 0 &&
            !string.Equals(merchant, CentZibalGateway.SandboxMerchant, StringComparison.OrdinalIgnoreCase),
            "درگاه پرداخت زیبال هنوز فعال نشده است.", 503, "payments_not_configured");
        return merchant;
    }

    public void CheckReady(string provider, long amountRial)
    {
        if (provider != NoPaymentProvider) RequireConfigured(provider);
        if (IsZibal(provider)) CentZibalGateway.CheckAmount(amountRial);
    }

    internal static CentException InvalidResponse() => new(502, "gateway_invalid_response", "پاسخ درگاه معتبر نیست. دوباره وضعیت سفارش را بررسی کنید.");
    private static bool TryCode(JsonElement payload, string property, out JsonElement data, out int code)
    {
        data = default; code = 0;
        return payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty(property, out data) &&
            data.ValueKind == JsonValueKind.Object && data.TryGetProperty("code", out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out code);
    }
    internal static async Task<JsonElement> ReadResponse(HttpResponseMessage response, CancellationToken ct)
    {
        response.EnsureSuccessStatusCode();
        try { return await response.Content.ReadFromJsonAsync<JsonElement>(ct); }
        catch (JsonException) { throw InvalidResponse(); }
    }

    public async Task<string> Request(CentOrder order, string email, CancellationToken ct)
    {
        RequireConfigured(order.Provider);
        if (order.Provider == "MOCK") return "CENT-DEV-" + order.Id.ToString("N");
        if (IsZibal(order.Provider)) return await new CentZibalGateway(http, ZibalMerchant(order.Provider))
            .Request(order, BaseUrl("Cent:ClientBaseUrl") + "/checkout/zibal-callback", ct);
        using var response = await http.PostAsJsonAsync(OrderHost(order) + "/pg/v4/payment/request.json", new {
            merchant_id = config["Cent:Payments:MerchantId"], amount = order.AmountRial, currency = "IRR",
            description = order.Title, callback_url = BaseUrl("Cent:PublicApiBaseUrl") + "/api/cent/v1/payments/callback",
            metadata = new { email, order_id = order.Id }
        }, ct);
        var payload = await ReadResponse(response, ct);
        if (!TryCode(payload, "data", out var data, out var code)) {
            if (TryCode(payload, "errors", out _, out _)) throw new CentException(502, "gateway_rejected", "درگاه درخواست پرداخت را نپذیرفت.");
            throw InvalidResponse();
        }
        CentModule.Check(code == 100,
            "درگاه درخواست پرداخت را نپذیرفت. دوباره تلاش کنید.", 502, "gateway_rejected");
        if (!data.TryGetProperty("authority", out var value) || value.ValueKind != JsonValueKind.String) throw InvalidResponse();
        var authority = value.GetString() ?? "";
        if (!(authority.Length is >= 10 and <= 100 && authority.All(char.IsAsciiLetterOrDigit))) throw InvalidResponse();
        return authority;
    }

    public async Task<CentPaymentVerification> Verify(CentOrder order, CancellationToken ct)
    {
        RequireConfigured(order.Provider);
        if (order.Provider == "MOCK") {
            return new(100, "DEV-" + order.Id.ToString("N"));
        }
        if (IsZibal(order.Provider)) return await new CentZibalGateway(http, ZibalMerchant(order.Provider)).Verify(order, ct);
        using var response = await http.PostAsJsonAsync(OrderHost(order) + "/pg/v4/payment/verify.json", new {
            merchant_id = config["Cent:Payments:MerchantId"], amount = order.AmountRial, authority = order.Authority
        }, ct);
        var payload = await ReadResponse(response, ct);
        if (!TryCode(payload, "data", out var data, out var code)) {
            if (TryCode(payload, "errors", out _, out var errorCode) && errorCode < 0) return new(errorCode, null);
            throw InvalidResponse();
        }
        if (code is not (100 or 101)) return new(code, null);
        if (!data.TryGetProperty("ref_id", out var referenceValue)) throw InvalidResponse();
        // Zarinpal's reference is a positive numeric identifier, never an arbitrary JSON object.
        var reference = referenceValue.ValueKind is JsonValueKind.Number or JsonValueKind.String ? referenceValue.ToString() : "";
        if (reference.Length is < 1 or > 100 || !reference.All(char.IsAsciiDigit) || !reference.Any(c => c != '0')) throw InvalidResponse();
        return new(code, reference);
    }
}

public sealed class CentPayments(CentDbContext db, CentGateway gateway)
{
    internal sealed record ExamDiscountInput(Guid DiscountId, long ExpectedPayableRial);

    internal async Task<(CentAppliedDiscount Discount, long PayableRial)> PreviewExamDiscount(Guid userId, string versionId, string? code, CancellationToken ct)
    {
        var product = await Exams.CentExamStore.FindPaidProduct(db, versionId, ct);
        CentModule.Check(!await Exams.CentExamStore.UnspentOrders(db, userId, product.Id)
            .AnyAsync(o => o.Status == "PAID" || o.Status == "PENDING", ct),
            "برای این آزمون، سفارش ثبت‌شده دارید.", 409, "exam_order_exists");
        var discount = await CentDiscountCodes.Preview(db, userId, code, product.PriceRial, ct);
        return (discount, product.PriceRial - discount.AmountRial);
    }

    internal async Task<object> ExamCheckout(Guid userId, string versionId, string email, CancellationToken ct, ExamDiscountInput? input = null)
    {
        CentOrder order;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.PurchaseVersion, x => x.PurchaseVersion + 1), ct);
            var product = await Exams.CentExamStore.FindPaidProduct(db, versionId, ct);
            var bonus = await CentStorePricing.Bonus(db, ct);
            CentModule.Check(bonus?.ExamVersionId != versionId ||
                !await CentStorePricing.HasReceivedExam(db, userId, versionId, ct),
                "این آزمون رایگان قبلاً به حساب شما اضافه شده است.", 409, "already_owned");
            CentModule.Check(await Exams.CentExamStore.ActivePaidAttempt(db, userId, versionId, ct) is null,
                "ابتدا تلاش فعلی را ادامه دهید.", 409, "exam_attempt_active");
            var available = await Exams.CentExamStore.UnspentOrders(db, userId, product.Id)
                .Where(o => o.Status == "PAID" || o.Status == "PENDING").OrderByDescending(o => o.Status == "PAID")
                .ThenBy(o => o.CreatedAt).FirstOrDefaultAsync(ct);
            if (available is null) {
                var amount = product.PriceRial;
                if (input is not null) {
                    var discount = await CentDiscountCodes.Reserve(db, userId, input.DiscountId, amount, ct);
                    amount -= discount.AmountRial;
                    CentModule.Check(amount == input.ExpectedPayableRial,
                        "مبلغ سفارش تغییر کرده است. کد را دوباره اعمال کنید.", 409, "discount_changed");
                }
                var provider = amount == 0 ? CentGateway.NoPaymentProvider : gateway.Provider;
                gateway.CheckReady(provider, amount);
                available = new CentOrder { UserId = userId, ProductId = product.Id, RequestId = Guid.NewGuid(),
                    Title = product.Title, Kind = product.Kind, AmountRial = amount,
                    Provider = provider, DiscountCodeId = input?.DiscountId };
                db.Orders.Add(available);
                await db.SaveChangesAsync(ct);
            } else if (input is not null) {
                CentModule.Check(available.DiscountCodeId == input.DiscountId && available.AmountRial == input.ExpectedPayableRial,
                    "برای ادامهٔ سفارش ثبت‌شده، کد تخفیف تازه را حذف کنید.", 409, "exam_order_exists");
            }
            order = available;
            await transaction.CommitAsync(ct);
        }
        if (order.Status == "PAID") return new { order.Id, redirectUrl = gateway.OrderResultUrl(order), order.Status, order.AmountRial, order.Provider };
        gateway.CheckReady(order.Provider, order.AmountRial);
        // The same database lock used by completion also serializes authority creation across host instances.
        // Keep the snapshot persisted if the provider fails; retry with the same RequestId.
        await using (var transaction = await db.Database.BeginTransactionAsync(ct)) {
            await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.PurchaseVersion, x => x.PurchaseVersion + 1), ct);
            await db.Entry(order).ReloadAsync(ct);
            if (order.Status != "PAID" && order.Authority is null) {
                CentModule.Check(await db.Products.AnyAsync(p => p.Id == order.ProductId && p.Active, ct), "محصول در دسترس نیست.", 404);
                if (order.Provider == CentGateway.NoPaymentProvider) order = await Fulfill(order, null, ct);
                else {
                    order.Authority = await gateway.Request(order, email, ct);
                    db.PaymentEvents.Add(new CentPaymentEvent { OrderId = order.Id, Action = "REQUEST", Code = 100 });
                    await db.SaveChangesAsync(ct);
                }
            }
            await transaction.CommitAsync(ct);
        }
        if (order.Status == "PAID") return new { order.Id, redirectUrl = gateway.OrderResultUrl(order), order.Status, order.AmountRial, order.Provider };
        if (order.Provider == "MOCK") {
            await Confirm(order.Id, ct);
            order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == order.Id, ct);
        }
        return new { order.Id, redirectUrl = order.Provider == "MOCK" ? gateway.ResultUrl(order.Id) : gateway.CheckoutUrl(order), order.Status, order.AmountRial, order.Provider };
    }

    public async Task<bool> Confirm(Guid orderId, CancellationToken ct)
    {
        var order = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct);
        if (order.Status == "PAID") return true;
        CentModule.Check(order.Authority is not null, "درخواست پرداخت هنوز آماده نیست.", 409);
        if (order.Kind == "SUBJECT_ORDER" && order.Provider == "MOCK") {
            CentModule.Check(gateway.IsMock, "پرداخت آزمایشی غیرفعال است.", 403, "mock_payment_disabled");
            if (!await db.Set<CentSubjectOrder>().AnyAsync(s => s.OrderId == order.Id && s.DevelopmentOutcome == "success", ct)) return false;
        }
        var verified = await gateway.Verify(order, ct);
        db.PaymentEvents.Add(new CentPaymentEvent { OrderId = order.Id, Action = "VERIFY", Code = verified.Code });
        if (verified.Reference is null) {
            if (CentGateway.IsZibal(order.Provider)) {
                if (verified.TerminalStatus is { } status)
                    await db.Orders.Where(o => o.Id == order.Id && o.Status == "PENDING")
                        .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, status), ct);
            } else if (order.Kind is "SUBJECT_ORDER" or Exams.CentAdminExamDrafts.PaidKind)
                await db.Orders.Where(o => o.Id == order.Id && o.Status != "PAID" &&
                    (order.Kind == "SUBJECT_ORDER" || o.Status == "PENDING"))
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "FAILED"), ct);
            await db.SaveChangesAsync(ct); return false;
        }
        // Serialize purchases per Cent user. Grant and payment state commit atomically; retries cannot double-extend a subscription.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Users.Where(u => u.Id == order.UserId).ExecuteUpdateAsync(u => u.SetProperty(x => x.PurchaseVersion, x => x.PurchaseVersion + 1), ct);
        var fresh = await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId, ct);
        if (fresh.Status == "PAID") { await transaction.CommitAsync(ct); db.ChangeTracker.Clear(); return true; }
        CentModule.Check(!await db.Orders.AsNoTracking().AnyAsync(o => o.Id != orderId && o.Provider == order.Provider && o.Reference == verified.Reference, ct),
            "این کد پیگیری قبلاً برای سفارش دیگری ثبت شده است؛ وضعیت پرداخت نیاز به بررسی دارد.", 409, "payment_reference_reused");
        await Fulfill(fresh, verified.Reference, ct);
        await transaction.CommitAsync(ct); db.ChangeTracker.Clear(); return true;
    }

    // Callers hold the per-user database lock while saving the order and access.
    internal async Task<CentOrder> Fulfill(CentOrder order, string? reference, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var starts = now;
        if (order.Kind == "SUBSCRIPTION") {
            var currentEnd = await db.Entitlements.Where(e => e.UserId == order.UserId && e.Kind == "SUBSCRIPTION" && e.RevokedAt == null)
                .MaxAsync(e => e.ExpiresAt, ct);
            if (currentEnd > starts) starts = currentEnd.Value;
        }
        order = db.Orders.Local.FirstOrDefault(o => o.Id == order.Id) ?? db.Orders.Attach(order).Entity;
        order.Status = "PAID";
        order.PaidAt = reference is null ? null : now;
        order.Reference = reference;
        if (order.Kind == "SUBJECT_ORDER") await new CentSubjectCommerce(db, gateway).Grant(order, now, ct);
        else if (order.Kind != Exams.CentAdminExamDrafts.PaidKind) {
            CentModule.Check(order.Kind is "TRAINING" or "SUBSCRIPTION", "نوع سفارش معتبر نیست.", 409, "order_integrity_error");
            db.Entitlements.Add(new CentEntitlement { UserId = order.UserId, OrderId = order.Id, TrainingId = order.TrainingId,
                Kind = order.Kind, StartsAt = starts, ExpiresAt = order.Kind == "SUBSCRIPTION" ? starts.AddDays(order.DurationDays!.Value) : null });
        }
        if (reference is null) db.PaymentEvents.Add(new() { OrderId = order.Id, Action = "NO_PAYMENT", Code = 0 });
        await db.SaveChangesAsync(ct);
        return order;
    }
}

public static class CentCommerceEndpoints
{
    public static void MapCentCommerce(this RouteGroupBuilder group)
    {
        group.MapGet("/me/orders", async (ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => Results.Ok(
            await db.Orders.AsNoTracking().Where(o => o.UserId == p.UserId()).OrderByDescending(o => o.CreatedAt)
                .Select(o => new { o.Id, o.Title, o.Kind, o.AmountRial, o.Status, o.Provider, o.Reference, o.CreatedAt, o.PaidAt,
                    o.ProductId, o.RequestId, o.TrainingId, o.DurationDays }).Take(200).ToListAsync(ct)))
            .RequireAuthorization("CentUser");
        group.MapPost("/me/orders/{id:guid}/verify", async (Guid id, ClaimsPrincipal p, CentDbContext db, CentPayments service, CancellationToken ct) => {
            var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id && o.UserId == p.UserId(), ct);
            CentModule.Check(order is not null, "سفارش پیدا نشد.", 404);
            var paid = order!.Status == "PAID" || (order.Authority is not null && await service.Confirm(id, ct));
            return Results.Ok(new { paid });
        }).RequireAuthorization("CentUser");
        group.MapGet("/payments/callback", async (HttpContext http, CentDbContext db, CentPayments service, CentGateway gateway, CancellationToken ct) => {
            var authority = http.Request.Query["Authority"].ToString();
            CentModule.Check(authority.Length is > 0 and <= 100, "شناسه پرداخت معتبر نیست.");
            var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Authority == authority &&
                (o.Provider == "SANDBOX" || o.Provider == "ZARINPAL" || o.Provider == "MOCK"), ct);
            CentModule.Check(order is not null, "سفارش پیدا نشد.", 404);
            var status = http.Request.Query["Status"].ToString();
            if (status == "OK") await service.Confirm(order!.Id, ct);
            else if (status == "NOK" && order!.Kind == Exams.CentAdminExamDrafts.PaidKind)
                await db.Orders.Where(o => o.Id == order.Id && o.Status == "PENDING")
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.Status, "CANCELLED"), ct);
            return Results.Redirect(gateway.ResultUrl(order!.Id));
        });
        group.MapGet("/payments/zibal/callback", async (Guid orderId, string trackId, CentDbContext db,
            CentPayments service, CentGateway gateway, CancellationToken ct) => {
            CentModule.Check(CentZibalGateway.TryTrackId(trackId, out _), "شناسه پرداخت معتبر نیست.");
            var order = await db.Orders.AsNoTracking().SingleOrDefaultAsync(o => o.Id == orderId && o.Authority == trackId &&
                (o.Provider == CentGateway.ZibalProvider || o.Provider == CentGateway.ZibalSandboxProvider), ct);
            CentModule.Check(order is not null, "سفارش پیدا نشد.", 404);
            try { await service.Confirm(orderId, ct); }
            catch (Exception e) when (!ct.IsCancellationRequested && (e is HttpRequestException or TaskCanceledException ||
                e is CentException { Status: >= 500 })) {
                // The receipt can retry verification when the gateway is reachable again.
            }
            return Results.Redirect(gateway.ResultUrl(orderId));
        });
    }
}
