using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Cent.Module.Exams;

public interface ICentExamStore
{
    Task<CentExamVersion[]> Versions(CancellationToken ct);
    async Task<CentExamVersion?> Version(string id, CancellationToken ct) =>
        (await Versions(ct)).SingleOrDefault(v => v.Id == id);
    Task<CentExamContentRelease?> Release(string id, CancellationToken ct);
    Task<CentQuestion[]> BankQuestions(Guid[] ids, CancellationToken ct) => Task.FromResult(Array.Empty<CentQuestion>());
    Task<CentExamVersionQuestion[]> VersionQuestions(string id, CancellationToken ct) => Task.FromResult(Array.Empty<CentExamVersionQuestion>());
    Task<CentExamVersionSection[]> VersionSections(string id, CancellationToken ct) => Task.FromResult(Array.Empty<CentExamVersionSection>());
    Task<Dictionary<string, int>> VersionQuestionCounts(string id, CancellationToken ct) => Task.FromResult(new Dictionary<string, int>());
    Task<T> Start<T>(Guid owner, Guid requestId, Func<CentExamRun?, DateTimeOffset, Task<(CentExamRun Run, T Value)>> operation, CancellationToken ct);
    Task<T> Execute<T>(Guid owner, Guid id, Func<CentExamRun, DateTimeOffset, T> operation, CancellationToken ct);
    Task<Guid[]> History(Guid owner, Guid? before, int limit, CancellationToken ct);
    Task<Guid[]> ResumeCandidates(Guid owner, CancellationToken ct);
    Task<Guid[]> Due(DateTimeOffset now, CancellationToken ct);
    Task<Guid?> Owner(Guid attempt, CancellationToken ct);
    Task<bool> HasResult(Guid owner, string versionId, Guid attemptId, CancellationToken ct);
    Task<Guid?> ActiveAttempt(Guid owner, string versionId, CancellationToken ct);
    Task<bool> HasSubscription(Guid owner, CancellationToken ct) => Task.FromResult(false);
    Task<string[]> AvailablePackageExams(Guid owner, CancellationToken ct) => Task.FromResult(Array.Empty<string>());
    Task AuthorizePaidStart(Guid owner, string versionId, Guid orderId, CancellationToken ct, bool packageOnly = false) =>
        throw new CentException(403, "exam_payment_required", "برای این تلاش باید هزینه آزمون را پرداخت کنید.");
}

// SQL Server uses row locks. SQLite preview opens an immediate serializable write transaction.
public sealed class CentExamStore(CentDbContext db, TimeProvider clock) : ICentExamStore
{
    public Task<CentExamVersion[]> Versions(CancellationToken ct) => db.ExamVersions.AsNoTracking().OrderBy(v => v.Id).ToArrayAsync(ct);
    public Task<CentExamVersion?> Version(string id, CancellationToken ct) =>
        db.ExamVersions.AsNoTracking().SingleOrDefaultAsync(v => v.Id == id, ct);
    public Task<CentExamContentRelease?> Release(string id, CancellationToken ct) => db.ExamContentReleases.AsNoTracking().Include(r => r.Questions).SingleOrDefaultAsync(r => r.Id == id, ct);
    public Task<CentQuestion[]> BankQuestions(Guid[] ids, CancellationToken ct) => CentAdminExamDrafts.LoadBank(db, ids, ct);
    public Task<CentExamVersionQuestion[]> VersionQuestions(string id, CancellationToken ct) => CentAdminExamDrafts.LoadLinks(db, id, ct);
    public Task<CentExamVersionSection[]> VersionSections(string id, CancellationToken ct) => CentAdminExamDrafts.LoadSections(db, id, ct);
    public Task<Dictionary<string, int>> VersionQuestionCounts(string id, CancellationToken ct) => CentAdminExamDrafts.CountQuestionsBySubject(db, id, ct);
    private bool IsPreview => db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite";
    private void RequireProvider() => CentModule.Check(db.Database.IsSqlServer() || IsPreview,
        "Versioned Mock Exams require SQL Server or SQLite.", 409, "unsupported_exam_contract");

    internal static IQueryable<CentOrder> UnspentOrders(CentDbContext db, Guid owner, Guid productId) =>
        db.Orders.Where(o => o.UserId == owner && o.ProductId == productId && o.Kind == CentAdminExamDrafts.PaidKind &&
            !db.Attempts.Any(a => a.UserId == owner && a.RequestId == o.Id));

