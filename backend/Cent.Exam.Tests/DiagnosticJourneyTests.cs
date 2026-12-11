using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Cent.Module;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Cent.Exam.Tests;

public sealed partial class AdminApiTests
{
    [Fact]
    public async Task Diagnostic_journey_is_anonymous_until_claim_and_reuses_the_existing_account()
    {
        await using var f = await Host.Create(examsEnabled: true);
        var q = new CentQuestion { Subject = "math", Kind = "diagnostic", Text = "Frozen diagnostic", OptionsJson = """["A","B","C"]""",
            CorrectAnswer = 1, Explanation = "Server-only key", Active = true };
        await f.WithDb(async db => { db.AddRange(new CentCourse { Code = "math", Title = "Math", Active = true }, q); await db.SaveChangesAsync(); });
        f.As("ExamManager");
        const string drafts = "/api/cent/v1/admin/assessment-drafts";
        (await f.Client.PutAsJsonAsync("/api/cent/v1/admin/assessment-templates/diagnostic", new {
            kind = "diagnostic", revision = 0, sections = new[] { new { subjectId = "math", questionCount = 1, durationMinutes = 10 } }
        })).EnsureSuccessStatusCode();
        var draft = await Json(await f.Client.PostAsJsonAsync(drafts, new {
            requestId = Guid.NewGuid(), label = "Guest diagnostic", kind = "diagnostic", templateRevision = 1,
            sections = new[] { new { subjectId = "math", questionIds = new[] { q.Id } } }
        }));
        var version = draft.GetProperty("id").GetString();
        // The additive free journey is independent of the existing paid route.
        (await f.Client.PostAsJsonAsync($"{drafts}/{version}/publish", new { revision = 1, priceRial = 100000, subscriptionOnly = false })).EnsureSuccessStatusCode();
        f.As(null);
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Token", new string('a', 64));
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Device", new string('b', 64));
        const string path = "/api/cent/v1/diagnostic-journey";
        var config = await Json(await f.Client.GetAsync(path + "/configuration"));
        Assert.Equal(version, config.GetProperty("exam").GetProperty("id").GetString());
        var input = new { versionId = version, courses = new[] { "math" } };
        var started = await Json(await f.Client.PostAsJsonAsync(path + "/start", input));
        var id = started.GetProperty("id").GetGuid();
        Assert.DoesNotContain("correctAnswer", started.GetRawText()); Assert.DoesNotContain("explanation", started.GetRawText());
        Assert.Equal(id, (await Json(await f.Client.PostAsJsonAsync(path + "/start", input))).GetProperty("id").GetGuid());
        await f.WithDb(async db => {
            Assert.Equal(f.Accounts.Count, await db.Users.CountAsync()); Assert.Empty(await db.Attempts.ToArrayAsync());
            q = await db.Questions.SingleAsync(x => x.Id == q.Id); q.CorrectAnswer = 0; await db.SaveChangesAsync();
        });
        var bad = await f.Client.PostAsJsonAsync(path + "/submit", new { answers = new Dictionary<Guid, int?> { [Guid.NewGuid()] = 1 } });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        var answers = new { answers = new Dictionary<Guid, int?> { [q.Id] = 1 } };
        (await f.Client.PostAsJsonAsync(path + "/answers", answers)).EnsureSuccessStatusCode();
        var resumed = await Json(await f.Client.GetAsync(path + "/attempt"));
        Assert.Equal(1, resumed.GetProperty("answers").GetProperty(q.Id.ToString()).GetInt32());
        (await f.Client.PostAsJsonAsync(path + "/submit", answers)).EnsureSuccessStatusCode();
        (await f.Client.PostAsJsonAsync(path + "/submit", new { answers = new Dictionary<Guid, int?>() })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Unauthorized, (await f.Client.PostAsJsonAsync(path + "/claim", new { })).StatusCode);
        f.As("STUDENT");
        Assert.True((await Json(await f.Client.GetAsync(path + "/eligibility"))).GetProperty("firstAttempt").GetBoolean());
        var claimed = await Json(await f.Client.PostAsJsonAsync(path + "/claim", new { }));
        Assert.False(claimed.GetProperty("returningStudent").GetBoolean());
        Assert.Equal(id, claimed.GetProperty("attemptId").GetGuid());
        Assert.Equal(id, (await Json(await f.Client.PostAsJsonAsync(path + "/claim", new { }))).GetProperty("attemptId").GetGuid());
        Assert.False((await Json(await f.Client.GetAsync(path + "/eligibility"))).GetProperty("firstAttempt").GetBoolean());
        f.Client.DefaultRequestHeaders.Remove("X-Diagnostic-Token");
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Token", new string('d', 64));
        var repeat = await f.Client.PostAsJsonAsync(path + "/start", input);
        Assert.Equal(HttpStatusCode.Conflict, repeat.StatusCode);
        Assert.Contains("diagnostic_returning_student", await repeat.Content.ReadAsStringAsync());
        f.Client.DefaultRequestHeaders.Remove("X-Diagnostic-Token");
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Token", new string('a', 64));
        var result = await Json(await f.Client.GetAsync($"/api/cent/v1/attempts/{id}"));
        Assert.Equal(100, result.GetProperty("result").GetProperty("percentage").GetInt32());
        await f.WithDb(async db => { Assert.Equal(f.Accounts.Count, await db.Users.CountAsync()); Assert.Single(await db.Attempts.ToArrayAsync()); Assert.Equal(f.Accounts["STUDENT"].Id, (await db.Attempts.SingleAsync()).UserId); });
        f.As("SuperAdmin");
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(path + "/claim", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await f.Client.GetAsync($"/api/cent/v1/attempts/{id}")).StatusCode);
        f.As("STUDENT");
        (await f.Client.PostAsJsonAsync(path + "/profile", new { password = "A safe password", name = "Student Name" })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(path + "/profile", new { password = "Do not replace", name = "Changed" })).StatusCode);
        await f.WithDb(async db => Assert.Equal("Student Name", (await db.Users.SingleAsync(u => u.Id == f.Accounts["STUDENT"].Id)).Name));
    }

    [Fact]
    public async Task Journey_page_counts_only_include_published_documents_and_trainings()
    {
        await using var f = await Host.Create();
        await f.WithDb(async db => {
            var live = new CentTraining { Title = "Live", Published = true };
            var hidden = new CentTraining { Title = "Hidden", Published = false };
            db.AddRange(live, hidden, new CentCourse { Code = "math", Title = "Math", TrainingId = live.Id, Active = true },
                new CentCourse { Code = "physics", Title = "Physics", TrainingId = hidden.Id, Active = true },
                new CentDocument { TrainingId = live.Id, PageCount = 54, Published = true }, new CentDocument { TrainingId = live.Id, PageCount = 36, Published = true },
                new CentDocument { TrainingId = live.Id, PageCount = 200, Published = false }, new CentDocument { TrainingId = hidden.Id, PageCount = 100, Published = true });
            await db.SaveChangesAsync();
        });
        var pages = await Json(await f.Client.GetAsync("/api/cent/v1/diagnostic-journey/pages"));
        Assert.Equal(90, pages.EnumerateArray().Single(p => p.GetProperty("code").GetString() == "math").GetProperty("pages").GetInt32());
        Assert.Equal(0, pages.EnumerateArray().Single(p => p.GetProperty("code").GetString() == "physics").GetProperty("pages").GetInt32());
    }

    [Fact]
    public async Task Journey_SMS_limits_phone_and_device_to_three_and_existing_identity_is_preserved()
    {
        await using var f = await Host.Create();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
            ["Cent:Sms:Enabled"] = "true", ["Cent:Sms:VerifierKey"] = Convert.ToBase64String(new byte[32])
        }).Build();
        var clock = new JourneyClock(); var sender = new JourneySender();
        async Task<CentSmsRequested> Send(string phone, string device) {
            CentSmsRequested? result = null;
            await f.WithDb(async db => result = await new CentSmsAuth(db, config, sender, clock).Request(phone, "local", null, default, journeyDevice: device));
            return result!;
        }
        for (var i = 0; i < 3; i++) { await Send("09123456789", "device-a"); clock.Now = clock.Now.AddSeconds(61); }
        Assert.Equal(429, (await Assert.ThrowsAsync<CentException>(() => Send("09123456789", "device-b"))).Status);
        Assert.Equal(429, (await Assert.ThrowsAsync<CentException>(() => Send("09123456780", "device-a"))).Status);
        Assert.Equal(3, sender.Calls);
        await f.WithDb(async db => {
            var u = await db.Users.SingleAsync(u => u.Id == f.Accounts["STUDENT"].Id);
            u.Phone = "+989123456780"; u.PhoneVerifiedAt = clock.Now;
            u.PasswordHash = new Microsoft.AspNetCore.Identity.PasswordHasher<CentUser>().HashPassword(u, "Existing password");
            await db.SaveChangesAsync();
        });
        var challenge = await Send("09123456780", "device-c");
        await f.WithDb(async db => {
            var auth = new CentSmsAuth(db, config, sender, clock);
            var result = JsonSerializer.SerializeToElement(await auth.Verify(new(challenge.ChallengeId, sender.Code), null, default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(f.Accounts["STUDENT"].Id, result.GetProperty("user").GetProperty("id").GetGuid());
            Assert.Equal(f.Accounts.Count, await db.Users.CountAsync());
            var login = JsonSerializer.SerializeToElement(await auth.SignInWithPassword(new("09123456780", "Existing password"), "local", default), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal(f.Accounts["STUDENT"].Id, login.GetProperty("user").GetProperty("id").GetGuid());
        });
    }
    private sealed class JourneyClock : CentSmsClock { public DateTimeOffset Now = DateTimeOffset.UtcNow; public override DateTimeOffset GetUtcNow() => Now; }
    [Fact]
    public async Task Journey_returning_account_keeps_new_anonymous_result_and_is_identified_for_existing_results_flow()
    {
        await using var f = await Host.Create();
        var token = new string('e', 64);
        var guest = new CentDiagnosticGuest { TokenHash = CentModule.Hash(token), VersionId = "test", CoursesJson = "[]", QuestionsJson = "[]", AnswersJson = "{}",
            CreatedAt = DateTimeOffset.UtcNow, Deadline = DateTimeOffset.UtcNow.AddMinutes(10), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1), SubmittedAt = DateTimeOffset.UtcNow };
        await f.WithDb(async db => {
            db.AddRange(guest, new CentAttempt { RequestId = Guid.NewGuid(), UserId = f.Accounts["STUDENT"].Id, Kind = "practice", CreatedAt = DateTimeOffset.UtcNow, SubmittedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        f.As("STUDENT");
        const string path = "/api/cent/v1/diagnostic-journey";
        Assert.True((await Json(await f.Client.GetAsync(path + "/eligibility"))).GetProperty("firstAttempt").GetBoolean());
        await f.WithDb(async db => {
            db.Add(new CentAttempt { RequestId = Guid.NewGuid(), UserId = f.Accounts["STUDENT"].Id, Kind = "diagnostic", CreatedAt = DateTimeOffset.UtcNow, SubmittedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
        });
        Assert.False((await Json(await f.Client.GetAsync(path + "/eligibility"))).GetProperty("firstAttempt").GetBoolean());
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Token", token);
        var claimed = await Json(await f.Client.PostAsJsonAsync(path + "/claim", new { }));
        Assert.True(claimed.GetProperty("returningStudent").GetBoolean());
        Assert.Equal(guest.Id, claimed.GetProperty("attemptId").GetGuid());
        await f.WithDb(async db => Assert.Equal(2, await db.Attempts.CountAsync(a => a.UserId == f.Accounts["STUDENT"].Id && a.Kind == "diagnostic")));
    }
    [Fact]
    public async Task Expired_journey_uses_saved_answers_and_ignores_late_changes()
    {
        await using var f = await Host.Create();
        var q = new CentQuestion { Subject = "math", Text = "Timed question", OptionsJson = """["A","B"]""", CorrectAnswer = 1, Active = true };
        var token = new string('c', 64);
        var snapshot = new QuestionSnapshot(q.Id, "math", "Topic", "easy", q.Text, ["A", "B"], 1, "Frozen solution");
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var guest = new CentDiagnosticGuest { TokenHash = CentModule.Hash(token), VersionId = "test", CoursesJson = """["math"]""",
            QuestionsJson = JsonSerializer.Serialize(new[] { snapshot }, json), AnswersJson = JsonSerializer.Serialize(new Dictionary<Guid, int?> { [q.Id] = 1 }),
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-11), Deadline = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresAt = DateTimeOffset.UtcNow.AddDays(1) };
        await f.WithDb(async db => { db.AddRange(q, guest); await db.SaveChangesAsync(); });
        f.Client.DefaultRequestHeaders.Add("X-Diagnostic-Token", token);
        const string path = "/api/cent/v1/diagnostic-journey";
        var changed = new { answers = new Dictionary<Guid, int?> { [q.Id] = 0 } };
        Assert.Equal(HttpStatusCode.Conflict, (await f.Client.PostAsJsonAsync(path + "/answers", changed)).StatusCode);
        (await f.Client.PostAsJsonAsync(path + "/submit", changed)).EnsureSuccessStatusCode();
        f.As("STUDENT");
        (await f.Client.PostAsJsonAsync(path + "/claim", new { })).EnsureSuccessStatusCode();
        var result = await Json(await f.Client.GetAsync($"/api/cent/v1/attempts/{guest.Id}"));
        Assert.Equal(100, result.GetProperty("result").GetProperty("percentage").GetInt32());
    }
    private sealed class JourneySender : ICentSmsSender {
        public int Calls; public string Code = "";
        public Task Send(string phone, string code, CentSmsPurpose purpose, CancellationToken ct) { Calls++; Code = code; return Task.CompletedTask; }
    }
}
