using System.Globalization;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Cent.Module.Exams;

public static class CentExamEndpoints
{
    internal sealed record DiscountCheckoutInput(string? DiscountToken);

    public static IServiceCollection AddCentExams(this IServiceCollection services)
    {
        services.AddDataProtection();
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddScoped<CentExamStore>();
        services.TryAddScoped<ICentExamStore>(sp => sp.GetRequiredService<CentExamStore>());
        services.TryAddScoped<ICentMockAdmission, ExistingCentMockAdmission>();
        services.AddScoped<CentExamService>();
        services.AddHostedService<CentExamDeadlineWorker>();
        return services;
    }
    public static void MapCentExams(this RouteGroupBuilder cent)
    {
        var group = cent.MapGroup("/assessment");
        group.AddEndpointFilter(async (context, next) => {
            try { return await next(context); }
            catch (CentException e) {
                if (e.RetryAfterSeconds is { } retry) context.HttpContext.Response.Headers.RetryAfter = retry.ToString(CultureInfo.InvariantCulture);
                return Results.Json(new { code = e.Code, message = e.Message,
                    currentState = e.Data["currentState"] }, statusCode: e.Status);
            }
        });
        group.MapGet("/exam-versions", async (HttpContext http, CentExamService s, CancellationToken ct) =>
            Results.Ok(await s.Versions(ct, await SignedInOwner(http))));
        group.MapGet("/exam-versions/{versionId}/configuration", async (string versionId, HttpContext http, CentExamService s, CancellationToken ct) =>
            Results.Ok(await s.Configuration(versionId, ct, await SignedInOwner(http))));
        group.MapGet("/exam-versions/{versionId}/access", async (string versionId, ClaimsPrincipal p, [FromServices] CentExamStore store, CancellationToken ct) =>
            Results.Ok(await store.PaidAccess(p.UserId(), versionId, ct))).RequireAuthorization("CentUser");
        group.MapPost("/exam-versions/{versionId}/discount", async (string versionId, CentDiscountCodes.ApplyInput input,
            ClaimsPrincipal p, [FromServices] CentPayments payments, IDataProtectionProvider protection, CancellationToken ct) => {
            var user = p.UserId();
            var (discount, payableRial) = await payments.PreviewExamDiscount(user, versionId, input.Code, ct);
            var quote = new CentPayments.ExamDiscountInput(discount.Id, payableRial);
            var discountToken = DiscountProtector(protection, user, versionId)
                .Protect(JsonSerializer.Serialize(quote), TimeSpan.FromMinutes(15));
            return Results.Ok(new { discount = new { discount.Code, discount.AmountRial }, payableRial, discountToken });
        }).RequireAuthorization("CentUser");
        group.MapPost("/exam-versions/{versionId}/checkout", async (string versionId, [FromBody] DiscountCheckoutInput? input,
            ClaimsPrincipal p, [FromServices] CentPayments payments, IDataProtectionProvider protection, CancellationToken ct) => {
            var user = p.UserId();
            CentPayments.ExamDiscountInput? quote = null;
            if (input?.DiscountToken is { Length: > 0 } token) {
                try {
                    quote = JsonSerializer.Deserialize<CentPayments.ExamDiscountInput>(
                        DiscountProtector(protection, user, versionId).Unprotect(token));
                } catch (CryptographicException) {
                    throw new CentException(409, "discount_quote_expired", "اعتبار پیش‌نمایش تخفیف تمام شده است. کد را دوباره اعمال کنید.");
                }
            }
            return Results.Ok(await payments.ExamCheckout(user, versionId, p.FindFirstValue(ClaimTypes.Email)!, ct, quote));
        }).RequireAuthorization("CentUser");
        var attempts = group.MapGroup("/mock-attempts").RequireAuthorization("CentUser");
        attempts.MapPost("/", async (StartMockExam input, ClaimsPrincipal p, CentExamService s, CancellationToken ct) => {
            var response = await s.Start(p.UserId(), input, ct);
            return Results.Json(response.State, statusCode: response.Created ? 201 : 200);
        });
        attempts.MapGet("/resume", async (ClaimsPrincipal p, CentExamService s, CancellationToken ct) =>
            Results.Ok(new { attemptId = await s.Resume(p.UserId(), ct) }));
        attempts.MapGet("/{id:guid}", async (Guid id, ClaimsPrincipal p, CentExamService s, CancellationToken ct) => Results.Ok(await s.Read(p.UserId(), id, false, ct)));
        attempts.MapGet("/{id:guid}/active-section", async (Guid id, ClaimsPrincipal p, CentExamService s, CancellationToken ct) =>
            Results.Ok(await s.Read(p.UserId(), id, true, ct))).ProtectQuestions();
        attempts.MapPost("/{id:guid}/presence", async (Guid id, ExamPresence input, ClaimsPrincipal p, CentExamService s, CancellationToken ct) =>
            Results.Ok(await s.Presence(p.UserId(), id, input, ct))).ProtectQuestions(heartbeatOnly: true);
        // JsonElement preserves missing vs explicit null selectedOptionId. Binding a
        // nullable string alone would silently interpret a missing field as a clear.
        attempts.MapPut("/{id:guid}/answers", async (Guid id, JsonElement input, ClaimsPrincipal p, CentExamService s, CancellationToken ct,
            [FromHeader(Name = "X-Cent-Exam-Presence")] Guid? presenceId) => {
            ExamCommand command;
            try { command = input.Deserialize<ExamCommand>(CentExamJson.Options) ?? throw new JsonException(); }
            catch (JsonException) { throw new CentException(400, "invalid_answer", "Malformed answer command."); }
            command = command with { SelectionWasProvided = input.TryGetProperty("selectedOptionId", out _) };
            return Results.Ok(await s.Command(p.UserId(), id, "answer", command, ct, presenceId));
        });
        attempts.MapPost("/{id:guid}/advance", async (Guid id, ExamCommand input, ClaimsPrincipal p, CentExamService s, CancellationToken ct,
            [FromHeader(Name = "X-Cent-Exam-Presence")] Guid? presenceId) => Results.Ok(await s.Command(p.UserId(), id, "advance", input, ct, presenceId)));
        attempts.MapPost("/{id:guid}/complete", async (Guid id, ExamCommand input, ClaimsPrincipal p, CentExamService s, CancellationToken ct,
            [FromHeader(Name = "X-Cent-Exam-Presence")] Guid? presenceId) => Results.Ok(await s.Command(p.UserId(), id, "complete", input, ct, presenceId)));
        attempts.MapGet("/{id:guid}/result", async (Guid id, ClaimsPrincipal p, CentExamService s, CancellationToken ct) => Results.Ok(await s.Result(p.UserId(), id, ct)));
        attempts.MapGet("/{id:guid}/review", async (Guid id, ClaimsPrincipal p, CentExamService s, CancellationToken ct) =>
            Results.Ok(await s.Review(p.UserId(), id, ct))).ProtectQuestions();
        attempts.MapGet("/", async (Guid? cursor, int? limit, ClaimsPrincipal p, CentExamService s, CancellationToken ct) => Results.Ok(await s.History(p.UserId(), cursor, limit ?? 20, ct)));

        var admin = cent.MapGroup("/admin/exam-versions").RequireAuthorization("CentAdmin:exams");
        admin.MapPut("/{versionId}", async (string versionId, CentAdminManagement.TitleInput input, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            RequireOfficialVersion(versionId);
            var row = await db.ExamVersions.SingleOrDefaultAsync(x => x.Id == versionId, ct)
                ?? throw new CentException(404, "not_found", "نسخه آزمون پیدا نشد.");
            CentModule.Check(row.Status == "DRAFT", "عنوان نسخه منتشرشده یا بایگانی‌شده قابل تغییر نیست.", 409);
            var definition = CentExamJson.Read<ExamDefinition>(row.DefinitionJson) with { Label = CentAdminManagement.Required(input.Title, 120, "عنوان آزمون") };
            definition.Validate();
            row.Title = definition.Label;
            row.DurationMinutes = definition.TotalDurationSeconds / 60;
            row.DefinitionJson = CentExamJson.Write(definition);
            row.Revision++;
            return await CentAdminManagement.Save(db, p, "UPDATE_EXAM_TITLE", Guid.Empty, ct);
        });
        admin.MapDelete("/{versionId}", async (string versionId, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            CentModule.Check(!CentAdminExamDrafts.IsTemplate(versionId), "ساختار آزمون از این مسیر قابل حذف نیست.", 409);
            await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
            var row = await db.ExamVersions.SingleOrDefaultAsync(x => x.Id == versionId, ct)
                ?? throw new CentException(404, "not_found", "نسخه آزمون پیدا نشد.");
            CentAdminManagement.Block(await db.MockAttempts.AnyAsync(x => x.ExamVersionId == versionId, ct), "سوابق آزمون دانشجویان");
            CentAdminManagement.Block(row.ContentReleaseId != null || await db.ExamContentReleases.AnyAsync(x => x.ExamVersionId == versionId, ct), "نسخه محتوای آزمون");
            CentAdminManagement.Block(row.Status != "DRAFT", "تاریخچه انتشار آزمون؛ نسخه منتشرشده را می‌توانید بایگانی کنید");
            db.ExamVersions.Remove(row);
            await CentAdminManagement.Save(db, p, "DELETE_EXAM_VERSION", Guid.Empty, ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
        admin.MapPost("/", async (ExamDefinition input, ClaimsPrincipal p, CentDbContext db, ICentMockAdmission admission, CancellationToken ct) => {
            input.Validate();
            RequireOfficialVersion(input.ExamVersionId);
            var blueprint = input.CycleStartDate == CentExamBlueprints.Historical.CycleStartDate ? CentExamBlueprints.Historical : CentExamBlueprints.Current;
            CentModule.Check(input.CycleStartDate == blueprint.CycleStartDate && input.CycleEndDateInclusive == blueprint.CycleEndDateInclusive &&
                input.Sections.SequenceEqual(blueprint.Sections), "Definition must preserve its official blueprint.");
            CentModule.Check(!await db.ExamVersions.AnyAsync(v => v.Id == input.ExamVersionId || v.ConfigurationRevision == input.ConfigurationRevision, ct),
                "Publish a new identity for each revision.", 409, "configuration_changed");
            if (input.SyllabusRevisionId is { } syllabus)
                CentModule.Check(await db.SyllabusRevisions.AnyAsync(s => s.Id == syllabus, ct), "Unknown syllabus revision.");
            await ValidatePublication(input, p.UserId(), db, admission, ct);
            var row = new CentExamVersion { Id = input.ExamVersionId, ConfigurationRevision = input.ConfigurationRevision,
                Title = input.Label, DurationMinutes = input.TotalDurationSeconds / 60,
                DefinitionJson = CentExamJson.Write(input), SyllabusRevisionId = input.SyllabusRevisionId,
                ContentReleaseId = input.ContentReleaseId, Status = "PUBLISHED", AvailableForNewStarts = true };
            db.ExamVersions.Add(row); CentAdminEndpoints.Audit(db, p, "PUBLISH_EXAM_VERSION", Guid.Empty);
            await db.SaveChangesAsync(ct); return Results.Created($"/api/cent/v1/assessment/exam-versions/{row.Id}/configuration", new { row.Id, row.ConfigurationRevision });
        });
        admin.MapPost("/{versionId}/publish", PublishVersion);
        admin.MapPost("/{versionId}/activate", PublishVersion); // Compatibility for older admin clients.
        admin.MapPost("/{versionId}/unarchive", (string versionId, ClaimsPrincipal actor, CentDbContext db,
            ICentMockAdmission admission, CancellationToken ct) => OpenVersion(versionId, actor, db, admission, restoring: true, ct));
        admin.MapPost("/{versionId}/archive", async (string versionId, ClaimsPrincipal p, CentDbContext db, CancellationToken ct) => {
            RequireOfficialVersion(versionId);
            var row = await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == versionId, ct);
            CentModule.Check(row is not null, "Exam version not found.", 404);
            row!.Status = "ARCHIVED"; row.AvailableForNewStarts = false; row.Revision++;
            CentAdminEndpoints.Audit(db, p, "ARCHIVE_EXAM_VERSION", Guid.Empty);
            await db.SaveChangesAsync(ct); return Results.Ok(new { row.Id, row.Status });
        });
    }

    private static Task<IResult> PublishVersion(string versionId, ClaimsPrincipal actor, CentDbContext db,
        ICentMockAdmission admission, CancellationToken ct) => OpenVersion(versionId, actor, db, admission, restoring: false, ct);

    private static async Task<IResult> OpenVersion(string versionId, ClaimsPrincipal actor, CentDbContext db,
        ICentMockAdmission admission, bool restoring, CancellationToken ct)
    {
        RequireOfficialVersion(versionId);
        var row = await db.ExamVersions.SingleOrDefaultAsync(v => v.Id == versionId, ct);
        if (row is { Status: "PUBLISHED", AvailableForNewStarts: true })
            return Results.Ok(new { row.Id, row.Status, row.AvailableForNewStarts });
        CentModule.Check(row is not null && (restoring ? row.Status == "ARCHIVED" : row.Status is "DRAFT" or "PUBLISHED"),
            restoring ? "فقط نسخه بایگانی‌شده را می‌توان بازگرداند." : "Only a draft or published exam version can be opened.",
            409, "exam_unavailable");
        var definition = CentExamJson.Read<ExamDefinition>(row!.DefinitionJson);
        definition.Validate();
        CentModule.Check(row.Id == definition.ExamVersionId && row.ConfigurationRevision == definition.ConfigurationRevision &&
            row.ContentReleaseId == definition.ContentReleaseId && row.SyllabusRevisionId == definition.SyllabusRevisionId,
            "Exam metadata does not match its definition.", 409, "exam_unavailable");
        await ValidatePublication(definition, actor.UserId(), db, admission, ct);
        row.Status = "PUBLISHED";
        row.AvailableForNewStarts = true;
        row.Revision++;
        CentAdminEndpoints.Audit(db, actor, restoring ? "UNARCHIVE_EXAM_VERSION" : "PUBLISH_EXAM_VERSION", Guid.Empty);
        await db.SaveChangesAsync(ct);
        return Results.Ok(new { row.Id, row.Status, row.AvailableForNewStarts });
    }

    private static async Task ValidatePublication(ExamDefinition definition, Guid actor, CentDbContext db,
        ICentMockAdmission admission, CancellationToken ct)
    {
        CentModule.Check(admission.IsConfigured && definition.SubmissionPolicyId is not null &&
            definition.ContentReleaseId is not null && definition.SyllabusRevisionId is not null,
            "Exam policies and content must be ready before publishing.", 409, "exam_unavailable");
        var release = await db.ExamContentReleases.AsNoTracking().Include(r => r.Questions).SingleOrDefaultAsync(r => r.Id == definition.ContentReleaseId, ct);
        CentExamAssembly.Ready(release?.ReviewedAt is not null && release.ReviewedBy is not null &&
            release.ExamVersionId == definition.ExamVersionId && release.SyllabusRevisionId == definition.SyllabusRevisionId);
        CentExamAssembly.Assemble(actor, Guid.NewGuid(), definition, await CentExamReleaseContent.Resolve(release!, (ids, token) => CentAdminExamDrafts.LoadBank(db, ids, token), ct),
            "publication-validation", DateTimeOffset.UnixEpoch);
    }

    private static ITimeLimitedDataProtector DiscountProtector(IDataProtectionProvider provider, Guid buyer, string versionId) =>
        provider.CreateProtector("Cent.ExamDiscount.v1", buyer.ToString("N"), versionId).ToTimeLimitedDataProtector();

    private static async Task<Guid?> SignedInOwner(HttpContext http)
    {
        var session = await http.AuthenticateAsync(CentModule.Scheme);
        return session.Succeeded ? session.Principal!.UserId() : null;
    }

    private static void RequireOfficialVersion(string id) =>
        CentModule.Check(!CentAdminExamDrafts.IsCustom(id) && !CentAdminExamDrafts.IsTemplate(id), "برای مدیریت آزمون‌های بانک سؤال از صفحه آزمون‌ها استفاده کنید.", 409, "exam_unavailable");
}

public sealed class CentExamDeadlineWorker(IServiceScopeFactory scopes, TimeProvider clock, ILogger<CentExamDeadlineWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken)) {
            try {
                Guid[] due;
                using (var scope = scopes.CreateScope()) due = await scope.ServiceProvider.GetRequiredService<ICentExamStore>().Due(clock.GetUtcNow(), stoppingToken);
                foreach (var id in due) {
                    try {
                        using var scope = scopes.CreateScope();
                        var store = scope.ServiceProvider.GetRequiredService<ICentExamStore>();
                        var owner = await store.Owner(id, stoppingToken);
                        if (owner is { } user) await scope.ServiceProvider.GetRequiredService<CentExamService>().Read(user, id, false, stoppingToken);
                    } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                    catch (Exception e) { logger.LogWarning("Cent exam {AttemptId} reconciliation failed: {Type}", id, e.GetType().Name); }
                }
            } catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { logger.LogWarning("Cent exam deadline reconciliation failed: {Type}", e.GetType().Name); }
        }
    }
}
