using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module;

public sealed class CentDiscountCode
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Code { get; set; } = "";
    public long Value { get; set; }
    public bool Percentage { get; set; }
    public int? UserLimit { get; set; }
    public DateTime? ExpiresAtUtc { get; set; }
    public DateTime? DeactivatedAtUtc { get; set; }
}

public sealed class CentDiscountAttempts
{
    public Guid UserId { get; set; }
    public int Failures { get; set; }
    public DateTime WindowEndsAtUtc { get; set; }
}

public sealed record CentAppliedDiscount(Guid Id, string Code, long AmountRial);

internal static class CentDiscountCodes
{
    internal sealed record CreateInput(long Value, bool Percentage, int? UserLimit, DateTimeOffset? ExpiresAt);
    internal sealed record ApplyInput(string? Code);

    internal static void Configure(ModelBuilder b)
    {
        b.Entity<CentDiscountCode>(e => {
            e.ToTable("cent_discount_codes"); e.HasKey(x => x.Id);
            e.Property(x => x.Code).HasMaxLength(16).IsUnicode(false);
            e.HasIndex(x => x.Code).IsUnique();
        });
        b.Entity<CentDiscountAttempts>(e => {
            e.ToTable("cent_discount_attempts"); e.HasKey(x => x.UserId);
            e.HasOne<CentUser>().WithOne().HasForeignKey<CentDiscountAttempts>(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    internal static void Map(RouteGroupBuilder admin)
    {
        var routes = admin.MapGroup("/discounts").RequireAuthorization("CentAdmin:finance");
        routes.MapGet("", async (CentDbContext db, CancellationToken ct) => {
            var now = DateTime.UtcNow;
            var active = await db.Set<CentDiscountCode>().AsNoTracking()
                .Where(d => d.DeactivatedAtUtc == null && (d.ExpiresAtUtc == null || d.ExpiresAtUtc > now))
                .Select(d => new { d.Id, d.Code, d.Value, d.Percentage, d.UserLimit, d.ExpiresAtUtc,
                    Used = db.Orders.Count(o => o.DiscountCodeId == d.Id) })
                .Where(d => d.UserLimit == null || d.Used < d.UserLimit)
                .OrderBy(d => d.Code).ToListAsync(ct);
            return Results.Ok(active.Select(d => new { d.Id, d.Code, d.Value, d.Percentage, d.UserLimit, d.Used,
                ExpiresAt = d.ExpiresAtUtc is { } end ? new DateTimeOffset(end, TimeSpan.Zero) : (DateTimeOffset?)null }));
        });
        routes.MapPost("", async (CreateInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(input.Value >= 1 && input.Value <= (input.Percentage ? 100 : 2_000_000_000),
                "مقدار تخفیف معتبر نیست.", 400, "invalid_discount_value");
            CentModule.Check(input.UserLimit is null or > 0, "سقف تعداد کاربران باید مثبت باشد.", 400, "invalid_discount_limit");
            CentModule.Check(input.ExpiresAt is null || input.ExpiresAt > DateTimeOffset.UtcNow,
                "زمان پایان باید در آینده باشد.", 400, "invalid_discount_expiry");
            var discount = new CentDiscountCode { Code = Convert.ToHexString(RandomNumberGenerator.GetBytes(8)),
                Value = input.Value, Percentage = input.Percentage, UserLimit = input.UserLimit, ExpiresAtUtc = input.ExpiresAt?.UtcDateTime };
            db.Add(discount);
            CentAdminEndpoints.Audit(db, p, "CREATE_DISCOUNT", discount.Id);
            await db.SaveChangesAsync(ct);
            return Results.Ok(new { discount.Id, discount.Code });
        });
        routes.MapPost("/{id:guid}/deactivate", async (Guid id, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var changed = await db.Set<CentDiscountCode>().Where(d => d.Id == id && d.DeactivatedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeactivatedAtUtc, DateTime.UtcNow), ct);
            if (changed > 0) {
                CentAdminEndpoints.Audit(db, p, "DEACTIVATE_DISCOUNT", id);
                await db.SaveChangesAsync(ct);
            } else {
                CentModule.Check(await db.Set<CentDiscountCode>().AnyAsync(d => d.Id == id, ct), "کد تخفیف پیدا نشد.", 404);
            }
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }

    internal static async Task<CentAppliedDiscount> Preview(CentDbContext db, Guid buyer, string? submitted, long total, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Users.Where(u => u.Id == buyer).ExecuteUpdateAsync(s => s.SetProperty(u => u.PurchaseVersion, u => u.PurchaseVersion + 1), ct);
        var now = DateTime.UtcNow;
        var attempts = await db.Set<CentDiscountAttempts>().FindAsync([buyer], ct);
        if (attempts is { Failures: >= 5 } && attempts.WindowEndsAtUtc > now)
            throw Cooldown(attempts.WindowEndsAtUtc, now);

        var code = submitted?.Trim().ToUpperInvariant();
        var discount = code is { Length: 16 } && code.All(char.IsAsciiHexDigit)
            ? await db.Set<CentDiscountCode>().AsNoTracking().SingleOrDefaultAsync(d => d.Code == code, ct) : null;
        try {
            return await Validate(db, buyer, discount, total, ct);
        } catch (CentException error) {
            if (attempts is null) {
                attempts = new() { UserId = buyer };
                db.Add(attempts);
            }
            if (attempts.WindowEndsAtUtc <= now) {
                attempts.Failures = 0;
                attempts.WindowEndsAtUtc = now.AddMinutes(15);
            }
            attempts.Failures++;
            if (attempts.Failures == 5) attempts.WindowEndsAtUtc = now.AddMinutes(15);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            if (attempts.Failures == 5) throw Cooldown(attempts.WindowEndsAtUtc, now, error.Message);
            throw;
        }
    }

    // The calling transaction holds the buyer lock and persists the resulting order.
    internal static async Task<CentAppliedDiscount> Reserve(CentDbContext db, Guid buyer, Guid id, long total, CancellationToken ct)
    {
        // A write serializes capacity checks with other buyers and with deactivation.
        await db.Set<CentDiscountCode>().Where(d => d.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.Value, d => d.Value), ct);
        var discount = await db.Set<CentDiscountCode>().AsNoTracking().SingleOrDefaultAsync(d => d.Id == id, ct);
        return await Validate(db, buyer, discount, total, ct);
    }

    private static async Task<CentAppliedDiscount> Validate(CentDbContext db, Guid buyer, CentDiscountCode? discount, long total, CancellationToken ct)
    {
        if (discount is null) throw new CentException(400, "discount_invalid", "کد تخفیف معتبر نیست.");
        var orders = db.Orders.Where(o => o.DiscountCodeId == discount.Id);
        CentModule.Check(discount.DeactivatedAtUtc is null && (discount.ExpiresAtUtc is null || discount.ExpiresAtUtc > DateTime.UtcNow) &&
            (discount.UserLimit is not { } limit || await orders.CountAsync(ct) < limit),
            "مهلت استفاده از این کد تخفیف به پایان رسیده است.", 409, "discount_finished");
        CentModule.Check(!await orders.AnyAsync(o => o.UserId == buyer, ct),
            "قبلاً از این کد تخفیف استفاده کرده‌اید.", 409, "discount_already_used");
        var amount = discount.Percentage ? (long)((decimal)total * discount.Value / 100) : Math.Min(total, discount.Value);
        CentModule.Check(amount > 0, "این کد برای مبلغ این سفارش تخفیفی ندارد.", 409, "discount_no_savings");
        return new(discount.Id, discount.Code, amount);
    }

    private static CentException Cooldown(DateTime end, DateTime now, string? reason = null) =>
        new(429, "discount_attempt_limit", (reason is null ? "" : reason + " ") +
            "تعداد تلاش‌ها به سقف رسیده است. پس از ۱۵ دقیقه دوباره تلاش کنید.", (int)Math.Ceiling((end - now).TotalSeconds));
}
