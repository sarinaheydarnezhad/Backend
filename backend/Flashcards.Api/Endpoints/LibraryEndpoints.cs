using System.Security.Claims;
using Flashcards.Domain;
using Flashcards.Infrastructure.Auth;
using Flashcards.Infrastructure.Persistence;
using Flashcards.Infrastructure.Subscriptions;
using Flashcards.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace Flashcards.Api.Endpoints;

internal static class LibraryEndpoints
{
    internal static void MapLibrary(this RouteGroupBuilder v1)
    {
        v1.MapGet("/library", async (FlashcardsDbContext db, CancellationToken ct) =>
        {
            var collections = await db.Collections.AsNoTracking().OrderBy(c => c.SortOrder).ThenBy(c => c.Id).ToListAsync(ct);
            var decks = await db.Decks.AsNoTracking().Where(d => d.CollectionId != null && d.ArchivedAtUtc == null)
                .OrderBy(d => d.SortOrder).ThenBy(d => d.Id)
                .Select(d => new { d.Id, d.CollectionId, d.Name, d.Description, d.Language, d.RequiresPlus,
                    Count = d.Cards.Count(c => c.ArchivedAtUtc == null) }).ToListAsync(ct);
            var levels = await db.Cards.Where(c => c.ArchivedAtUtc == null &&
                    c.Deck.CollectionId != null && c.Deck.ArchivedAtUtc == null)
                .Select(c => new { c.DeckId, c.Level }).Distinct().ToListAsync(ct);
            var byDeck = levels.ToLookup(c => c.DeckId, c => c.Level);
            return Results.Ok(new { collections, decks = decks.Select(d => new {
                d.Id, d.CollectionId, d.Name, d.Description, d.Language, d.RequiresPlus, d.Count,
                Levels = byDeck[d.Id]
            }) });
        });
        var mine = v1.MapGroup("/me/library").RequireAuthorization();
        v1.MapGet("/library/starter-sources", async (Guid goalId, string level, bool? includeCards, FlashcardsDbContext db, CancellationToken ct) =>
        {
            if (level is not ("A1" or "A2" or "B1" or "B2")) return Results.BadRequest();
            if (!await db.Collections.AnyAsync(c => c.Id == goalId && c.ParentId == null &&
                c.CollectionType == "Topic" && c.Language == "it", ct)) return Results.NotFound();
            var candidates = await (from card in db.Cards.AsNoTracking()
                join collection in db.Collections on card.Deck.CollectionId equals (Guid?)collection.Id
                where card.Language == "it" && card.Level == level && card.ArchivedAtUtc == null &&
                    card.Deck.ArchivedAtUtc == null && (collection.ParentId == goalId || collection.CollectionType == "Book")
                orderby collection.CollectionType == "Book", collection.SortOrder, card.Deck.SortOrder, card.Id
                select new { card.Id, card.FrontText, card.Meaning, card.Article }).ToListAsync(ct);
            var ids = candidates.DistinctBy(c => (c.FrontText.ToUpperInvariant(), c.Meaning, c.Article))
                .Take(70).Select(c => c.Id).ToArray();
            if (includeCards != true || ids.Length != 70)
                return Results.Ok(new { ids, complete = ids.Length == 70 });
            var cards = await db.Cards.AsNoTracking().Where(c => ids.Contains(c.Id) &&
                c.ArchivedAtUtc == null && c.Deck.ArchivedAtUtc == null)
                .Select(c => new { c.Id, c.FrontText, c.Meaning, c.Article, c.Plural, c.Phonetic, c.Category, c.ExamplesJson })
                .ToListAsync(ct);
            return Results.Ok(new { ids, complete = cards.Count == 70, cards });
        });
        mine.MapGet("/", async (ClaimsPrincipal principal, FlashcardsDbContext db, EntitlementService access, CancellationToken ct) =>
            await Contents(db, access, AuthenticatedIdentity.FromClaims(principal).UserId, ct));
        mine.MapPost("/{kind}/{id:guid}", async (string kind, Guid id, ClaimsPrincipal principal,
            FlashcardsDbContext db, EntitlementService access, CancellationToken ct) =>
        {
            var userId = AuthenticatedIdentity.FromClaims(principal).UserId;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SyncBootstrap.LockHeadAsync(db, userId, ct);
            var decks = db.Decks.Where(d => d.CollectionId != null && d.ArchivedAtUtc == null);
            if (kind == "collection")
            {
                var collections = await db.Collections.AsNoTracking().ToListAsync(ct);
                var children = collections.ToLookup(c => c.ParentId);
                var ids = new HashSet<Guid>();
                var pending = new Stack<Guid>();
                pending.Push(id);
                while (pending.TryPop(out var parent))
                    if (ids.Add(parent))
                        foreach (var child in children[parent]) pending.Push(child.Id);
                decks = decks.Where(d => ids.Contains(d.CollectionId!.Value));
            }
            else if (kind == "deck") decks = decks.Where(d => d.Id == id);
            else return Results.NotFound();
            var selected = await decks.Where(d => d.Cards.Any(c => c.ArchivedAtUtc == null)).ToListAsync(ct);
            if (selected.Count == 0) return Results.NotFound();
            var permissions = (await access.GetAsync(userId, ct)).Entitlements;
            if (!permissions.IsActive && selected.Any(d => d.RequiresPlus))
                return Results.Json(new { code = "free_tier_library_limit" }, statusCode: 403);
            var memberships = await db.UserDecks.Where(m => m.UserId == userId).ToDictionaryAsync(m => m.DeckId, ct);
            foreach (var deck in selected)
            {
                if (!memberships.TryGetValue(deck.Id, out var membership))
                {
                    membership = new UserDeck { UserId = userId, DeckId = deck.Id };
                    db.UserDecks.Add(membership);
                }
                membership.IsActive = true;
                membership.DeletedAtUtc = null;
            }
            await db.SaveChangesAsync(ct);
            await access.EnsureStudyAllowedAsync(userId, ct);
            await transaction.CommitAsync(ct);
            return await Contents(db, access, userId, ct);
        });
        mine.MapDelete("/deck/{id:guid}", async (Guid id, ClaimsPrincipal principal, FlashcardsDbContext db, CancellationToken ct) =>
        {
            var userId = AuthenticatedIdentity.FromClaims(principal).UserId;
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await SyncBootstrap.LockHeadAsync(db, userId, ct);
            var membership = await db.UserDecks.SingleOrDefaultAsync(m => m.UserId == userId && m.DeckId == id && m.Deck.CollectionId != null, ct);
            if (membership == null) return Results.NotFound();
            membership.IsActive = false;
            membership.DeletedAtUtc ??= DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return Results.NoContent();
        });
        v1.MapGet("/library/deck/{id:guid}", async (Guid id, FlashcardsDbContext db, CancellationToken ct) =>
            Results.Ok(await Cards(db, db.Decks.Where(d => d.Id == id && !d.RequiresPlus && d.CollectionId != null), ct)));
        mine.MapGet("/card/{id:guid}/image", async (Guid id, ClaimsPrincipal principal,
            FlashcardsDbContext db, EntitlementService access, CancellationToken ct) =>
        {
            var userId = AuthenticatedIdentity.FromClaims(principal).UserId;
            var plus = (await access.GetAsync(userId, ct)).Entitlements.IsActive;
            var image = await db.Cards.AsNoTracking().Where(c => c.Id == id && c.Image != null &&
                c.ArchivedAtUtc == null && c.Deck.ArchivedAtUtc == null && c.Deck.CollectionId != null &&
                (!c.Deck.RequiresPlus || plus) && db.UserDecks.Any(m => m.DeckId == c.DeckId &&
                    m.UserId == userId && m.IsActive && m.DeletedAtUtc == null))
                .Select(c => new { c.Image, c.ImageContentType }).SingleOrDefaultAsync(ct);
            return image == null ? Results.NotFound() : Results.File(image.Image!, image.ImageContentType);
        });
    }

