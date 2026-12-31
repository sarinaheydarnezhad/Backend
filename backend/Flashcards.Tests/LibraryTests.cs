using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Flashcards.Domain;
using Flashcards.Infrastructure.Library;
using Flashcards.Infrastructure.Persistence;
using Flashcards.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Flashcards.Tests;

public sealed partial class SyncTests
{
    [Fact]
    public async Task Library_seed_preserves_manual_data_and_isolates_shared_reviews()
    {
        var catalog = Path.Combine(AppContext.BaseDirectory, "Library", "catalog.json");
        Guid deckId, cardId, goalId;
        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<FlashcardsDbContext>();
            var manual = new Collection { Title = "Manual" };
            db.Collections.Add(manual);
            await db.SaveChangesAsync();
            Assert.Equal(new LibrarySeed.Result(23, 61, 119, 0, 0), await LibrarySeed.ImportAsync(db, catalog));
            Assert.Equal(new LibrarySeed.Result(0, 0, 0, 0, 203), await LibrarySeed.ImportAsync(db, catalog));
            Assert.Equal(24, await db.Collections.CountAsync());
            Assert.Equal(23, await db.Collections.CountAsync(c => c.Image != null));
            Assert.Null(manual.Image);
            Assert.Equal("Manual", (await db.Collections.FindAsync(manual.Id))!.Title);
            deckId = await db.Decks.Where(d => d.Name == "Lesson 1").Select(d => d.Id).SingleAsync();
            cardId = await db.Cards.Where(c => c.FrontText == "Ciao").Select(c => c.Id).SingleAsync();
            goalId = await db.Collections.Where(c => c.Id != manual.Id && c.ParentId == null && c.CollectionType == "Topic")
                .Select(c => c.Id).FirstAsync();
        }
        var library = await _client.GetFromJsonAsync<JsonElement>("/api/v1/library");
        Assert.Equal(23, library.GetProperty("collections").EnumerateArray().Count(c =>
            c.GetProperty("image").ValueKind == JsonValueKind.String));
        Assert.Equal(119, library.GetProperty("decks").EnumerateArray().Single(d =>
            d.GetProperty("id").GetGuid() == deckId).GetProperty("count").GetInt32());
        var starter = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/library/starter-sources?goalId={goalId}&level=A1");
        Assert.Equal(70, starter.GetProperty("ids").GetArrayLength());
        var preview = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/library/starter-sources?goalId={goalId}&level=A1&includeCards=true");
        Assert.Equal(70, preview.GetProperty("cards").GetArrayLength());
        var missing = await _client.GetFromJsonAsync<JsonElement>($"/api/v1/library/starter-sources?goalId={goalId}&level=B2&includeCards=true");
        Assert.False(missing.GetProperty("complete").GetBoolean());
        var review = Change("reviewEvent", Guid.NewGuid(), "create",
            new ReviewEventPayload(deckId, cardId, 1, 2, "success", DateTimeOffset.UtcNow, null));
        foreach (var email in new[] { "library1@example.com", "library2@example.com" })
        {
            await LoginAsync(email);
            var url = $"/api/v1/me/library/deck/{deckId}";
            Assert.Equal(HttpStatusCode.Forbidden, (await _client.PostAsync(url, null)).StatusCode);
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<FlashcardsDbContext>();
                var id = await db.Users.Where(u => u.Email == email).Select(u => u.Id).SingleAsync();
                db.Subscriptions.Add(new Subscription { UserId = id, Status = SubscriptionStatus.Active,
                    StartsAtUtc = DateTimeOffset.UtcNow.AddDays(-1), ExpiresAtUtc = DateTimeOffset.UtcNow.AddDays(1) });
                await db.SaveChangesAsync();
            }
            Assert.Equal(HttpStatusCode.BadRequest, (await Push(review)).StatusCode);
            var response = await _client.PostAsync(url, null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(119, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("cards").GetArrayLength());
            Assert.Equal(HttpStatusCode.OK, (await Push(review)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await Push(review)).StatusCode);
            var page = await _client.GetFromJsonAsync<SyncPullResponse>("/api/v1/sync/pull?cursor=0");
            Assert.Equal(1, Assert.Single(page!.ReviewCheckpoints!).State.TotalReviews);
            Assert.Equal(cardId, Assert.Single(page.LibrarySources!).CardId);
            Assert.Equal(HttpStatusCode.NoContent, (await _client.DeleteAsync(url)).StatusCode);
        }
        using var check = _factory.Services.CreateScope();
        var database = check.ServiceProvider.GetRequiredService<FlashcardsDbContext>();
        Assert.Equal(2, await database.LibraryStates.CountAsync());
        Assert.Empty(await database.CardReviewStates.ToListAsync());
        Assert.Equal(0, (await LibrarySeed.ImportAsync(database, catalog)).Cards);
    }
}