    private IQueryable<CentMockAttempt> VersionAttempts(Guid owner, string versionId) =>
        from mock in db.MockAttempts.AsNoTracking() join attempt in db.Attempts.AsNoTracking() on mock.AttemptId equals attempt.Id
        where attempt.UserId == owner && mock.ExamVersionId == versionId
        select mock;

    public Task<bool> HasResult(Guid owner, string versionId, Guid attemptId, CancellationToken ct) =>
        VersionAttempts(owner, versionId).AnyAsync(a => a.AttemptId == attemptId && a.ResultJson != null, ct);

    public Task<Guid?> ActiveAttempt(Guid owner, string versionId, CancellationToken ct) =>
        ActivePaidAttempt(db, owner, versionId, ct);

    internal static Task<Guid?> ActivePaidAttempt(CentDbContext db, Guid owner, string versionId, CancellationToken ct) =>
        (from mock in db.MockAttempts.AsNoTracking() join attempt in db.Attempts.AsNoTracking() on mock.AttemptId equals attempt.Id
         where attempt.UserId == owner && mock.ExamVersionId == versionId && (mock.Status == "ACTIVE" || mock.Status == "SUBMITTING")
         orderby attempt.CreatedAt descending, attempt.Id descending
         select (Guid?)mock.AttemptId).FirstOrDefaultAsync(ct);

    internal sealed record ExamPurchaseAccess(Guid? ActiveAttemptId, Guid? OrderId, Guid? PackageAttemptId, bool CanPurchase, Guid? LatestResultAttemptId);

    internal async Task<ExamPurchaseAccess> PaidAccess(Guid owner, string versionId, CancellationToken ct)
    {
        var packageOnly = await db.ExamVersions.Where(v => v.Id == versionId &&
            (v.Status == "PUBLISHED" || v.Status == "ARCHIVED")).Select(v => (bool?)v.PackageOnly).SingleOrDefaultAsync(ct);
        CentModule.Check(packageOnly.HasValue, "آزمون قابل خرید پیدا نشد.", 404);
        var activeAttemptId = await ActiveAttempt(owner, versionId, ct);
        var latestResult = await VersionAttempts(owner, versionId).Where(a => a.ResultJson != null)
            .OrderByDescending(a => a.EffectiveEndedAt).ThenByDescending(a => a.AttemptId)
            .Select(a => (Guid?)a.AttemptId).FirstOrDefaultAsync(ct);
        if (!CentAdminExamDrafts.HasProductId(versionId)) return new(activeAttemptId, null, null, false, latestResult);
        var productId = CentAdminExamDrafts.ProductId(versionId);
        var packageAttemptId = await PackageAccess(owner).Where(e => e.ExamVersionId == versionId).OrderBy(e => e.ExpiresAtUtc == null)
            .ThenBy(e => e.ExpiresAtUtc).ThenBy(e => e.Id).Select(e => (Guid?)e.Id).FirstOrDefaultAsync(ct);
        if (packageOnly == true) return new(activeAttemptId, null, packageAttemptId, false, latestResult);
        var orderId = await UnspentOrders(db, owner, productId).Where(o => o.Status == "PAID")
            .OrderBy(o => o.CreatedAt).Select(o => (Guid?)o.Id).FirstOrDefaultAsync(ct);
        var canPurchase = await db.Products.AnyAsync(p => p.Id == productId && p.Kind == CentAdminExamDrafts.PaidKind && p.Active, ct);
        return new(activeAttemptId, orderId, packageAttemptId, canPurchase, latestResult);
    }

    public Task<string[]> AvailablePackageExams(Guid owner, CancellationToken ct) =>
        PackageAccess(owner).Select(entry => entry.ExamVersionId).Distinct().ToArrayAsync(ct);

    private IQueryable<CentPackageExamAttempt> PackageAccess(Guid owner) =>
        PackageAccess(db, owner, clock.GetUtcNow().UtcDateTime);

    internal static IQueryable<CentPackageExamAttempt> PackageAccess(CentDbContext db, Guid owner, DateTime nowUtc)
    {
        return from entry in db.Set<CentPackageExamAttempt>() join order in db.Orders on entry.OrderId equals order.Id
            join grant in db.Entitlements on order.Id equals grant.OrderId
            where order.UserId == owner && order.Kind == "SUBJECT_ORDER" && order.Status == "PAID"
                && grant.RevokedAt == null && (entry.ExpiresAtUtc == null || entry.ExpiresAtUtc > nowUtc)
            select entry;
    }

