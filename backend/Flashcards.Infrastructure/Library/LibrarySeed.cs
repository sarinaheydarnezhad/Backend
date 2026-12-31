using System.Data;
using System.Text.Json;
using Flashcards.Domain;
using Flashcards.Infrastructure.Persistence;
using Flashcards.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace Flashcards.Infrastructure.Library;

public static class LibrarySeed
{
    private static readonly Guid OwnerId = new("5280d525-8a8d-4e8e-93cd-a4d41d313c23");
    private const string OwnerName = "Lerona Library";
    private sealed record Catalog(Collection[] Collections, SourceDeck[] Decks);
    private sealed record SourceDeck(Guid Id, Guid CollectionId, string Name, int SortOrder,
        string? Cards, string? Level, bool RequiresPlus, int? ExpectedCards);
    private sealed record Entry(Guid Id, string Front, string Back, string? Article, string? Plural,
        string? Phonetic, string? Category, JsonElement Examples, string? SourceReference, string? Image,
        string? Level);
    public sealed record Result(int Collections, int Decks, int Cards, int Images, int Existing);

    public static async Task<Result> ImportAsync(FlashcardsDbContext db, string file, CancellationToken ct = default)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(file))!;
        var catalog = Read<Catalog>(file);
        var collections = catalog.Collections.ToDictionary(c => c.Id);
        var decks = catalog.Decks.ToDictionary(d => d.Id);
        var cards = new Dictionary<Guid, Card>();
        var ordered = new List<Collection>();
        var seen = new HashSet<Guid>();
        foreach (var collection in collections.Values)
        {
            if (collection.Image is { } image && (image.Length > 65536 ||
                image is not [137, 80, 78, 71, 13, 10, 26, 10, ..]))
                throw new InvalidDataException($"Invalid collection PNG for {collection.Title}.");
            if (collection.Id == Guid.Empty || !CardContentContract.Text(collection.Title, 200, true) ||
                collection.CollectionType is not ("Topic" or "Book") || collection.Language != "it" ||
                collection.SortOrder < 0)
                throw new InvalidDataException("Invalid collection.");
            var path = new HashSet<Guid>();
            var current = collection;
            while (current.ParentId is Guid parentId)
            {
                if (!path.Add(current.Id) || !collections.TryGetValue(parentId, out var parent) ||
                    parent.CollectionType != collection.CollectionType)
                    throw new InvalidDataException($"Invalid ancestry for {collection.Title}.");
                current = parent;
            }
        }
        void Visit(Collection collection)
        {
            if (!seen.Add(collection.Id)) return;
            if (collection.ParentId is Guid parent) Visit(collections[parent]);
            ordered.Add(collection);
        }
        foreach (var collection in collections.Values) Visit(collection);
        if (ordered.GroupBy(c => (c.ParentId, c.CollectionType, c.SortOrder)).Any(group => group.Count() > 1) ||
            decks.Values.GroupBy(d => (d.CollectionId, d.SortOrder)).Any(group => group.Count() > 1))
            throw new InvalidDataException("Duplicate sort positions.");
        foreach (var deck in decks.Values)
        {
            if (deck.Id == Guid.Empty || !collections.ContainsKey(deck.CollectionId) ||
                !CardContentContract.Text(deck.Name, 120, true) || deck.SortOrder < 0)
                throw new InvalidDataException("Invalid deck.");
            var entries = deck.Cards == null ? [] : Read<Entry[]>(Path.Combine(directory, deck.Cards));
            if (deck.ExpectedCards != null && entries.Length != deck.ExpectedCards)
                throw new InvalidDataException($"Unexpected card count for {deck.Name}.");
            var words = new HashSet<(string, string, string?)>();
            foreach (var entry in entries)
            {
                var level = entry.Level ?? deck.Level;
                if (entry.Id == Guid.Empty || level is not ("A1" or "A2" or "B1" or "B2") ||
                    !CardContentContract.Text(entry.Article ?? "", 32) || !CardContentContract.Text(entry.Plural ?? "", 500) ||
                    entry.SourceReference?.Length > 1000)
                    throw new InvalidDataException($"Invalid card identity or metadata in {deck.Name}.");
                CardContentContract.Validate(new CardPayload(deck.Id, entry.Front, entry.Back, entry.Phonetic,
                    entry.Category, entry.Examples, entry.Article, entry.Plural));
                if (!words.Add((entry.Front.Trim().ToUpperInvariant(), entry.Back.Trim(), entry.Article)))
                    throw new InvalidDataException($"Duplicate card in {deck.Name} at {entry.SourceReference}.");
                var card = new Card
                {
                    Id = entry.Id, DeckId = deck.Id, FrontText = entry.Front, Meaning = entry.Back,
                    Language = "it", Level = level, Article = entry.Article, Plural = entry.Plural,
                    Phonetic = entry.Phonetic, Category = entry.Category, ExamplesJson = entry.Examples.GetRawText(),
                    SourceReference = entry.SourceReference
                };
                if (entry.Image != null)
                {
                    var image = File.ReadAllBytes(Path.Combine(directory, entry.Image));
                    card.ImageContentType = image switch
                    {
                        [137, 80, 78, 71, 13, 10, 26, 10, ..] => "image/png",
                        [255, 216, 255, ..] => "image/jpeg",
                        [82, 73, 70, 70, _, _, _, _, 87, 69, 66, 80, ..] => "image/webp",
                        _ => throw new InvalidDataException($"Invalid image for {entry.Id}.")
                    };
                    card.Image = image;
                }
                cards.Add(card.Id, card);
            }
        }
        if (ordered.GroupBy(c => (c.ParentId, c.CollectionType, c.Title)).Any(group => group.Count() > 1) ||
            decks.Values.GroupBy(d => (d.CollectionId, d.Name)).Any(group => group.Count() > 1))
            throw new InvalidDataException("Duplicate collection or deck names.");
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var owner = await db.Users.FindAsync([OwnerId], ct);
        if (owner == null)
            db.Users.Add(new User { Id = OwnerId, DisplayName = OwnerName, ArchivedAtUtc = DateTimeOffset.UtcNow });
        else if (owner.ArchivedAtUtc == null || owner.DisplayName != OwnerName || owner.PhoneNumber != null ||
                 owner.Email != null || owner.PasswordHash != null || owner.GoogleSubject != null)
            throw new InvalidDataException("The catalog owner ID is already in use.");
        int addedCollections = 0, addedDecks = 0, addedCards = 0, images = 0;
        foreach (var item in ordered)
        {
            var existing = await db.Collections.FindAsync([item.Id], ct);
            if (existing != null)
            {
                if (existing.ParentId != item.ParentId || existing.CollectionType != item.CollectionType ||
                    existing.Language != item.Language)
                    throw new InvalidDataException($"Collection identity conflict for {item.Id}.");
                existing.Image ??= item.Image;
                if (existing.Title == "???? ? ??? ?????" && item.Title == "خانه و محل زندگی")
                    existing.Title = item.Title;
                continue;
            }
            if (await db.Collections.AnyAsync(c => c.ParentId == item.ParentId && c.Language == item.Language &&
                c.CollectionType == item.CollectionType && c.Title == item.Title, ct))
                throw new InvalidDataException($"Existing collection with a different ID for {item.Title}.");
            db.Collections.Add(item);
            addedCollections++;
        }
        foreach (var item in decks.Values)
        {
            var existing = await db.Decks.FindAsync([item.Id], ct);
            if (existing != null)
            {
                if (existing.CollectionId != item.CollectionId || existing.UserId != OwnerId ||
                    existing.ArchivedAtUtc != null || existing.Language != "it" || existing.RequiresPlus != item.RequiresPlus)
                    throw new InvalidDataException($"Deck identity conflict for {item.Id}.");
                continue;
            }
            if (await db.Decks.AnyAsync(d => d.CollectionId == item.CollectionId && d.Name == item.Name, ct))
                throw new InvalidDataException($"Existing deck with a different ID for {item.Name}.");
            db.Decks.Add(new Deck { Id = item.Id, UserId = OwnerId, CollectionId = item.CollectionId,
                Name = item.Name, SortOrder = item.SortOrder, Language = "it", RequiresPlus = item.RequiresPlus });
            addedDecks++;
        }
        foreach (var card in cards.Values)
        {
            var existing = await db.Cards.FindAsync([card.Id], ct);
            if (existing != null)
            {
                if (existing.DeckId != card.DeckId || existing.ArchivedAtUtc != null ||
                    existing.FrontText != card.FrontText || existing.Meaning != card.Meaning)
                    throw new InvalidDataException($"Card identity conflict for {card.Id}.");
                if (existing.Image == null && card.Image != null)
                {
                    existing.Image = card.Image;
                    existing.ImageContentType = card.ImageContentType;
                    images++;
                }
                continue;
            }
            if (await db.Cards.AnyAsync(c => c.DeckId == card.DeckId && c.FrontText == card.FrontText &&
                c.Meaning == card.Meaning && c.Article == card.Article, ct))
                throw new InvalidDataException($"Existing card with a different ID for {card.SourceReference}.");
            db.Cards.Add(card);
            addedCards++;
            if (card.Image != null) images++;
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return new Result(addedCollections, addedDecks, addedCards, images,
            collections.Count + decks.Count + cards.Count - addedCollections - addedDecks - addedCards);
    }

    private static T Read<T>(string file) => JsonSerializer.Deserialize<T>(File.ReadAllText(file), SyncValidator.JsonOptions)
        ?? throw new InvalidDataException($"Empty input {file}.");
}
