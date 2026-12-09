using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using Cent.Module;
using Cent.Module.Exams;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Cent.Exam.Tests;

public sealed class ExamApiTests
{
    private static async Task<(WebApplication App, HttpClient Client)> Host(ExamFixture f, CentDbContext? isolatedDatabase = null)
    {
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<ICentExamStore>(f.Store); builder.Services.AddSingleton<ICentMockAdmission>(f.Admission);
        builder.Services.AddScoped<CentExamService>();
        if (isolatedDatabase is not null) builder.Services.AddSingleton(isolatedDatabase);
        else builder.Services.AddDbContext<CentDbContext>(o => o.UseSqlServer("Server=offline.invalid;Database=NeverConnect;Integrated Security=true;TrustServerCertificate=true"));
        builder.Services.AddAuthentication(CentModule.Scheme).AddScheme<AuthenticationSchemeOptions, TestAuth>(CentModule.Scheme, _ => { });
        builder.Services.AddAuthorization(o => {
            o.AddPolicy("CentUser", p => p.RequireAuthenticatedUser());
            CentAdminSecurity.Policies(o);
        });
        var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization();
        var group = app.MapGroup("/api/cent/v1");
        group.AddEndpointFilter(async (c, next) => {
            c.HttpContext.Response.Headers.CacheControl = "private, no-store, max-age=0";
            try { return await next(c); }
            catch (CentException e) { return Results.Json(new { code = e.Code, message = e.Message }, statusCode: e.Status); }
        });
        group.MapCentExams();
        group.MapCentAdminConsole();
        await app.StartAsync(); return (app, app.GetTestClient());
    }
    [Fact]
    public async Task Imported_draft_cannot_publish_without_content_approval()
    {
        using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:"); await connection.OpenAsync();
        using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync(); await new CentCurriculumImporter(db).Import(includeReviewed: false);
        var f = new ExamFixture();
        db.Users.Add(new CentUser { Id = f.Owner, Email = "admin-fixture@example.invalid", NormalizedEmail = "ADMIN-FIXTURE@EXAMPLE.INVALID", Role = "ADMIN" }); await db.SaveChangesAsync();
        var draft = await db.ExamVersions.SingleAsync(v => v.Status == "DRAFT");
        var definition = draft.DefinitionJson;
        var (app, client) = await Host(f, db); await using var host = app; using var http = client;
        var path = $"/api/cent/v1/admin/exam-versions/{draft.Id}";
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, (await http.PostAsJsonAsync(path + "/publish", new { })).StatusCode);
        http.DefaultRequestHeaders.Add("X-Fixture-Role", "ADMIN");
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(path + "/publish", new { })).StatusCode);
        Assert.Equal("DRAFT", draft.Status);
        Assert.Equal(definition, draft.DefinitionJson);
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(path + "/activate", new { })).StatusCode);
        Assert.False(draft.AvailableForNewStarts);
        var release = await db.ExamContentReleases.Include(r => r.Questions).SingleAsync();
        Assert.Null(release.ReviewedAt);
        Assert.Null(release.ReviewedBy);
        using var selection = JsonDocument.Parse(release.SelectionJson);
        Assert.False(selection.RootElement.TryGetProperty("questions", out _));
        var preview = await Json(await http.GetAsync($"/api/cent/v1/admin/assessments/{draft.Id}"));
        Assert.NotEmpty(release.Questions);
        Assert.Equal(release.Questions.OrderBy(q => q.Position).Select(q => q.QuestionId),
            preview.GetProperty("pool").GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("questionId").GetGuid()));
    }

    [Theory]
    [InlineData("DRAFT")]
    [InlineData("PUBLISHED")]
    public async Task Publishing_opens_a_reviewed_version_for_new_attempts_in_one_step(string status)
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var fixture = new ExamFixture();
        var version = fixture.Store.Version;
        var release = fixture.Store.Content;
        const string versionId = "reviewed-publish-fixture";
        version.Id = versionId;
        version.DefinitionJson = CentExamJson.Write(fixture.Definition with { ExamVersionId = versionId });
        release.ExamVersionId = versionId;
        foreach (var group in fixture.Store.Questions.GroupBy(q => q.Subject)) {
            var source = new CentSource { Id = Guid.NewGuid(), CourseCode = group.Key, ImportKey = "fixture-source-" + group.Key };
            var chapter = new CentChapter { Id = Guid.NewGuid(), SourceId = source.Id, CourseCode = group.Key, ImportKey = "fixture-chapter-" + group.Key };
            db.AddRange(new CentCourse { Code = group.Key }, source, chapter);
            db.AddRange(group.Select(q => new CentTopic {
                Id = q.TopicId!.Value, ChapterId = chapter.Id, CourseCode = group.Key, ImportKey = "fixture-topic-" + q.Id
            }));
        }
        db.AddRange(fixture.Store.Questions);
        version.Status = status;
        version.AvailableForNewStarts = false;
        release.ReviewedBy = fixture.Owner;
        db.AddRange(version, release, new CentSyllabusRevision { Id = release.SyllabusRevisionId },
            new CentUser { Id = fixture.Owner, Email = "publisher@example.invalid", NormalizedEmail = "PUBLISHER@EXAMPLE.INVALID", Role = "ADMIN" });
        await db.SaveChangesAsync();
        var (app, client) = await Host(fixture, db);
        await using var host = app;
        using var http = client;
        http.DefaultRequestHeaders.Authorization = new("Bearer", fixture.Owner.ToString());
        http.DefaultRequestHeaders.Add("X-Fixture-Role", "ADMIN");
        var result = await Json(await http.PostAsJsonAsync($"/api/cent/v1/admin/exam-versions/{version.Id}/publish", new { }));
        Assert.Equal("PUBLISHED", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("availableForNewStarts").GetBoolean());
        Assert.True(version.AvailableForNewStarts);
        var adminVersion = $"/api/cent/v1/admin/exam-versions/{version.Id}";
        (await http.PostAsJsonAsync(adminVersion + "/archive", new { })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Conflict, (await http.PostAsJsonAsync(adminVersion + "/publish", new { })).StatusCode);
        var restored = await Json(await http.PostAsJsonAsync(adminVersion + "/unarchive", new { }));
        Assert.Equal("PUBLISHED", restored.GetProperty("status").GetString());
        Assert.True(restored.GetProperty("availableForNewStarts").GetBoolean());
        var question = fixture.Store.Questions[0];
        var editPath = $"/api/cent/v1/admin/assessment-drafts/questions/{question.Id}";
        var options = CentExamJson.Read<string[]>(question.OptionsJson);
        var shared = await http.PutAsJsonAsync(editPath, new {
            scope = "shared", text = "Corrected bank question", options, correctAnswer = 1,
            explanation = "Shared explanation", examId = version.Id, revision = version.Revision
        });
        Assert.Equal(HttpStatusCode.OK, shared.StatusCode);
        var preview = await Json(await http.GetAsync($"/api/cent/v1/admin/assessments/{version.Id}"));
        var shown = preview.GetProperty("pool").GetProperty("questions")[0];
        Assert.Equal(question.Id, shown.GetProperty("questionId").GetGuid());
        Assert.Equal("Corrected bank question", shown.GetProperty("stem").GetString());
        var copyId = Guid.NewGuid();
        var copy = await http.PutAsJsonAsync(editPath, new {
            scope = "copy", copyId, text = "Exam-only bank question", options, correctAnswer = 2,
            explanation = "Exam-only explanation", examId = version.Id, revision = version.Revision
        });
        Assert.Equal(HttpStatusCode.OK, copy.StatusCode);
        preview = await Json(await http.GetAsync($"/api/cent/v1/admin/assessments/{version.Id}"));
        shown = preview.GetProperty("pool").GetProperty("questions")[0];
        Assert.Equal(copyId, shown.GetProperty("questionId").GetGuid());
        Assert.Equal("Exam-only bank question", shown.GetProperty("stem").GetString());
        Assert.Equal("Corrected bank question", (await db.Questions.FindAsync(question.Id))!.Text);
        http.DefaultRequestHeaders.Remove("X-Fixture-Role");
        var start = new StartMockExam(Guid.NewGuid(), version.Id, version.ConfigurationRevision);
        Assert.Equal(HttpStatusCode.Created, (await http.PostAsJsonAsync("/api/cent/v1/assessment/mock-attempts/", start)).StatusCode);
    }
    [Fact]
    public async Task Public_configuration_and_authenticated_start_match_contract_without_private_keys()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app;
        using var http = client;
        var versions = await Json(await http.GetAsync("/api/cent/v1/assessment/exam-versions"));
        Assert.Equal(65, versions.GetProperty("versions")[0].GetProperty("totalQuestions").GetInt32());
        var config = await Json(await http.GetAsync($"/api/cent/v1/assessment/exam-versions/{f.Definition.ExamVersionId}/configuration"));
        Assert.Equal(6, config.GetProperty("sections").GetArrayLength()); Assert.Equal("-0.25", config.GetProperty("scoring").GetProperty("incorrect").GetString());
        var input = new StartMockExam(Guid.NewGuid(), f.Definition.ExamVersionId, f.Definition.ConfigurationRevision);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.PostAsJsonAsync("/api/cent/v1/assessment/mock-attempts/", input)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var response = await http.PostAsJsonAsync("/api/cent/v1/assessment/mock-attempts/", input);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode); Assert.True(response.Headers.CacheControl!.NoStore);
        var start = await Json(response); var id = start.GetProperty("attemptId").GetGuid();
        var retry = await http.PostAsJsonAsync("/api/cent/v1/assessment/mock-attempts/", input);
        Assert.Equal(HttpStatusCode.OK, retry.StatusCode); Assert.Equal(id, (await Json(retry)).GetProperty("attemptId").GetGuid());
        var active = await http.GetStringAsync($"/api/cent/v1/assessment/mock-attempts/{id}/active-section");
        Assert.DoesNotContain("correctOptionId", active); Assert.DoesNotContain("explanation", active);
        Assert.DoesNotContain("Synthetic math item", active);
    }
    [Fact]
    public async Task Answer_ack_clear_and_timeout_reconnection_use_server_time()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app; using var http = client;
        var id = await f.Start(); var run = f.Store.Runs[id]; var section = run.Sections[0].Id; var q = run.Questions[0].QuestionId;
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var path = $"/api/cent/v1/assessment/mock-attempts/{id}";
        var saved = await Json(await http.PutAsJsonAsync(path + "/answers", new { commandId = Guid.NewGuid(), sectionId = section, expectedRevision = 1, questionId = q, selectedOptionId = "b" }));
        Assert.True(saved.GetProperty("receipt").GetProperty("accepted").GetBoolean());
        var missing = await http.PutAsJsonAsync(path + "/answers", new { commandId = Guid.NewGuid(), sectionId = section, expectedRevision = 2, questionId = q });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        Assert.Equal("invalid_answer", (await Json(missing)).GetProperty("code").GetString());
        Assert.Equal(1, f.Store.Runs[id].Questions[0].Answer);
        var cleared = await http.PutAsJsonAsync(path + "/answers", new { commandId = Guid.NewGuid(), sectionId = section, expectedRevision = 2, questionId = q, selectedOptionId = (string?)null });
        Assert.Equal(HttpStatusCode.OK, cleared.StatusCode); Assert.Null(f.Store.Runs[id].Questions[0].Answer);
        f.Clock.Now = f.Clock.Now.AddMinutes(95);
        var state = await Json(await http.GetAsync(path));
        Assert.Equal("biology", state.GetProperty("activeSection").GetProperty("subjectId").GetString());
        http.DefaultRequestHeaders.Authorization = new("Bearer", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path)).StatusCode);
    }
    [Fact]
    public async Task Resume_is_owner_scoped_and_reconciles_time_spent_away()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app; using var http = client;
        const string resume = "/api/cent/v1/assessment/mock-attempts/resume";
        var id = await f.Start();
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync(resume)).StatusCode);
        http.DefaultRequestHeaders.Authorization = new("Bearer", Guid.NewGuid().ToString());
        Assert.Equal(JsonValueKind.Null, (await Json(await http.GetAsync(resume))).GetProperty("attemptId").ValueKind);
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        f.Clock.Now = f.Clock.Now.AddMinutes(95);
        Assert.Equal(id, (await Json(await http.GetAsync(resume))).GetProperty("attemptId").GetGuid());
        Assert.Equal("biology", f.Store.Runs[id].Sections.Single(s => s.Id == f.Store.Runs[id].Mock.ActiveSectionId).SubjectId);
        f.Clock.Now = f.Clock.Now.AddMinutes(46);
        Assert.Equal(JsonValueKind.Null, (await Json(await http.GetAsync(resume))).GetProperty("attemptId").ValueKind);
        Assert.Equal("EXPIRED", f.Store.Runs[id].Mock.Status);
    }

    [Fact]
    public async Task Results_are_terminal_only_and_timeout_zero_answer_outcome_is_explicit()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app; using var http = client;
        var id = await f.Start(); http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var path = $"/api/cent/v1/assessment/mock-attempts/{id}";
        Assert.Equal(HttpStatusCode.Conflict, (await http.GetAsync(path + "/result")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await http.GetAsync(path + "/review")).StatusCode);
        f.Clock.Now = f.Clock.Now.AddMinutes(141);
        var result = await Json(await http.GetAsync(path + "/result"));
        Assert.Equal("EXPIRED", result.GetProperty("status").GetString()); Assert.Equal("0.00", result.GetProperty("rawScore").GetString());
        Assert.Equal(65, result.GetProperty("unansweredCount").GetInt32()); Assert.Equal(JsonValueKind.Null, result.GetProperty("officialNormalisedScore").ValueKind);
        Assert.True(result.GetProperty("canReview").GetBoolean());
        var review = await http.GetAsync(path + "/review");
        Assert.Equal(HttpStatusCode.OK, review.StatusCode);
        Assert.Equal(65, (await Json(review)).GetProperty("questions").GetArrayLength());
    }
    [Fact]
    public async Task Full_student_lifecycle_history_and_owner_review_use_frozen_server_results()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app; using var http = client;
        var requestId = Guid.NewGuid();
        var id = await f.Start(requestId); http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var path = $"/api/cent/v1/assessment/mock-attempts/{id}";
        for (var sectionIndex = 0; sectionIndex < 6; sectionIndex++) {
            var state = await Json(await http.GetAsync(path));
            var active = state.GetProperty("activeSection");
            Assert.Equal(sectionIndex + 1, active.GetProperty("order").GetInt32());
            var content = await Json(await http.GetAsync(path + "/active-section"));
            Assert.Equal(f.Definition.Sections[sectionIndex].QuestionCount, content.GetProperty("questions").GetArrayLength());
            if (sectionIndex == 0) {
                var questions = content.GetProperty("questions");
                foreach (var (position, option) in new[] { (0, "b"), (1, "a") }) {
                    var saved = await Json(await http.PutAsJsonAsync(path + "/answers", new { commandId = Guid.NewGuid(), sectionId = active.GetProperty("sectionId").GetGuid(), expectedRevision = state.GetProperty("revision").GetInt32(), questionId = questions[position].GetProperty("questionId").GetGuid(), selectedOptionId = option }));
                    state = saved.GetProperty("currentState");
                    Assert.True(saved.GetProperty("receipt").GetProperty("accepted").GetBoolean());
                }
                var withheld = await http.GetAsync(path + "/review"); Assert.Equal(HttpStatusCode.Conflict, withheld.StatusCode);
                var rejected = await http.PostAsJsonAsync(path + "/advance", new { commandId = Guid.NewGuid(), sectionId = active.GetProperty("sectionId").GetGuid(), expectedRevision = state.GetProperty("revision").GetInt32() });
                Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            }
            f.Clock.Now = f.Clock.Now.AddMinutes(1);
            var advanced = await Json(await http.PostAsJsonAsync(path + (sectionIndex == 5 ? "/complete" : "/advance"), new { commandId = Guid.NewGuid(), sectionId = active.GetProperty("sectionId").GetGuid(), expectedRevision = state.GetProperty("revision").GetInt32(), confirmForfeitRemainingTime = true }));
            if (sectionIndex < 5) Assert.Equal(f.Clock.Now.AddSeconds(f.Definition.Sections[sectionIndex+1].DurationSeconds), advanced.GetProperty("currentState").GetProperty("activeSection").GetProperty("deadline").GetDateTimeOffset());
        }
        var result = await Json(await http.GetAsync(path + "/result"));
        Assert.Equal("COMPLETED", result.GetProperty("status").GetString());
        Assert.True(result.GetProperty("canReview").GetBoolean());
        Assert.Equal("0.75", result.GetProperty("rawScore").GetString());
        Assert.Equal(1, result.GetProperty("correctCount").GetInt32()); Assert.Equal(1, result.GetProperty("incorrectCount").GetInt32()); Assert.Equal(63, result.GetProperty("unansweredCount").GetInt32());
        Assert.Equal("50.00", result.GetProperty("accuracy").GetProperty("displayPercent").GetString());
        Assert.Equal("3.08", result.GetProperty("completionRate").GetProperty("displayPercent").GetString());
        var review = await Json(await http.GetAsync(path + "/review")); Assert.Equal(65, review.GetProperty("questions").GetArrayLength());
        Assert.Equal(f.Manifest.Passages[0].Text, review.GetProperty("passages")[0].GetProperty("text").GetString());
        var history = await Json(await http.GetAsync("/api/cent/v1/assessment/mock-attempts/?limit=20")); Assert.Single(history.GetProperty("items").EnumerateArray());
        f.Clock.Now = f.Clock.Now.AddDays(50);
        Assert.Equal(result.GetRawText(), (await Json(await http.GetAsync(path + "/result"))).GetRawText());
        const string starts = "/api/cent/v1/assessment/mock-attempts/";
        var retake = new { requestId = Guid.NewGuid(), examVersionId = f.Definition.ExamVersionId,
            configurationRevision = f.Definition.ConfigurationRevision, retakeOf = id };
        http.DefaultRequestHeaders.Authorization = new("Bearer", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await http.GetAsync(path + "/review")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await http.PostAsJsonAsync(starts, retake)).StatusCode);
        Assert.Empty((await Json(await http.GetAsync("/api/cent/v1/assessment/mock-attempts/?limit=20"))).GetProperty("items").EnumerateArray());
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var fresh = await Json(await http.PostAsJsonAsync(starts, retake));
        var freshId = fresh.GetProperty("attemptId").GetGuid();
        Assert.NotEqual(id, freshId);
        Assert.Equal(1, fresh.GetProperty("activeSection").GetProperty("order").GetInt32());
        Assert.Equal(freshId, (await Json(await http.PostAsJsonAsync(starts, retake))).GetProperty("attemptId").GetGuid());
        Assert.All((await Json(await http.GetAsync($"{starts}{freshId}/active-section"))).GetProperty("questions").EnumerateArray(),
            question => Assert.Equal(JsonValueKind.Null, question.GetProperty("selectedOptionId").ValueKind));
        Assert.Equal(review.GetRawText(), (await Json(await http.GetAsync(path + "/review"))).GetRawText());
    }

    [Fact]
    public async Task Timeout_feedback_keeps_saved_answers_and_raw_score_after_browser_absence()
    {
        var f = new ExamFixture(); var (app, client) = await Host(f); await using var host = app; using var http = client;
        var requestId = Guid.NewGuid();
        var id = await f.Start(requestId); var run = f.Store.Runs[id];
        http.DefaultRequestHeaders.Authorization = new("Bearer", f.Owner.ToString());
        var path = $"/api/cent/v1/assessment/mock-attempts/{id}";
        await http.PutAsJsonAsync(path + "/answers", new { commandId = Guid.NewGuid(), sectionId = run.Sections[0].Id, expectedRevision = 1, questionId = run.Questions[0].QuestionId, selectedOptionId = "b" });
        f.Clock.Now = f.Clock.Now.AddMinutes(141);
        var result = await Json(await http.GetAsync(path + "/result"));
        Assert.Equal("EXPIRED", result.GetProperty("status").GetString()); Assert.Equal("1.00", result.GetProperty("rawScore").GetString());
        Assert.Equal(1, result.GetProperty("correctCount").GetInt32()); Assert.Equal(64, result.GetProperty("unansweredCount").GetInt32());
        Assert.Equal("b", (await Json(await http.GetAsync(path + "/review"))).GetProperty("questions")[0].GetProperty("selectedOptionId").GetString());
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) {
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ") || !Guid.TryParse(header[7..], out var owner)) return Task.FromResult(AuthenticateResult.NoResult());
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(
                new ClaimsIdentity([new(ClaimTypes.NameIdentifier, owner.ToString()), new(ClaimTypes.Role, Request.Headers["X-Fixture-Role"] == "ADMIN" ? "ADMIN" : "STUDENT")], "TestCent")), "TestCent")));
        }
    }
}