    internal static async Task<CentProduct> FindPaidProduct(CentDbContext db, string versionId, CancellationToken ct)
    {
        CentModule.Check(CentAdminExamDrafts.HasProductId(versionId),
            "آزمون قابل خرید پیدا نشد.", 404);
        var productId = CentAdminExamDrafts.ProductId(versionId);
        var product = await db.Products.AsNoTracking().SingleOrDefaultAsync(p => p.Id == productId &&
            p.Kind == CentAdminExamDrafts.PaidKind && p.Active, ct);
        CentModule.Check(product is not null, "آزمون قابل خرید پیدا نشد.", 404);
        return product!;
    }

    public Task<bool> HasSubscription(Guid owner, CancellationToken ct) => new CentAccess(db).HasSubscription(owner, ct);

    public async Task AuthorizePaidStart(Guid owner, string versionId, Guid orderId, CancellationToken ct, bool packageOnly = false)
    {
        var productId = CentAdminExamDrafts.ProductId(versionId);
        CentModule.Check(await PackageAccess(owner).AnyAsync(e => e.ExamVersionId == versionId, ct) ||
            (!packageOnly && await UnspentOrders(db, owner, productId).AnyAsync(o => o.Id == orderId && o.Status == "PAID", ct)),
            "برای این تلاش باید آزمون یا بستهٔ شامل آن را خریداری کنید.", 403, "exam_payment_required");
        CentModule.Check(await ActiveAttempt(owner, versionId, ct) is null,
            "ابتدا تلاش فعلی را ادامه دهید.", 409, "exam_attempt_active");
    }
    public async Task<T> Start<T>(Guid owner, Guid requestId,
        Func<CentExamRun?, DateTimeOffset, Task<(CentExamRun Run, T Value)>> operation, CancellationToken ct)
    {
        RequireProvider();
        await using var tx = await db.Database.BeginTransactionAsync(IsPreview ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, ct);
        // Per-owner DB lock also serializes competing first starts with the same requestId.
        var users = IsPreview ? db.Users.Where(u => u.Id == owner) :
            db.Users.FromSqlInterpolated($"SELECT * FROM cent_users WITH (UPDLOCK, ROWLOCK) WHERE Id = {owner}");
        var user = await users.SingleOrDefaultAsync(ct);
        CentModule.Check(user is not null, "Owner not found.", 404, "attempt_not_found");
        var old = await db.Attempts.SingleOrDefaultAsync(a => a.UserId == owner && a.RequestId == requestId, ct);
        CentModule.Check(old is null || old.Kind == "mock", "Request identity belongs to an existing assessment.", 409, "command_conflict");
        var run = old is null ? null : await Load(owner, old.Id, ct);
        var (updated, value) = await operation(run, clock.GetUtcNow());
        if (run is null) {
            db.Attempts.Add(updated.Attempt); db.MockAttempts.Add(updated.Mock);
            db.AttemptSections.AddRange(updated.Sections); db.AttemptQuestions.AddRange(updated.Questions);
        }
        AddReceipts(updated);
        await Save(ct); await tx.CommitAsync(ct);
        return value;
    }
    public async Task<T> Execute<T>(Guid owner, Guid id, Func<CentExamRun, DateTimeOffset, T> operation, CancellationToken ct)
    {
        RequireProvider();
        await using var tx = await db.Database.BeginTransactionAsync(IsPreview ? IsolationLevel.Serializable : IsolationLevel.ReadCommitted, ct);
        var run = await Load(owner, id, ct);
        // Decision time is read only after the database lock is owned.
        var now = clock.GetUtcNow();
        T? value = default; CentException? error = null;
        try { value = operation(run, now); }
        catch (CentException ex) { error = ex; }
        AddReceipts(run);
        await Save(ct);
        await tx.CommitAsync(ct);
        if (error is not null) throw error;
        return value!;
    }
    private async Task Save(CancellationToken ct)
    {
        db.ChangeTracker.DetectChanges();
        // Close the prior ACTIVE row before setting its successor ACTIVE. This avoids
        // relying on EF update ordering for the filtered single-active-section index.
        var activations = db.ChangeTracker.Entries<CentAttemptSection>()
            .Where(e => e.State == EntityState.Modified && e.Entity.State == "ACTIVE" &&
                e.OriginalValues.GetValue<string>(nameof(CentAttemptSection.State)) != "ACTIVE")
            .Select(e => (Entry: e, Activation: e.CurrentValues.Clone())).ToArray();
        foreach (var (entry, _) in activations) entry.State = EntityState.Unchanged;
        await db.SaveChangesAsync(ct);
        if (activations.Length == 0) return;
        // Setting Unchanged discards the edited values. Restore the activation
        // timestamp and deadline before saving the successor in the same transaction.
        foreach (var (entry, activation) in activations) entry.CurrentValues.SetValues(activation);
        await db.SaveChangesAsync(ct);
    }
    private void AddReceipts(CentExamRun run)
    {
        foreach (var r in run.Receipts)
            if (db.Entry(r).State == EntityState.Detached) db.ExamCommandReceipts.Add(r);
    }
    private async Task<CentExamRun> Load(Guid owner, Guid id, CancellationToken ct)
    {
        // Owner predicate is in the lock query: foreign/missing IDs are indistinguishable.
        var mocks = IsPreview
            ? db.MockAttempts.Where(m => m.AttemptId == id && db.Attempts.Any(a => a.Id == id && a.UserId == owner))
            : db.MockAttempts.FromSqlInterpolated($"SELECT m.* FROM cent_mock_attempts m WITH (UPDLOCK, ROWLOCK) INNER JOIN cent_attempts a ON a.Id = m.AttemptId WHERE m.AttemptId = {id} AND a.UserId = {owner}");
        var mock = await mocks.SingleOrDefaultAsync(ct);
        CentModule.Check(mock is not null, "Attempt not found.", 404, "attempt_not_found");
        return new CentExamRun { Mock = mock!, Attempt = await db.Attempts.SingleAsync(a => a.Id == id, ct),
            Sections = await db.AttemptSections.Where(s => s.AttemptId == id).OrderBy(s => s.Order).ToListAsync(ct),
            Questions = await db.AttemptQuestions.Where(q => q.AttemptId == id).OrderBy(q => q.Position).ToListAsync(ct),
            Receipts = await db.ExamCommandReceipts.Where(r => r.AttemptId == id).ToListAsync(ct) };
    }
    public async Task<Guid[]> History(Guid owner, Guid? before, int limit, CancellationToken ct)
    {
        var query = from a in db.Attempts.AsNoTracking() join m in db.MockAttempts.AsNoTracking() on a.Id equals m.AttemptId
            where a.UserId == owner select a;
        if (before is { } id) {
            var cursor = await query.SingleOrDefaultAsync(a => a.Id == id, ct);
            CentModule.Check(cursor is not null, "Invalid history cursor.");
            query = query.Where(a => a.CreatedAt < cursor!.CreatedAt || (a.CreatedAt == cursor.CreatedAt && a.Id.CompareTo(id) < 0));
        }
        return await query.OrderByDescending(a => a.CreatedAt).ThenByDescending(a => a.Id).Take(limit).Select(a => a.Id).ToArrayAsync(ct);
    }
    public Task<Guid[]> ResumeCandidates(Guid owner, CancellationToken ct) =>
        (from a in db.Attempts.AsNoTracking()
         join m in db.MockAttempts.AsNoTracking() on a.Id equals m.AttemptId
         where a.UserId == owner && (m.Status == "ACTIVE" || m.Status == "SUBMITTING")
         orderby a.CreatedAt descending, a.Id descending
         select a.Id).ToArrayAsync(ct);
    public Task<Guid[]> Due(DateTimeOffset now, CancellationToken ct) => db.MockAttempts.AsNoTracking()
        .Where(m => (m.Status == "ACTIVE" && m.PausedAt == null && (m.ActiveDeadline <= now || m.PresenceUntil <= now)) || m.Status == "SUBMITTING")
        .OrderBy(m => m.ActiveDeadline).Select(m => m.AttemptId).Take(100).ToArrayAsync(ct);
    public Task<Guid?> Owner(Guid attempt, CancellationToken ct) => db.Attempts.AsNoTracking().Where(a => a.Id == attempt && a.Kind == "mock")
        .Select(a => (Guid?)a.UserId).SingleOrDefaultAsync(ct);
}
