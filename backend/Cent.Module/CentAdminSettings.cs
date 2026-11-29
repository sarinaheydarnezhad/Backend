using System.Data;
using System.Security.Claims;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Module;

public sealed class CentAdminSetting
{
    public string Key { get; set; } = "";
    public long Value { get; set; }
}

internal static class CentAdminSettings
{
    private const string ContentStorage = "maxContentStorageBytes";
    public sealed record StorageInput(long MaxContentStorageBytes);

    private static Task<long?> Override(CentDbContext db, CancellationToken ct) =>
        db.Set<CentAdminSetting>().Where(x => x.Key == ContentStorage).Select(x => (long?)x.Value).SingleOrDefaultAsync(ct);

    private static long DefaultStorageLimit(IConfiguration config) => config.GetValue("Cent:MaxContentStorageBytes", 512L * 1024 * 1024);

    public static async Task<long> ContentStorageLimit(CentDbContext db, IConfiguration config, CancellationToken ct) =>
        await Override(db, ct) ?? DefaultStorageLimit(config);

    public static void Map(RouteGroupBuilder admin)
    {
        var settings = admin.MapGroup("/settings").RequireAuthorization("CentAdmin:settings");
        settings.MapGet("", async (CentDbContext db, IConfiguration config, CancellationToken ct) => {
            var storageOverride = await Override(db, ct);
            return Results.Ok(new {
                examsEnabled = config.GetValue<bool>("Cent:Exams:Enabled"),
                googleEnabled = config.GetValue<bool>("Cent:Google:Enabled"),
                subjectMockAdmissionConfigured = config["Cent:Commerce:MockAdmissionPolicy"] == "all-subjects-v1",
                maxContentStorageBytes = storageOverride ?? DefaultStorageLimit(config),
                storageOverridden = storageOverride.HasValue,
                roleModel = "single-role-v1"
            });
        });
        settings.MapPut("/content-storage", async (StorageInput input, ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(input.MaxContentStorageBytes is >= 1048576 and <= 1099511627776, "سقف ذخیره باید بین ۱ و ۱٬۰۴۸٬۵۷۶ مگابایت باشد.");
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            var row = await db.Set<CentAdminSetting>().FindAsync([ContentStorage], ct);
            if (row is null) {
                row = new CentAdminSetting { Key = ContentStorage };
                db.Add(row);
            }
            row.Value = input.MaxContentStorageBytes;
            await CentAdminManagement.Save(db, actor, "UPDATE_CONTENT_STORAGE_LIMIT", Guid.Empty, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        settings.MapDelete("/content-storage", async (ClaimsPrincipal actor, CentDbContext db, CancellationToken ct) => {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await db.Set<CentAdminSetting>().Where(x => x.Key == ContentStorage).ExecuteDeleteAsync(ct) != 0)
                await CentAdminManagement.Save(db, actor, "RESET_CONTENT_STORAGE_LIMIT", Guid.Empty, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
    }
}
