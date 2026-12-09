using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Cent.Module;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Cent.Tests;

public sealed class CentApiTests
{
    [Fact]
    public async Task Disabled_module_exposes_no_Cent_routes_in_isolated_host()
    {
        using var factory = new CentFactory(enabled: false);
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/cent/v1/status")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Accounts_are_separate_and_students_cannot_assign_admin_or_access_admin_routes()
    {
        using var factory = new CentFactory();
        using var client = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cent/v1/admin/trainings")).StatusCode);
        var response = await TestAccounts.Create(factory, "student@example.com");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var auth = await Json(response);
        Assert.Equal("STUDENT", auth.GetProperty("user").GetProperty("role").GetString());
        client.DefaultRequestHeaders.Authorization = new("Bearer", auth.GetProperty("token").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/cent/v1/admin/trainings")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/cent/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync("/api/cent/v1/auth/logout", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cent/v1/me")).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
        Assert.DoesNotContain("long-test-password", (await db.Users.SingleAsync()).PasswordHash);
        Assert.NotEqual(auth.GetProperty("token").GetString(), (await db.Sessions.SingleAsync()).TokenHash);
    }

    [Fact]
    public async Task Verified_purchase_is_permanent_idempotent_and_owner_scoped()
    {
        using var factory = new CentFactory();
        using var student = await Register(factory, "buyer@example.com");
        using var other = await Register(factory, "other@example.com");
        var content = await SeedContent(factory);
        Assert.Equal(HttpStatusCode.Forbidden, (await student.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1")).StatusCode);
        var request = Guid.NewGuid();
        var quote = await CourseQuote(student);
        var purchase = await Json(await student.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = quote, requestId = request, amountRial = 1, userId = Guid.NewGuid() }));
        var orderId = purchase.GetProperty("id").GetGuid();
        await Json(await student.PostAsJsonAsync($"/api/cent/v1/development/payments/{orderId}", new { outcome = "success" }));
        var retry = await Json(await student.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = quote, requestId = request }));
        Assert.Equal(orderId, retry.GetProperty("id").GetGuid());
        Assert.Equal(HttpStatusCode.OK, (await student.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/cent/v1/me/orders/{orderId}/verify", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await student.PostAsJsonAsync($"/api/cent/v1/me/orders/{orderId}/verify", new { })).StatusCode);
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
        Assert.Equal(250000, (await db.Orders.SingleAsync()).AmountRial);
        Assert.Single(await db.Entitlements.ToListAsync()); Assert.Null((await db.Entitlements.SingleAsync()).ExpiresAt);
        var page = await student.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1");
        Assert.Equal("image/webp", page.Content.Headers.ContentType!.MediaType);
        Assert.True(page.Headers.CacheControl!.NoStore); Assert.Equal("nosniff", page.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal(HttpStatusCode.NotFound, (await student.GetAsync($"/api/cent/v1/documents/{content.DocId}/original.pdf")).StatusCode);
    }

    [Fact]
    public async Task Existing_subscription_access_expires_without_removing_private_notes()
    {
        using var factory = new CentFactory();
        using var client = await Register(factory, "subscriber@example.com");
        using var stranger = await Register(factory, "stranger@example.com");
        var content = await SeedContent(factory);
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == "subscriber@example.com");
            var product = new CentProduct { Title = "Monthly", Kind = "SUBSCRIPTION", PriceRial = 100000, DurationDays = 30 };
            var order = new CentOrder { UserId = user.Id, ProductId = product.Id, RequestId = Guid.NewGuid(),
                Title = product.Title, Kind = product.Kind, DurationDays = 30, AmountRial = product.PriceRial, Status = "PAID" };
            db.AddRange(product, order, new CentEntitlement { UserId = user.Id, OrderId = order.Id, Kind = "SUBSCRIPTION",
                StartsAt = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresAt = DateTimeOffset.UtcNow.AddDays(30) });
            await db.SaveChangesAsync();
        }
        var noteId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/cent/v1/notes/{noteId}", new { documentId = content.DocId, page = 1, anchorY = 0.3, body = "My private study note", revision = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/cent/v1/notes/{noteId}", new { documentId = content.DocId, page = 1, anchorY = 0.3, body = "stale edit", revision = 0 })).StatusCode);
        Assert.Empty((await Json(await stranger.GetAsync("/api/cent/v1/me/notes"))).EnumerateArray());
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            var entitlements = await db.Entitlements.OrderBy(e => e.StartsAt).ToListAsync();
            foreach (var grant in entitlements) { grant.StartsAt = DateTimeOffset.UtcNow.AddDays(-60); grant.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(-1); }
            await db.SaveChangesAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1")).StatusCode);
        var notes = await Json(await client.GetAsync("/api/cent/v1/me/notes"));
        Assert.Equal("My private study note", notes[0].GetProperty("body").GetString());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"/api/cent/v1/notes/{noteId}", new { documentId = content.DocId, page = 1, anchorY = 0.3, body = "updated", revision = 1 })).StatusCode);
    }

    [Fact]
    public async Task Notes_cannot_be_read_modified_or_deleted_by_another_account()
    {
        using var factory = new CentFactory(); using var first = await Register(factory, "first@example.com"); using var second = await Register(factory, "second@example.com");
        var content = await SeedContent(factory);
        foreach (var client in new[] { first, second }) {
            var purchase = await Json(await client.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = await CourseQuote(client), requestId = Guid.NewGuid() }));
            var orderId = purchase.GetProperty("id").GetGuid();
            await Json(await client.PostAsJsonAsync($"/api/cent/v1/development/payments/{orderId}", new { outcome = "success" }));
        }
        var id = Guid.NewGuid();
        var input = new { documentId = content.DocId, page = 1, anchorY = 0.2, body = "only mine", revision = 0 };
        Assert.Equal(HttpStatusCode.OK, (await first.PutAsJsonAsync($"/api/cent/v1/notes/{id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await second.PutAsJsonAsync($"/api/cent/v1/notes/{id}", input)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await second.DeleteAsync($"/api/cent/v1/notes/{id}?revision=1")).StatusCode);
        Assert.Equal("only mine", (await Json(await first.GetAsync("/api/cent/v1/me/notes")))[0].GetProperty("body").GetString());
    }

    [Fact]
    public async Task Answers_are_hidden_until_submission_and_snapshot_controls_scoring()
    {
        using var factory = new CentFactory(); using var client = await Register(factory, "exam@example.com");
        Guid questionId;
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            db.Courses.Add(new CentCourse { Code = "math", Title = "Mathematics" });
            var q = new CentQuestion { Subject = "math", Topic = "Algebra", Text = "2 + 2?", OptionsJson = "[\"3\",\"4\"]", CorrectAnswer = 1, Explanation = "Four", Active = true };
            db.Questions.Add(q); await db.SaveChangesAsync(); questionId = q.Id;
        }
        var started = await client.PostAsJsonAsync("/api/cent/v1/attempts/", new { kind = "diagnostic", requestId = Guid.NewGuid() });
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        var text = await started.Content.ReadAsStringAsync(); Assert.DoesNotContain("correctAnswer", text); Assert.DoesNotContain("explanation", text);
        var id = JsonDocument.Parse(text).RootElement.GetProperty("id").GetGuid();
        using (var scope = factory.Services.CreateScope()) { var db = scope.ServiceProvider.GetRequiredService<CentDbContext>(); (await db.Questions.SingleAsync()).CorrectAnswer = 0; await db.SaveChangesAsync(); }
        var invalid = await client.PostAsJsonAsync($"/api/cent/v1/attempts/{id}/submit", new { answers = new Dictionary<Guid, int?> { [Guid.NewGuid()] = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var result = await Json(await client.PostAsJsonAsync($"/api/cent/v1/attempts/{id}/submit", new { answers = new Dictionary<Guid, int?> { [questionId] = 1 }, percentage = 0 }));
        Assert.Equal(100, result.GetProperty("result").GetProperty("percentage").GetInt32());
        var repeat = await Json(await client.PostAsJsonAsync($"/api/cent/v1/attempts/{id}/submit", new { answers = new Dictionary<Guid, int?> { [questionId] = 0 } }));
        Assert.Equal(100, repeat.GetProperty("result").GetProperty("percentage").GetInt32());
    }

    [Fact]
    public async Task Production_checkout_grants_access_without_payment_when_no_gateway_is_configured()
    {
        using var factory = new CentFactory(production: true); using var client = await Register(factory, "production@example.com");
        var content = await SeedContent(factory);
        var status = await Json(await client.GetAsync("/api/cent/v1/status"));
        Assert.Equal("NO_PAYMENT", status.GetProperty("payments").GetString());
        var response = await Json(await client.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = await CourseQuote(client), requestId = Guid.NewGuid() }));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/cent/v1/documents/{content.DocId}/pages/1")).StatusCode);
        Assert.Equal("NO_PAYMENT", response.GetProperty("provider").GetString());
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
        var order = Assert.Single(await db.Orders.ToListAsync());
        Assert.Equal("NO_PAYMENT", order.Provider);
        Assert.Null(order.PaidAt);
        Assert.Null(order.Reference);
        Assert.Null(order.Authority);
        Assert.Single(await db.Entitlements.ToListAsync());
    }

    [Fact]
    public async Task Administrator_upload_requires_all_pages_and_published_pages_are_immutable()
    {
        using var factory = new CentFactory(); using var client = await Register(factory, "admin@example.invalid");
        // Isolated identity fixture only; exercise the operator-bound bootstrap
        // with an existing authenticated account rather than creating an admin.
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            var user = await db.Users.SingleAsync(u => u.Email == "admin@example.invalid");
            user.GoogleSubject = "TEST-VERIFIED-IDENTITY:" + Guid.NewGuid();
            await db.SaveChangesAsync();
            factory.Services.GetRequiredService<IConfiguration>()["Cent:BootstrapUserId"] = user.Id.ToString();
        }
        client.DefaultRequestHeaders.Add("X-Cent-Bootstrap", "cent-test-bootstrap-token-with-32-characters");
        var bootstrap = await Json(await client.PostAsJsonAsync("/api/cent/v1/auth/bootstrap", new { }));
        Assert.Equal("SuperAdmin", bootstrap.GetProperty("role").GetString());
        Assert.False(bootstrap.TryGetProperty("token", out _));
        client.DefaultRequestHeaders.Remove("X-Cent-Bootstrap");
        var trainingId = Guid.NewGuid();
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync($"/api/cent/v1/admin/trainings/{trainingId}", new { title = "Algebra", description = "Training", includedInSubscription = true, published = true })).StatusCode);
        var document = await Json(await client.PostAsJsonAsync("/api/cent/v1/admin/documents", new { trainingId, title = "Lesson one", pageCount = 2, sortOrder = 0 }));
        var id = document.GetProperty("id").GetGuid();
        async Task<HttpResponseMessage> Upload(int number) {
            var body = new ByteArrayContent("RIFF0000WEBP0000000000"u8.ToArray());
            body.Headers.ContentType = new("image/webp");
            return await client.PutAsync($"/api/cent/v1/admin/documents/{id}/pages/{number}?width=100&height=100", body);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await Upload(1)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"/api/cent/v1/admin/documents/{id}/publish", new { sections = Array.Empty<object>() })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Upload(2)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/cent/v1/admin/documents/{id}/publish", new { sections = new[] { new { title = "Introduction", startPage = 1 } } })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await Upload(1)).StatusCode);
    }

    [Theory]
    [InlineData("original.html", "<!doctype html><html><body>First</body></html>")]
    [InlineData("original.pdf", "%PDF-1.7\nFirst\n%%EOF")]
    public async Task Original_upload_round_trips_in_sql_and_replaces_legacy_pages_transactionally(string filename, string source)
    {
        using var factory = new CentFactory(environmentVariables: new Dictionary<string, string?> {
            ["ASPNETCORE_TEMP"] = Path.Combine(typeof(CentFactory).Assembly.Location, "unwritable"),
            ["Cent__Reader__Protection__OriginalAccountPerMinute"] = "2"
        });
        using var admin = await Register(factory, "files-admin@example.invalid");
        using var buyer = await Register(factory, "files-buyer@example.invalid");
        var content = await SeedContent(factory);
        Guid trainingId;
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            trainingId = (await db.Documents.SingleAsync(x => x.Id == content.DocId)).TrainingId;
            (await db.Users.SingleAsync(u => u.Email == "files-admin@example.invalid")).Role = "SuperAdmin";
            db.Sections.Add(new CentSection { DocumentId = content.DocId, Title = "Existing bookmark", StartPage = 1 });
            await db.SaveChangesAsync();
        }
        var id = Guid.NewGuid();
        var first = System.Text.Encoding.UTF8.GetBytes(source + new string(' ', 96 * 1024));
        var second = System.Text.Encoding.UTF8.GetBytes(source.Replace("First", "Second"));
        async Task<HttpResponseMessage> Upload(byte[] bytes, Guid? replacement = null, object[]? sections = null)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new ByteArrayContent(bytes), "file", filename);
            form.Add(JsonContent.Create(new { trainingId, documentId = id, replaceDocumentId = replacement,
                title = "Original", sortOrder = 0, pageCount = 1, sections = sections ?? [] }), "lesson");
            return await admin.PostAsync("/api/cent/v1/admin/lesson-files", form);
        }
        Assert.Equal(id, (await Json(await Upload(first))).GetProperty("id").GetGuid());
        Assert.Equal(id, (await Json(await Upload(first))).GetProperty("id").GetGuid());
        Assert.Equal(id, (await Json(await Upload(second, id))).GetProperty("id").GetGuid());
        Assert.Equal(second, await admin.GetByteArrayAsync($"/api/cent/v1/admin/resources/{id}/download"));
        Assert.Equal(HttpStatusCode.Forbidden, (await buyer.PostAsync($"/api/cent/v1/documents/{id}/reader-content", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/cent/v1/admin/documents/{id}")).StatusCode);
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            Assert.False(await db.DocumentOriginals.AnyAsync(x => x.DocumentId == id));
        }
        var purchase = await Json(await buyer.PostAsJsonAsync("/api/cent/v1/subject-checkout", new { quoteId = await CourseQuote(buyer), requestId = Guid.NewGuid() }));
        var order = purchase.GetProperty("id").GetGuid();
        await Json(await buyer.PostAsJsonAsync($"/api/cent/v1/development/payments/{order}", new { outcome = "success" }));
        var legacyPage = $"/api/cent/v1/documents/{content.DocId}/pages/1";
        Assert.Equal("RIFF0000WEBPtest"u8.ToArray(), await buyer.GetByteArrayAsync(legacyPage));
        Assert.Equal(HttpStatusCode.BadRequest, (await Upload(first, content.DocId, [new { title = "Out of range", startPage = 2 }])).StatusCode);
        Assert.Equal("RIFF0000WEBPtest"u8.ToArray(), await buyer.GetByteArrayAsync(legacyPage));
        Assert.Equal(content.DocId, (await Json(await Upload(first, content.DocId))).GetProperty("id").GetGuid());
        var reader = $"/api/cent/v1/documents/{content.DocId}/reader-content";
        using var guest = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsync(reader, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await buyer.GetAsync($"/api/cent/v1/documents/{content.DocId}/original")).StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, (await buyer.GetAsync(reader)).StatusCode);
        using var original = await buyer.PostAsync(reader, null);
        Assert.Equal("application/json", original.Content.Headers.ContentType?.MediaType);
        Assert.Null(original.Content.Headers.ContentDisposition);
        Assert.True(original.Headers.CacheControl!.NoStore);
        var payload = await Json(original);
        Assert.Equal(first, payload.GetProperty("payload").GetBytesFromBase64());
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(first)), payload.GetProperty("revision").GetString());
        using var retry = await buyer.PostAsync(reader, null);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode);
        using var blocked = await buyer.PostAsync(reader, null);
        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.NotNull(blocked.Headers.RetryAfter);

        var preview = $"/api/cent/v1/admin/documents/{content.DocId}/preview/reader-content";
        Assert.Equal(HttpStatusCode.Forbidden, (await buyer.PostAsync(preview, null)).StatusCode);
        using var previewResponse = await admin.PostAsync(preview, null);
        Assert.Null(previewResponse.Content.Headers.ContentDisposition);
        Assert.Equal(first, (await Json(previewResponse)).GetProperty("payload").GetBytesFromBase64());
        Assert.Equal(HttpStatusCode.NotFound, (await buyer.GetAsync(legacyPage)).StatusCode);
        using var verify = factory.Services.CreateScope();
        var storage = verify.ServiceProvider.GetRequiredService<CentDbContext>();
        Assert.Equal(first, (await storage.DocumentOriginals.SingleAsync(x => x.DocumentId == content.DocId)).Bytes);
        Assert.Empty(await storage.Pages.Where(x => x.DocumentId == content.DocId).ToListAsync());
        Assert.Equal(trainingId, (await storage.Documents.SingleAsync(x => x.Id == content.DocId)).TrainingId);
        Assert.Equal("Existing bookmark", (await storage.Sections.SingleAsync(x => x.DocumentId == content.DocId)).Title);
    }

    [Fact]
    public async Task Admin_can_manage_a_course_sample_that_only_published_courses_serve_to_guests()
    {
        using var factory = new CentFactory();
        using var admin = await Register(factory, "sample-admin@example.invalid");
        using var guest = factory.CreateClient();
        using (var scope = factory.Services.CreateScope()) {
            var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
            (await db.Users.SingleAsync(u => u.Email == "sample-admin@example.invalid")).Role = "SuperAdmin";
            db.Courses.Add(new CentCourse { Code = "sample-math", Title = "Math", Active = true });
            await db.SaveChangesAsync();
        }

        var trainingPath = $"/api/cent/v1/admin/trainings/{Guid.NewGuid()}";
        const string downloadPath = "/api/cent/v1/courses/sample-math/sample";
        var training = new { title = "Math", description = "", includedInSubscription = false, published = true, courseCode = "sample-math" };
        var pdf = "%PDF-1.7\nMath sample\n%%EOF"u8.ToArray();
        var html = "<!doctype html><p>Updated math sample</p>"u8.ToArray();

        async Task<HttpResponseMessage> SaveSample(HttpClient client, byte[]? bytes, string name, bool publish)
        {
            using var form = new MultipartFormDataContent();
            form.Add(JsonContent.Create(training with { published = publish }), "training");
            if (bytes is null) form.Add(new StringContent("true"), "removeSample");
            else form.Add(new ByteArrayContent(bytes), "sample", name);
            return await client.PutAsync(trainingPath + "/with-sample", form);
        }
        async Task<JsonElement> PublicSampleName() =>
            (await Json(await guest.GetAsync("/api/cent/v1/curriculum"))).GetProperty("courses")[0].GetProperty("sampleFileName");

        Assert.Equal(HttpStatusCode.Unauthorized, (await SaveSample(guest, pdf, "math.pdf", true)).StatusCode);
        await Json(await SaveSample(admin, pdf, "math.pdf", false));
        Assert.Equal(JsonValueKind.Null, (await PublicSampleName()).ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync(downloadPath)).StatusCode);

        await Json(await admin.PutAsJsonAsync(trainingPath, training));
        Assert.Equal("math.pdf", (await PublicSampleName()).GetString());
        var adminCourses = await Json(await admin.GetAsync("/api/cent/v1/admin/training-library"));
        Assert.Equal("math.pdf", adminCourses.GetProperty("items")[0].GetProperty("sampleFileName").GetString());
        using (var download = await guest.GetAsync(downloadPath)) {
            download.EnsureSuccessStatusCode();
            Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
            Assert.Equal("math.pdf", download.Content.Headers.ContentDisposition.FileNameStar);
            Assert.Equal(pdf, await download.Content.ReadAsByteArrayAsync());
        }

        Assert.Equal(HttpStatusCode.BadRequest, (await SaveSample(admin, html, "bad.pdf", false)).StatusCode);
        Assert.Equal(pdf, await guest.GetByteArrayAsync(downloadPath));
        await Json(await SaveSample(admin, html, "math.html", true));
        Assert.Equal(html, await guest.GetByteArrayAsync(downloadPath));
        await Json(await SaveSample(admin, null, "", true));
        Assert.Equal(JsonValueKind.Null, (await PublicSampleName()).ValueKind);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync(downloadPath)).StatusCode);
    }

    [Fact]
    public async Task Cent_has_its_own_Cors_policy_and_authenticated_preflight_succeeds()
    {
        using var factory = new CentFactory(); using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Options, "/api/cent/v1/me");
        var policy = await factory.Services.GetRequiredService<Microsoft.AspNetCore.Cors.Infrastructure.ICorsPolicyProvider>()
            .GetPolicyAsync(new Microsoft.AspNetCore.Http.DefaultHttpContext(), "CentOrigins");
        Assert.Contains("https://cent.example", policy!.Origins);
        request.Headers.Add("Origin", "https://cent.example"); request.Headers.Add("Access-Control-Request-Method", "GET");
        request.Headers.Add("Access-Control-Request-Headers", "authorization,content-type");
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal("https://cent.example", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        using var untrusted = new HttpRequestMessage(HttpMethod.Options, "/api/cent/v1/me");
        untrusted.Headers.Add("Origin", "https://untrusted.example"); untrusted.Headers.Add("Access-Control-Request-Method", "GET");
        Assert.False((await client.SendAsync(untrusted)).Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public void All_Cent_tables_foreign_keys_and_migration_history_are_separate()
    {
        using var db = new CentDbContextFactory().CreateDbContext([]);
        Assert.All(db.Model.GetEntityTypes(), e => {
            Assert.StartsWith("cent_", e.GetTableName());
            Assert.All(e.GetForeignKeys(), fk => Assert.StartsWith("cent_", fk.PrincipalEntityType.GetTableName()));
        });
        var sql = db.Database.GenerateCreateScript();
        Assert.DoesNotContain("CREATE TABLE [Users]", sql);
        Assert.Contains("CREATE TABLE [cent_users]", sql);
    }

    private static async Task<HttpClient> Register(CentFactory factory, string email)
    {
        var client = factory.CreateClient();
        var response = await TestAccounts.Create(factory, email);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (await Json(response)).GetProperty("token").GetString());
        return client;
    }
    private static async Task<JsonElement> Json(HttpResponseMessage response)
    {
        Assert.True(response.IsSuccessStatusCode, $"{response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).Clone();
    }
    private static async Task<Guid> CourseQuote(HttpClient client) => (await Json(await client.PostAsJsonAsync("/api/cent/v1/cart-quotes",
        new { items = new[] { new { id = "algebra-training", months = 0, isPackage = false } } }))).GetProperty("id").GetGuid();

    private static async Task<(Guid DocId, Guid ProductId)> SeedContent(CentFactory factory)
    {
        using var scope = factory.Services.CreateScope(); var db = scope.ServiceProvider.GetRequiredService<CentDbContext>();
        var training = new CentTraining { Title = "Algebra", Published = true, IncludedInSubscription = true };
        var doc = new CentDocument { TrainingId = training.Id, Title = "Chapter one", Published = true, PageCount = 1 };
        var product = new CentProduct { Title = "Algebra purchase", Kind = "SUBJECT", TrainingId = training.Id, PriceRial = 250000, Active = true };
        db.AddRange(training, new CentCourse { Code = "algebra-training", Title = "Algebra", TrainingId = training.Id },
            doc, product, new CentSubjectOffer { SubjectId = "algebra-training", ProductId = product.Id, Available = true,
                PlansJson = """[{"months":0,"priceRial":250000}]""" },
            new CentDocumentPage { DocumentId = doc.Id, Number = 1, Width = 100, Height = 100, Image = "RIFF0000WEBPtest"u8.ToArray() });
        await db.SaveChangesAsync(); return (doc.Id, product.Id);
    }
}

public sealed class CentFactory : WebApplicationFactory<Program>
{
    private readonly bool enabled;
    private readonly bool production;
    private readonly Dictionary<string, string?> previous = new();
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    public CentFactory(bool enabled = true, bool production = false,
        IReadOnlyDictionary<string, string?>? environmentVariables = null)
    {
        this.enabled = enabled; this.production = production;
        // Minimal hosting reads these before WebApplicationFactory applies ConfigureAppConfiguration.
        var values = new Dictionary<string, string?> {
            ["Cent__Enabled"] = enabled.ToString(), ["Cent__Payments__AllowDevelopmentMock"] = "true",
            ["Cent__ClientBaseUrl"] = "https://cent.example", ["Cent__PublicApiBaseUrl"] = "https://api.example",
            ["Cent__AllowedOrigins__0"] = "https://cent.example",
            ["Cent__Payments__MerchantId"] = "", ["Cent__BootstrapToken"] = "cent-test-bootstrap-token-with-32-characters"
        };
        if (environmentVariables is not null)
            foreach (var pair in environmentVariables) values[pair.Key] = pair.Value;
        foreach (var pair in values) { previous[pair.Key] = Environment.GetEnvironmentVariable(pair.Key); Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(production ? "Production" : "Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?> {
            ["Cent:Enabled"] = enabled.ToString(), ["Cent:Payments:AllowDevelopmentMock"] = "true",
            ["Cent:ClientBaseUrl"] = "https://cent.example", ["Cent:PublicApiBaseUrl"] = "https://api.example",
            ["Cent:Payments:MerchantId"] = "", ["Cent:BootstrapToken"] = "cent-test-bootstrap-token-with-32-characters"
        }));
        builder.ConfigureTestServices(services => {
            services.AddDataProtection().UseEphemeralDataProtectionProvider();
            // Cent opaque sessions do not use the host's machine key ring. Do not start its warmup in tests.
            foreach (var descriptor in services.Where(d => d.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                d.ImplementationType?.FullName == "Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService").ToArray())
                services.Remove(descriptor);
            if (!enabled) return;
            connection.Open();
            services.RemoveAll<CentDbContext>(); services.RemoveAll<DbContextOptions<CentDbContext>>();
            services.AddScoped<CentDbContext>(_ => new SqliteCentContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options));
            using var provider = services.BuildServiceProvider(); using var scope = provider.CreateScope();
            scope.ServiceProvider.GetRequiredService<CentDbContext>().Database.EnsureCreated();
        });
    }
    protected override void Dispose(bool disposing) {
        base.Dispose(disposing);
        if (disposing) { connection.Dispose(); foreach (var pair in previous) Environment.SetEnvironmentVariable(pair.Key, pair.Value); }
    }
}
public sealed class SqliteCentContext(DbContextOptions<CentDbContext> options) : CentDbContext(options)
{
    protected override void OnModelCreating(ModelBuilder builder)
    {
        base.OnModelCreating(builder);
        var converter = new ValueConverter<DateTimeOffset, long>(x => x.UtcTicks, x => new DateTimeOffset(x, TimeSpan.Zero));
        foreach (var property in builder.Model.GetEntityTypes().SelectMany(e => e.GetProperties()))
            if ((Nullable.GetUnderlyingType(property.ClrType) ?? property.ClrType) == typeof(DateTimeOffset)) property.SetValueConverter(converter);
    }
}
