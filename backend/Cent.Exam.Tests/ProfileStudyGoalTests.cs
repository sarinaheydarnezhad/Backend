using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Cent.Module;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Cent.Exam.Tests;

public sealed class ProfileStudyGoalTests
{
    [Fact]
    public async Task Goal_api_requires_auth_saves_across_requests_and_isolates_accounts()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        await using var db = new ReleaseTestContext(new DbContextOptionsBuilder<CentDbContext>().UseSqlite(connection).Options);
        await db.Database.EnsureCreatedAsync();
        var first = new CentUser { Name = "First", NormalizedEmail = "FIRST" };
        var second = new CentUser { Name = "Second", NormalizedEmail = "SECOND" };
        db.AddRange(first, second); await db.SaveChangesAsync();
        var builder = WebApplication.CreateBuilder(); builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<CentDbContext>(db);
        builder.Services.AddAuthentication("GoalTest").AddScheme<AuthenticationSchemeOptions, TestAuth>("GoalTest", _ => { });
        builder.Services.AddAuthorization(options => options.AddPolicy("CentUser", policy => policy.RequireAuthenticatedUser()));
        await using var app = builder.Build(); app.UseAuthentication(); app.UseAuthorization();
        var group = app.MapGroup("/api/cent/v1");
        group.AddEndpointFilter(async (context, next) => {
            try { return await next(context); }
            catch (CentException error) { return Results.Json(new { message = error.Message }, statusCode: error.Status); }
        });
        group.MapCentStudyGoal(); group.MapCentStudyActivity(); await app.StartAsync();
        using var client = app.GetTestClient(); const string path = "/api/cent/v1/me/study-goal";
        var input = new CentStudyGoalInput(15, [6, 0, 3], DateOnly.FromDateTime(DateTime.UtcNow.AddDays(120)));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/cent/v1/me/study-activity")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsJsonAsync(path, input)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", first.Id.ToString());
        Assert.Equal(new CentStudyActivitySummary(0, false), await client.GetFromJsonAsync<CentStudyActivitySummary>("/api/cent/v1/me/study-activity"));
        var defaults = await client.GetFromJsonAsync<CentStudyGoalInput>(path);
        Assert.Equal(10, defaults!.DailyPages); Assert.Equal([0, 1, 2, 3, 4, 5], defaults.StudyDays!);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, input)).StatusCode);
        var saved = await client.GetFromJsonAsync<CentStudyGoalInput>(path);
        Assert.Equal(15, saved!.DailyPages); Assert.Equal([0, 3, 6], saved.StudyDays!); Assert.Equal(input.ExamDate, saved.ExamDate);
        // A separate HTTP client simulates opening the profile on another device.
        using var otherDevice = app.GetTestClient(); otherDevice.DefaultRequestHeaders.Authorization = new("Bearer", first.Id.ToString());
        Assert.Equal(15, (await otherDevice.GetFromJsonAsync<CentStudyGoalInput>(path))!.DailyPages);
        client.DefaultRequestHeaders.Authorization = new("Bearer", second.Id.ToString());
        Assert.Equal(10, (await client.GetFromJsonAsync<CentStudyGoalInput>(path))!.DailyPages);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, new CentStudyGoalInput(1, [5], null))).StatusCode);
        Assert.Equal(15, (await otherDevice.GetFromJsonAsync<CentStudyGoalInput>(path))!.DailyPages);
        client.DefaultRequestHeaders.Authorization = new("Bearer", first.Id.ToString());
        foreach (var invalid in new[] {
            input with { DailyPages = 0 }, input with { DailyPages = 61 }, input with { StudyDays = null },
            input with { StudyDays = [] }, input with { StudyDays = [0, 0] }, input with { StudyDays = [7] },
            input with { StudyDays = [-1] }, input with { ExamDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2)) },
            input with { ExamDate = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(732)) }
        }) Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, invalid)).StatusCode);
        Assert.Equal(15, (await client.GetFromJsonAsync<CentStudyGoalInput>(path))!.DailyPages);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsJsonAsync(path, new CentStudyGoalInput(60, [0, 1, 2, 3, 4, 5, 6], null))).StatusCode);
        Assert.Null((await client.GetFromJsonAsync<CentStudyGoalInput>(path))!.ExamDate);
        db.ChangeTracker.Clear();
        Assert.Equal("First", (await db.Users.SingleAsync(u => u.Id == first.Id)).Name);
        client.DefaultRequestHeaders.Authorization = new("Bearer", Guid.NewGuid().ToString());
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
    }

    private sealed class TestAuth(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ") || !Guid.TryParse(header[7..], out var userId)) return Task.FromResult(AuthenticateResult.NoResult());
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, userId.ToString())], "GoalTest")), "GoalTest")));
        }
    }
}
