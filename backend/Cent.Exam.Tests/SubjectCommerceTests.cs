using System.Text.Json;
using Cent.Module;
using Cent.Module.Curriculum;
using Cent.Module.Exams;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;

namespace Cent.Exam.Tests;

public sealed class SubjectCommerceTests
{
    [Fact]
    public void Commerce_migration_is_additive_and_confined_to_Cent_objects()
    {
        var operations = new Cent.Module.Migrations.SubjectCommerce().UpOperations;
        var tables = operations.OfType<Microsoft.EntityFrameworkCore.Migrations.Operations.CreateTableOperation>().ToArray();
        Assert.Equal(6, tables.Length);
        Assert.All(tables, t => {
            Assert.StartsWith("cent_", t.Name);
            Assert.All(t.ForeignKeys, f => { Assert.StartsWith("cent_", f.PrincipalTable); Assert.Equal(Microsoft.EntityFrameworkCore.Migrations.ReferentialAction.NoAction, f.OnDelete); });
        });
        Assert.DoesNotContain(operations, op => op is Microsoft.EntityFrameworkCore.Migrations.Operations.DropTableOperation or
            Microsoft.EntityFrameworkCore.Migrations.Operations.DeleteDataOperation or Microsoft.EntityFrameworkCore.Migrations.Operations.UpdateDataOperation);
    }
    private sealed class Fixture : IAsyncDisposable
    {
        public SqliteConnection Connection = new("Data Source=:memory:");
        public ReleaseTestContext Db = null!;
        public CentSubjectCommerce Commerce = null!;
        public CentPayments Payments = null!;
        public CentUser Owner = new() { Email = "buyer@example.invalid", NormalizedEmail = "BUYER@EXAMPLE.INVALID" };
        public static async Task<Fixture> Create(CentGateway? testGateway = null)
        {
            var f = new Fixture(); await f.Connection.OpenAsync();
            f.Db = new(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(f.Connection).Options);
            await f.Db.Database.EnsureCreatedAsync(); await new CentCurriculumImporter(f.Db).Import(includeReviewed: false);
            f.Db.Users.Add(f.Owner); await f.Db.SaveChangesAsync(); await CentSubjectCatalog.PrepareOffers(f.Db);
            // A disposable test-only approval exercises payment mechanics. It is
            // never written to a normal catalog or used as academic evidence.
            foreach (var o in await f.Db.Set<CentSubjectOffer>().ToListAsync()) {
                Assert.Equal("[]", o.PlansJson);
                o.PlansJson = """[{"months":12,"priceRial":4900000,"salePriceRial":null}]""";
                o.Available = true; o.ReviewedBy = "isolated test fixture"; o.ReviewedAt = DateTimeOffset.UtcNow;
            }
            foreach (var p in await f.Db.Products.ToListAsync()) p.Active = true;
            await f.Db.SaveChangesAsync();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
                ["Cent:Payments:AllowDevelopmentMock"] = "true", ["Cent:ClientBaseUrl"] = "http://localhost:5173/cent-s", ["Cent:PublicApiBaseUrl"] = "http://localhost:5108"
            }).Build();
            var gateway = testGateway ?? new CentGateway(new HttpClient(), config, new Development());
            f.Commerce = new(f.Db, gateway); f.Payments = new(f.Db, gateway); return f;
        }
        public async Task<CentOrder> Order(string[] subjects, bool renewal = false)
        {
            var q = await Commerce.Quote(Owner.Id, subjects, default);
            var response = AsJson(await Commerce.Checkout(Owner.Id, q.Id, Guid.NewGuid(), renewal, Owner.Email, default));
            return await Db.Orders.AsNoTracking().SingleAsync(o => o.Id == response.GetProperty("id").GetGuid());
        }
        public async Task Pay(CentOrder o)
        {
            await Db.Set<CentSubjectOrder>().Where(s => s.OrderId == o.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DevelopmentOutcome, "success"));
            Assert.True(await Payments.Confirm(o.Id, default));
        }
        public async ValueTask DisposeAsync() { await Db.DisposeAsync(); await Connection.DisposeAsync(); }
    }
    private sealed class Development : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Development;
        public string ApplicationName { get; set; } = "Cent.Exam.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
    private static JsonElement AsJson(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Theory]
    [InlineData(false, 980000, 8820000)]
    [InlineData(true, 10, 8820000)]
    [InlineData(true, 100, 0)]
    public async Task Discount_prices_are_frozen_in_the_order_and_single_use_is_enforced(bool percentage, long value, long payable)
    {
        await using var f = await Fixture.Create();
        var discount = new CentDiscountCode { Code = "ABCDEF0123456789", Percentage = percentage, Value = value, UserLimit = 1 };
        var otherBuyer = new CentUser { Email = "other@example.invalid", NormalizedEmail = "OTHER@EXAMPLE.INVALID" };
        f.Db.AddRange(discount, otherBuyer);
        await f.Db.SaveChangesAsync();

        var original = await f.Commerce.Quote(f.Owner.Id, ["math", "reading"], default);
        var quote = await f.Commerce.ApplyDiscount(f.Owner.Id, original.Id, " abcdef0123456789 ", default);
        var other = await f.Commerce.Quote(otherBuyer.Id, ["math"], default);
        var otherDiscount = await f.Commerce.ApplyDiscount(otherBuyer.Id, other.Id, discount.Code, default);
        Assert.Equal(payable, quote.PayableRial);
        Assert.Equal(payable, quote.Lines.Sum(l => l.PayableRial));
        Assert.Equal(original.PayableRial - payable, quote.CodeDiscount!.AmountRial);

        var requestId = Guid.NewGuid();
        var checkout = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, requestId, false, f.Owner.Email, default));
        var orderId = checkout.GetProperty("id").GetGuid();
        Assert.Equal(payable, checkout.GetProperty("amountRial").GetInt64());
        var order = await f.Db.Orders.AsNoTracking().SingleAsync();
        Assert.Equal(discount.Id, order.DiscountCodeId);
        if (payable == 0) {
            Assert.Equal("NO_PAYMENT", order.Provider);
            Assert.Equal("PAID", order.Status);
            Assert.Equal(2, await f.Db.Set<CentSubjectAccess>().CountAsync());
        }
        var replay = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, requestId, false, f.Owner.Email, default));
        Assert.Equal(orderId, replay.GetProperty("id").GetGuid());
        var error = await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Checkout(otherBuyer.Id, otherDiscount.Id, Guid.NewGuid(), false, otherBuyer.Email, default));
        Assert.Equal("discount_finished", error.Code);
        Assert.Equal(1, await f.Db.Orders.CountAsync());
    }

    [Fact]
    public async Task Expired_and_deactivated_discounts_look_finished_and_five_failures_lock_the_buyer()
    {
        await using var f = await Fixture.Create();
        var inactive = new CentDiscountCode { Code = "0000000000000001", Value = 100, DeactivatedAtUtc = DateTime.UtcNow };
        var expired = new CentDiscountCode { Code = "0000000000000002", Value = 100, ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1) };
        var active = new CentDiscountCode { Code = "0000000000000003", Value = 100 };
        f.Db.AddRange(inactive, expired, active);
        await f.Db.SaveChangesAsync();
        var quote = await f.Commerce.Quote(f.Owner.Id, ["math"], default);
        Task<SubjectQuote> Apply(string code) => f.Commerce.ApplyDiscount(f.Owner.Id, quote.Id, code, default);

        var deactivated = await Assert.ThrowsAsync<CentException>(() => Apply(inactive.Code));
        var ended = await Assert.ThrowsAsync<CentException>(() => Apply(expired.Code));
        Assert.Equal("discount_finished", deactivated.Code);
        Assert.Equal(deactivated.Message, ended.Message);
        for (var i = 0; i < 2; i++)
            Assert.Equal("discount_invalid", (await Assert.ThrowsAsync<CentException>(() => Apply("wrong"))).Code);
        var fifth = await Assert.ThrowsAsync<CentException>(() => Apply("wrong"));
        Assert.Equal("discount_attempt_limit", fifth.Code);
        Assert.Equal(900, fifth.RetryAfterSeconds);
        f.Db.ChangeTracker.Clear();
        Assert.Equal("discount_attempt_limit", (await Assert.ThrowsAsync<CentException>(() => Apply(active.Code))).Code);
        await f.Db.Set<CentDiscountAttempts>().ExecuteUpdateAsync(s => s.SetProperty(a => a.WindowEndsAtUtc, DateTime.UtcNow.AddMinutes(-1)));
        f.Db.ChangeTracker.Clear();
        var discounted = await Apply(active.Code);
        Assert.Equal(quote.PayableRial - 100, discounted.PayableRial);
        await f.Db.Set<CentDiscountCode>().Where(d => d.Id == active.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(d => d.DeactivatedAtUtc, DateTime.UtcNow));
        var checkout = await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Checkout(f.Owner.Id, discounted.Id, Guid.NewGuid(), false, f.Owner.Email, default));
        Assert.Equal("discount_finished", checkout.Code);
        Assert.Empty(await f.Db.Orders.ToListAsync());
    }

    private sealed class Provider : HttpMessageHandler
    {
        public bool Success;
        public List<long> Amounts = [];
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
            Amounts.Add(body.GetProperty("amount").GetInt64());
            var json = request.RequestUri!.AbsolutePath.Contains("request")
                ? JsonSerializer.Serialize(new { data = new { code = 100, authority = "A" + body.GetProperty("metadata").GetProperty("order_id").GetGuid().ToString("N") } })
                : Success ? "{\"data\":{\"code\":101,\"ref_id\":123456}}" : "{\"errors\":{\"code\":-51}}";
            return new(System.Net.HttpStatusCode.OK) { Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json") };
        }
    }
    [Fact]
    public async Task Provider_verification_uses_frozen_amount_and_reference_replay_cannot_grant_another_order()
    {
        var handler = new Provider();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Cent:Payments:MerchantId"] = Guid.NewGuid().ToString(), ["Cent:Payments:Sandbox"] = "true",
            ["Cent:ClientBaseUrl"] = "http://localhost:5173/cent-s", ["Cent:PublicApiBaseUrl"] = "http://localhost:5108"
        }).Build();
        await using var f = await Fixture.Create(new CentGateway(new HttpClient(handler), config, new Development()));
        var first = await f.Order(["math", "reading"]);
        Assert.False(await f.Payments.Confirm(first.Id, default));
        Assert.Empty(await f.Db.Set<CentSubjectAccess>().ToListAsync());
        Assert.Equal("FAILED", (await f.Db.Orders.AsNoTracking().SingleAsync()).Status);
        handler.Success = true; Assert.True(await f.Payments.Confirm(first.Id, default));
        Assert.All(handler.Amounts, a => Assert.Equal(9_800_000, a));
        var second = await f.Order(["biology"]);
        Assert.Equal("payment_reference_reused", (await Assert.ThrowsAsync<CentException>(() => f.Payments.Confirm(second.Id, default))).Code);
        f.Db.ChangeTracker.Clear();
        Assert.Equal(2, await f.Db.Set<CentSubjectAccess>().CountAsync()); Assert.Single(await f.Db.Entitlements.ToListAsync());
        Assert.Equal("PENDING", (await f.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == second.Id)).Status);
    }
    [Fact]
    public async Task Existing_release_scoped_grants_still_exclude_unreviewed_lessons()
    {
        await using var f = await Fixture.Create(); var order = await f.Order(["math", "reading"]); await f.Pay(order);
        await f.Db.Set<CentSubjectAccess>().ExecuteUpdateAsync(
            grants => grants.SetProperty(grant => grant.ContentReleaseId, CurriculumReleases.BundledReleaseId));
        var access = new CentAccess(f.Db); var training = CurriculumIdentity.Id("training:math");
        var documents = await f.Db.Documents.Where(d => d.TrainingId == training).ToListAsync();
        var allowed = await access.ReviewedSources(f.Owner.Id, training, default); Assert.Equal(2, allowed.Count);
        foreach (var d in documents) {
            if (d.SourceId is { } source && allowed.Contains(source)) Assert.Equal(d.Id, (await access.RequireDocument(f.Owner.Id, d.Id, default)).Id);
            else Assert.Equal("content_review_pending", (await Assert.ThrowsAsync<CentException>(() => access.RequireDocument(f.Owner.Id, d.Id, default))).Code);
        }
        Assert.Empty(await access.ReviewedSources(Guid.NewGuid(), training, default));
    }

    [Fact]
    public async Task Catalog_counts_database_rows_and_keeps_disabled_offers_closed()
    {
        await using var f = await Fixture.Create();
        var local = new CentTraining { Title = "Local notes verification", Published = true };
        f.Db.Trainings.Add(local); await f.Db.SaveChangesAsync();
        var catalog = await CentSubjectCatalog.Read(f.Db, default);
        Assert.Equal(6, catalog.Length); Assert.DoesNotContain(catalog, s => s.TrainingId == local.Id);
        var corpus = CentCurriculumImporter.Bundled();
        foreach (var s in catalog) {
            Assert.True(s.Available); Assert.Equal(4_900_000, s.PriceRial);
            Assert.Equal(corpus.Sections.Count(l => corpus.Sources.Any(src => src.Key == l.SourceKey && src.Course == s.SubjectId)), s.Published.Lessons);
            Assert.Equal(corpus.Questions.Count(q => q.Course == s.SubjectId), s.Published.Questions);
            Assert.True(s.Reviewed.Lessons > 0); Assert.True(s.Reviewed.Lessons < s.Published.Lessons || s.SubjectId == "reading");
        }
        var math = await f.Db.Set<CentSubjectOffer>().FindAsync("math"); math!.Available = false; await f.Db.SaveChangesAsync();
        Assert.False((await CentSubjectCatalog.Read(f.Db, default)).Single(s => s.SubjectId == "math").Available);
        Assert.Equal("subject_unavailable", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Quote(f.Owner.Id, ["math"], default))).Code);
    }
    [Fact]
    public async Task Checkout_grants_cart_access_without_collecting_payment_when_unconfigured()
    {
        var gateway = new CentGateway(new HttpClient(), new ConfigurationBuilder().Build(), new Development());
        await using var f = await Fixture.Create(gateway);
        var quote = await f.Commerce.Quote(f.Owner.Id, ["physics"], default);
        var cart = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, Guid.NewGuid(), false, f.Owner.Email, default));
        Assert.Equal("NO_PAYMENT", cart.GetProperty("provider").GetString());
        Assert.All(await f.Db.Orders.AsNoTracking().ToListAsync(), order => {
            Assert.Equal("PAID", order.Status);
            Assert.Null(order.PaidAt);
            Assert.Null(order.Authority);
            Assert.Null(order.Reference);
        });
        Assert.Equal(1, await f.Db.Entitlements.CountAsync());
        Assert.True(await new CentAccess(f.Db).HasSubject(f.Owner.Id, "physics", default));
    }

    [Fact]
    public async Task Reviewed_lessons_can_be_purchased_without_published_questions()
    {
        await using var f = await Fixture.Create();
        await f.Db.Questions.Where(q => q.Subject == "math")
            .ExecuteUpdateAsync(q => q.SetProperty(question => question.Active, false));

        var catalog = await CentSubjectCatalog.Read(f.Db, default);
        var math = catalog.Single(course => course.SubjectId == "math");
        Assert.True(math.Reviewed.Lessons > 0);
        Assert.Equal(0, math.Published.Questions);
        Assert.Equal(0, math.Reviewed.Questions);
        Assert.True(math.Available);

        var order = await f.Order(["math"]);
        await f.Pay(order);
        Assert.True(await new CentAccess(f.Db).HasSubject(f.Owner.Id, "math", default));
    }
    [Fact]
    public async Task Quote_validates_selection_expiry_and_owner_and_recovers_consumed_quote()
    {
        await using var f = await Fixture.Create();
        Assert.Equal("duplicate_subject", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Quote(f.Owner.Id, ["math", "math"], default))).Code);
        Assert.Equal("unknown_subject", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Quote(f.Owner.Id, ["invalid"], default))).Code);
        var math = await f.Db.Courses.SingleAsync(c => c.Code == "math");
        math.Title = "Updated mathematics title";
        await f.Db.SaveChangesAsync();
        var q = await f.Commerce.Quote(f.Owner.Id, ["math", "physics"], default);
        Assert.Equal(math.Title, q.Lines.Single(l => l.SubjectId == math.Code).Title);
        Assert.Equal(9_800_000, q.PayableRial); Assert.Equal(q.PayableRial, q.Lines.Sum(l => l.PayableRial));
        Assert.Equal(404, (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Checkout(Guid.NewGuid(), q.Id, Guid.NewGuid(), false, "x", default))).Status);
        var request = Guid.NewGuid(); var first = AsJson(await f.Commerce.Checkout(f.Owner.Id, q.Id, request, false, f.Owner.Email, default));
        var row = await f.Db.Set<CentSubjectQuote>().FindAsync(q.Id); row!.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); await f.Db.SaveChangesAsync();
        var again = AsJson(await f.Commerce.Checkout(f.Owner.Id, q.Id, request, false, f.Owner.Email, default));
        Assert.Equal(first.GetProperty("id").GetGuid(), again.GetProperty("id").GetGuid()); Assert.Single(await f.Db.Orders.ToListAsync());
        var next = await f.Commerce.Quote(f.Owner.Id, ["reading"], default);
        Assert.Equal("request_conflict", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Checkout(f.Owner.Id, next.Id, request, false, f.Owner.Email, default))).Code);
        var nextRow = await f.Db.Set<CentSubjectQuote>().FindAsync(next.Id); nextRow!.ExpiresAt = DateTimeOffset.UtcNow.AddMinutes(-1); await f.Db.SaveChangesAsync();
        Assert.Equal("quote_expired", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Checkout(f.Owner.Id, next.Id, Guid.NewGuid(), false, f.Owner.Email, default))).Code);
    }
    [Fact]
    public async Task Verification_is_required_and_bundle_settlement_is_idempotent_and_subject_scoped()
    {
        await using var f = await Fixture.Create(); var o = await f.Order(["reading", "math"]);
        Assert.False(await f.Payments.Confirm(o.Id, default)); Assert.Empty(await f.Db.Entitlements.ToListAsync());
        await f.Pay(o); await f.Payments.Confirm(o.Id, default);
        Assert.Single(await f.Db.Entitlements.ToListAsync()); Assert.Equal(2, await f.Db.Set<CentSubjectAccess>().CountAsync());
        var access = new CentAccess(f.Db);
        Assert.True(await access.HasSubject(f.Owner.Id, "reading", default)); Assert.False(await access.HasSubject(f.Owner.Id, "biology", default));
        Assert.False(await access.HasSubject(Guid.NewGuid(), "reading", default));
        var grant = await f.Db.Set<CentSubjectAccess>().SingleAsync(a => a.SubjectId == "reading");
        Assert.Equal(grant.StartsAt.AddMonths(12), grant.ExpiresAt);
        grant.RevokedAt = DateTimeOffset.UtcNow; await f.Db.SaveChangesAsync();
        Assert.False(await access.HasSubject(f.Owner.Id, "reading", default)); Assert.True(await access.HasSubject(f.Owner.Id, "math", default));
        var parent = await f.Db.Entitlements.SingleAsync(); parent.RevokedAt = DateTimeOffset.UtcNow; await f.Db.SaveChangesAsync();
        Assert.False(await access.HasSubject(f.Owner.Id, "math", default));
    }
    [Fact]
    public async Task Existing_access_blocks_new_quotes_and_stale_checkouts_until_expiry()
    {
        await using var f = await Fixture.Create();
        var stale = await f.Commerce.Quote(f.Owner.Id, ["math", "biology"], default);
        var order = await f.Order(["math"]);
        await f.Pay(order);

        Assert.Equal("already_owned", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Quote(f.Owner.Id, ["math"], default))).Code);
        Assert.Equal("already_owned", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Checkout(f.Owner.Id, stale.Id, Guid.NewGuid(), true, f.Owner.Email, default))).Code);
        Assert.Single(await f.Db.Orders.ToListAsync());

        var original = await f.Db.Set<CentSubjectAccess>().SingleAsync();
        original.StartsAt = DateTimeOffset.UtcNow.AddMonths(-12);
        original.ExpiresAt = DateTimeOffset.UtcNow;
        await f.Db.SaveChangesAsync();
        Assert.False(await new CentAccess(f.Db).HasSubject(f.Owner.Id, "math", default));
        var next = await f.Order(["math"]);
        await f.Pay(next);
        Assert.True(await new CentAccess(f.Db).HasSubject(f.Owner.Id, "math", default));
    }
    [Fact]
    public async Task Cart_prices_a_package_and_permanent_course_and_grants_the_frozen_terms()
    {
        await using var f = await Fixture.Create();
        var pack = new CentRecommendedBundle { Id = "mixed-cart-test", Title = "Mixed cart test", Active = true,
            SubjectsJson = """["math","reading"]""", PlansJson = """[{"months":6,"priceRial":501,"salePriceRial":401}]""" };
        f.Db.Add(pack);
        var biology = await f.Db.Set<CentSubjectOffer>().FindAsync("biology");
        biology!.PlansJson = """[{"months":1,"priceRial":100},{"months":0,"priceRial":900}]""";
        await f.Db.SaveChangesAsync();
        var selections = new CartSelection[] { new(pack.Id, 6, true), new("biology", 0, false) };
        Assert.Equal("duplicate_subject", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.QuoteCart(f.Owner.Id, [selections[0], new("math", 12, false)], default))).Code);
        var quote = await f.Commerce.QuoteCart(f.Owner.Id, selections, default);
        Assert.Equal(1301, quote.PayableRial);
        Assert.Equal(100, quote.DiscountRial);
        Assert.Equal(quote.PayableRial, quote.Lines.Sum(line => line.PayableRial));
        pack.PlansJson = """[{"months":6,"priceRial":501,"salePriceRial":409}]""";
        await f.Db.SaveChangesAsync();
        Assert.Equal("cart_changed", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Checkout(f.Owner.Id, quote.Id, Guid.NewGuid(), false, f.Owner.Email, default))).Code);
        quote = await f.Commerce.QuoteCart(f.Owner.Id, selections, default);
        var response = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, Guid.NewGuid(), false, f.Owner.Email, default));
        var order = await f.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == response.GetProperty("id").GetGuid());
        Assert.Equal(1309, order.AmountRial);
        Assert.Empty(await f.Db.Set<CentSubjectAccess>().ToListAsync());
        pack.Active = false;
        biology.PlansJson = "[]";
        await f.Db.SaveChangesAsync();
        await f.Pay(order);
        var grants = await f.Db.Set<CentSubjectAccess>().ToListAsync();
        Assert.Equal(3, grants.Count);
        Assert.Null(grants.Single(grant => grant.SubjectId == "biology").ExpiresAt);
        Assert.All(grants.Where(grant => grant.SubjectId != "biology"), grant => Assert.Equal(grant.StartsAt.AddMonths(6), grant.ExpiresAt));
        var access = new CentAccess(f.Db);
        Assert.True(await access.HasSubject(f.Owner.Id, "biology", default));
        var biologyDocument = await f.Db.Documents.FirstAsync(d => d.TrainingId == CurriculumIdentity.Id("training:biology") && d.Published);
        Assert.Equal(biologyDocument.Id, (await access.RequireDocument(f.Owner.Id, biologyDocument.Id, default)).Id);
        biology = await f.Db.Set<CentSubjectOffer>().FindAsync("biology");
        biology!.PlansJson = """[{"months":1,"priceRial":100}]""";
        await f.Db.SaveChangesAsync();
        Assert.Equal("already_owned", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.QuoteCart(f.Owner.Id, [new("biology", 1, false)], default))).Code);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task Package_allows_repeat_attempts_and_keeps_each_result(bool includesCourse, bool free)
    {
        await using var f = await Fixture.Create();
        var id = "custom-" + Guid.NewGuid().ToString("N");
        var question = new CentQuestion { Subject = "math", Kind = "simulator", Text = "Sample", OptionsJson = """["A","B"]""" };
        var definition = new {
            label = "Package simulator", durationMinutes = 10, questionIds = new[] { question.Id },
            template = new { kind = "simulator", revision = 1, sections = new[] { new { subjectId = "math", questionCount = 1, durationMinutes = 10 } } }
        };
        var version = new CentExamVersion { Id = id, ConfigurationRevision = id, DefinitionJson = CentExamJson.Write(definition),
            Status = "PUBLISHED", AvailableForNewStarts = true, PackageOnly = true };
        var package = new CentRecommendedBundle { Id = "simulator-package", Title = "Simulator package", Active = true,
            SubjectsJson = includesCourse ? """["math"]""" : "[]",
            PlansJson = free ? """[{"months":1,"priceRial":0}]""" : """[{"months":1,"priceRial":1000,"salePriceRial":900}]""",
            ExamVersionIdsJson = JsonSerializer.Serialize(new[] { id }) };
        f.Db.AddRange(question, version, package);
        await f.Db.SaveChangesAsync();
        var clock = new ExamClock { Now = DateTimeOffset.UtcNow };
        var store = new CentExamStore(f.Db, clock);
        var access = new CentAccess(f.Db);
        var service = new CentExamService(store, new ExistingCentMockAdmission(access));
        async Task<bool> IsLocked(Guid owner) => AsJson(await service.Versions(default, owner)).GetProperty("versions")
            .EnumerateArray().Single(v => v.GetProperty("examVersionId").GetString() == id).GetProperty("packageLocked").GetBoolean();
        var request = new StartMockExam(Guid.NewGuid(), id, id);
        Assert.True(await IsLocked(f.Owner.Id));
        Assert.Equal("exam_payment_required", (await Assert.ThrowsAsync<CentException>(() =>
            service.Start(f.Owner.Id, request, default))).Code);

        var cart = new CartSelection[] { new(package.Id, 1, true) };
        var staleQuote = await f.Commerce.QuoteCart(f.Owner.Id, cart, default);
        var quote = await f.Commerce.QuoteCart(f.Owner.Id, cart, default);
        Assert.Equal(free ? 0 : 1000, quote.SubtotalRial);
        Assert.Equal(free ? 0 : 100, quote.DiscountRial);
        Assert.Equal(free ? 0 : 900, quote.PayableRial);
        Assert.Equal(includesCourse ? 1 : 0, quote.Lines.Length);
        Assert.Equal(id, Assert.Single(Assert.Single(quote.Items!).ExamVersionIds!));
        package.ExamVersionIdsJson = null;
        await f.Db.SaveChangesAsync();
        Assert.Equal("cart_changed", (await Assert.ThrowsAsync<CentException>(() =>
            f.Commerce.Checkout(f.Owner.Id, quote.Id, Guid.NewGuid(), false, f.Owner.Email, default))).Code);
        package.ExamVersionIdsJson = JsonSerializer.Serialize(new[] { id });
        var discount = new CentDiscountCode { Code = "ABCDEF0123456789", Value = 100, UserLimit = 1 };
        f.Db.Add(discount);
        await f.Db.SaveChangesAsync();

        quote = await f.Commerce.QuoteCart(f.Owner.Id, cart, default);
        if (!free) quote = await f.Commerce.ApplyDiscount(f.Owner.Id, quote.Id, discount.Code, default);
        Assert.Equal(free ? 0 : 800, quote.PayableRial);
        var checkoutRequest = Guid.NewGuid();
        var checkout = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, checkoutRequest, false, f.Owner.Email, default));
        var order = await f.Db.Orders.AsNoTracking().SingleAsync(o => o.Id == checkout.GetProperty("id").GetGuid());
        Assert.Equal(free ? 0 : 800, order.AmountRial);
        Assert.Equal(includesCourse, order.ProductId.HasValue);
        Assert.Equal(!free, await IsLocked(f.Owner.Id));
        if (free) {
            Assert.Equal("PAID", order.Status);
            Assert.Equal("NO_PAYMENT", order.Provider);
            var repeated = AsJson(await f.Commerce.Checkout(f.Owner.Id, quote.Id, checkoutRequest, false, f.Owner.Email, default));
            Assert.Equal(order.Id, repeated.GetProperty("id").GetGuid());
        } else {
            Assert.Empty(await f.Db.Set<CentPackageExamAttempt>().ToListAsync());
        }
        package.Active = false;
        package.ExamVersionIdsJson = null;
        await f.Db.SaveChangesAsync();
        if (!free) await f.Pay(order);
        var credit = await f.Db.Set<CentPackageExamAttempt>().SingleAsync();
        Assert.Equal(id, credit.ExamVersionId);
        Assert.NotNull(credit.ExpiresAtUtc);
        Assert.Equal(includesCourse, await access.HasSubject(f.Owner.Id, "math", default));
        Assert.False(await IsLocked(f.Owner.Id));
        if (!includesCourse) {
            var bundle = await f.Db.Set<CentRecommendedBundle>().SingleAsync(b => b.Id == package.Id);
            bundle.Active = true;
            bundle.ExamVersionIdsJson = JsonSerializer.Serialize(new[] { id });
            await f.Db.SaveChangesAsync();
            Assert.Equal("already_owned", (await Assert.ThrowsAsync<CentException>(() =>
                f.Commerce.QuoteCart(f.Owner.Id, cart, default))).Code);
            Assert.Equal("already_owned", (await Assert.ThrowsAsync<CentException>(() =>
                f.Commerce.Checkout(f.Owner.Id, staleQuote.Id, Guid.NewGuid(), false, f.Owner.Email, default))).Code);
            var expiry = credit.ExpiresAtUtc;
            credit.ExpiresAtUtc = DateTime.UtcNow.AddSeconds(-1);
            await f.Db.SaveChangesAsync();
            await f.Commerce.QuoteCart(f.Owner.Id, cart, default);
            credit.ExpiresAtUtc = expiry;
            await f.Db.SaveChangesAsync();
        }
        var started = await service.Start(f.Owner.Id, request, default);
        Assert.True(started.Created);
        Assert.False((await service.Start(f.Owner.Id, request, default)).Created);
        Assert.False(await IsLocked(f.Owner.Id));
        var next = request with { RequestId = Guid.NewGuid() };
        Assert.Equal("exam_attempt_active", (await Assert.ThrowsAsync<CentException>(() =>
            service.Start(f.Owner.Id, next, default))).Code);
        var attemptId = AsJson(started.State).GetProperty("attemptId").GetGuid();
        clock.Now = clock.Now.AddHours(1);
        Assert.True(AsJson(await service.Result(f.Owner.Id, attemptId, default)).GetProperty("canReview").GetBoolean());
        var retake = next with { RetakeOf = attemptId };
        var restarted = await service.Start(f.Owner.Id, retake, default);
        Assert.True(restarted.Created);
        Assert.False((await service.Start(f.Owner.Id, retake, default)).Created);
        var retakeId = AsJson(restarted.State).GetProperty("attemptId").GetGuid();
        Assert.NotEqual(attemptId, retakeId);
        clock.Now = new DateTimeOffset(credit.ExpiresAtUtc!.Value, TimeSpan.Zero).AddDays(1);
        Assert.True(await IsLocked(f.Owner.Id));
        Assert.True(AsJson(await service.Result(f.Owner.Id, retakeId, default)).GetProperty("canReview").GetBoolean());
        Assert.Equal("exam_payment_required", (await Assert.ThrowsAsync<CentException>(() =>
            service.Start(f.Owner.Id, retake with { RequestId = Guid.NewGuid(), RetakeOf = retakeId }, default))).Code);
        Assert.True(AsJson(await service.Result(f.Owner.Id, attemptId, default)).GetProperty("canReview").GetBoolean());
        Assert.Single(AsJson(await service.Review(f.Owner.Id, attemptId, default)).GetProperty("questions").EnumerateArray());
    }

    [Fact]
    public async Task Existing_unsettled_orders_without_duration_still_grant_twelve_months()
    {
        await using var f = await Fixture.Create();
        var order = await f.Order(["math"]);
        var snapshot = await f.Db.Set<CentSubjectOrder>().SingleAsync();
        snapshot.PayloadJson = snapshot.PayloadJson
            .Replace(CentSubjectPricing.CartVersion, CentSubjectPricing.Version, StringComparison.Ordinal)
            .Replace(CentSubjectPricing.CartTermPolicy, CentSubjectPricing.TermPolicy, StringComparison.Ordinal)
            .Replace(",\"months\":12", "", StringComparison.Ordinal);
        await f.Db.SaveChangesAsync();
        await f.Pay(order);
        var grant = await f.Db.Set<CentSubjectAccess>().SingleAsync();
        Assert.Equal(grant.StartsAt.AddMonths(12), grant.ExpiresAt);
    }

    [Fact]
    public async Task Pending_subject_orders_prevent_accidental_double_charge_and_uncertain_authorities_do_not_retry()
    {
        await using var f = await Fixture.Create(); var first = await f.Order(["reading"]);
        var q = await f.Commerce.Quote(f.Owner.Id, ["reading"], default);
        Assert.Equal("pending_subject_order", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Checkout(f.Owner.Id, q.Id, Guid.NewGuid(), false, f.Owner.Email, default))).Code);
        await f.Db.Orders.Where(o => o.Id == first.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.Authority, (string?)null));
        await f.Db.Set<CentSubjectOrder>().Where(s => s.OrderId == first.Id).ExecuteUpdateAsync(s => s.SetProperty(o => o.InitiationState, "REQUESTING"));
        f.Db.ChangeTracker.Clear();
        Assert.Equal("initiation_uncertain", (await Assert.ThrowsAsync<CentException>(() => f.Commerce.Initiate(f.Owner.Id, first.Id, f.Owner.Email, default))).Code);
    }
    [Fact]
    public async Task Corrupt_line_rolls_back_paid_status_and_all_grants()
    {
        await using var f = await Fixture.Create(); var o = await f.Order(["reading", "math"]);
        var line = await f.Db.Set<CentSubjectOrderLine>().FirstAsync(); f.Db.Remove(line); await f.Db.SaveChangesAsync();
        await f.Db.Set<CentSubjectOrder>().Where(s => s.OrderId == o.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.DevelopmentOutcome, "success"));
        Assert.Equal("order_integrity_error", (await Assert.ThrowsAsync<CentException>(() => f.Payments.Confirm(o.Id, default))).Code);
        f.Db.ChangeTracker.Clear(); Assert.Empty(await f.Db.Entitlements.ToListAsync()); Assert.Empty(await f.Db.Set<CentSubjectAccess>().ToListAsync());
        Assert.Equal("PENDING", (await f.Db.Orders.SingleAsync()).Status);
    }
    [Fact]
    public async Task New_Practice_denies_unowned_subject_and_placement_requires_a_published_exam()
    {
        await using var f = await Fixture.Create(); var p = new CentPractice(f.Db, new CentAccess(f.Db));
        Assert.Equal("access_required", (await Assert.ThrowsAsync<CentException>(() => p.Start(f.Owner.Id, "practice", Guid.NewGuid(), default, "reading", null, "passage-v1"))).Code);
        Assert.Equal("exam_not_ready", (await Assert.ThrowsAsync<CentException>(() =>
            p.Start(f.Owner.Id, "diagnostic", Guid.NewGuid(), default, "math"))).Code);
        var order = await f.Order(["reading"]); await f.Pay(order);
        Assert.NotNull(await p.Start(f.Owner.Id, "practice", Guid.NewGuid(), default, "reading", null, "passage-v1"));
    }
    [Fact]
    public async Task Mock_admission_requires_configured_all_subject_policy_and_preserves_started_attempts()
    {
        await using var f = await Fixture.Create(); var order = await f.Order(CurriculumIdentity.Courses.Select(c => c.Code).ToArray()); await f.Pay(order);
        var access = new CentAccess(f.Db);
        await Assert.ThrowsAsync<CentException>(() => new ExistingCentMockAdmission(access).AuthorizeStart(f.Owner.Id, CentExamBlueprints.Current, default));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Cent:Commerce:MockAdmissionPolicy"] = "all-subjects-v1" }).Build();
        var admission = new ExistingCentMockAdmission(access, config);
        Assert.Equal("all-subjects-at-start-v1", await admission.AuthorizeStart(f.Owner.Id, CentExamBlueprints.Current, default));
        await f.Db.Set<CentSubjectAccess>().Where(a => a.SubjectId == "reading").ExecuteUpdateAsync(s => s.SetProperty(a => a.RevokedAt, DateTimeOffset.UtcNow));
        await Assert.ThrowsAsync<CentException>(() => admission.AuthorizeStart(f.Owner.Id, CentExamBlueprints.Current, default));
        await admission.AuthorizeReview(f.Owner.Id, Guid.NewGuid(), default);
    }
}