    private static async Task<IResult> Contents(FlashcardsDbContext db, EntitlementService access, Guid userId, CancellationToken ct)
    {
        var permissions = (await access.GetAsync(userId, ct)).Entitlements;
        var decks = db.UserDecks.Where(m => m.UserId == userId && m.IsActive && m.DeletedAtUtc == null
            && m.Deck.CollectionId != null && (permissions.IsActive || !m.Deck.RequiresPlus)).Select(m => m.Deck);
        var reviewSystem = await db.Users.Where(u => u.Id == userId).Select(u => u.LearningAlgorithm).SingleAsync(ct);
        return Results.Ok(new { reviewSystem, ids = await decks.Where(d => d.ArchivedAtUtc == null).Select(d => d.Id).ToListAsync(ct),
            cards = await Cards(db, decks, ct) });
    }

    private static async Task<object> Cards(FlashcardsDbContext db, IQueryable<Deck> decks, CancellationToken ct) =>
        await db.Cards.AsNoTracking().Where(c => c.ArchivedAtUtc == null && decks.Any(d => d.Id == c.DeckId && d.ArchivedAtUtc == null))
            .OrderBy(c => c.Id)
            .Select(c => new { c.Id, c.DeckId, c.FrontText, c.Meaning, c.Article, c.Plural, c.Category, c.Phonetic,
                c.ExamplesJson, c.Language, c.Level, HasImage = c.Image != null })
            .ToListAsync(ct);
}
