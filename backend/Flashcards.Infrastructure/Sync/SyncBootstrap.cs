using System.Text.Json;
using Flashcards.Domain;
using Flashcards.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Flashcards.Infrastructure.Sync;

public static class SyncBootstrap
{
    public static async Task LockHeadAsync(FlashcardsDbContext database, Guid userId, CancellationToken cancellationToken)
    {
        if (await database.SyncHeads.Where(item => item.UserId == userId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, item => item.Version), cancellationToken) == 1) return;
        if (await database.Users.Where(item => item.Id == userId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.UpdatedAtUtc, item => item.UpdatedAtUtc), cancellationToken) != 1)
            throw new SyncException("Account is unavailable.", statusCode: 404, code: "account_unavailable");
        if (!await database.SyncHeads.AnyAsync(item => item.UserId == userId, cancellationToken))
        {
            database.SyncHeads.Add(new SyncHead { UserId = userId });
            await database.SaveChangesAsync(cancellationToken);
        }
    }

    internal static async Task<long> InitializeAsync(FlashcardsDbContext database, Guid userId, CancellationToken cancellationToken)
    {
        var version = await database.SyncHeads.AsNoTracking().Where(item => item.UserId == userId)
            .Select(item => (long?)item.Version).SingleOrDefaultAsync(cancellationToken) ?? 0;
        if (version != 0) return version;
        if (await database.SyncChanges.AnyAsync(item => item.UserId == userId, cancellationToken)) throw Inconsistent();
        var decks = await database.Decks.AsNoTracking().Where(item => item.UserId == userId && item.CollectionId == null).OrderBy(item => item.Id).ToListAsync(cancellationToken);
        var cards = await database.Cards.AsNoTracking().Where(item => item.Deck.UserId == userId && item.Deck.CollectionId == null).OrderBy(item => item.Id).ToListAsync(cancellationToken);
        var states = await database.CardReviewStates.AsNoTracking().Where(item => item.Card.Deck.UserId == userId && item.Card.Deck.CollectionId == null)
            .OrderBy(item => item.CardId).ToListAsync(cancellationToken);
        var reviews = await database.ReviewEvents.AsNoTracking().Where(item => item.UserId == userId).ToListAsync(cancellationToken);
        var settings = await database.UserSettings.AsNoTracking().SingleOrDefaultAsync(item => item.UserId == userId, cancellationToken);
        var stateByCard = states.ToDictionary(item => item.CardId);
        if (decks.Any(item => item.SyncVersion != 0) || cards.Any(item => item.SyncVersion != 0) ||
            states.Any(item => item.SyncVersion != 0) || settings?.SyncVersion > 0 ||
            reviews.Any(item => !stateByCard.ContainsKey(item.CardId))) throw Inconsistent();
        foreach (var history in reviews.GroupBy(item => item.CardId))
        {
            var saved = stateByCard[history.Key];
            var reviewSystem = decks.Single(item => item.Id == history.First().DeckId).ReviewSystem;
            SchedulerStatePayload? savedScheduler;
            try { savedScheduler = SchedulerSync.Read<SchedulerStatePayload>(saved.SchedulerStateJson); }
            catch (JsonException) { throw Inconsistent(); }
            if (!SchedulerSync.ValidState(savedScheduler) || (savedScheduler?.SchedulerId ?? "leitner") != reviewSystem)
                throw Inconsistent();
            var projected = new CardReviewState();
            var orderedHistory = history.OrderBy(item => item.ReviewedAtUtc).ThenBy(item => item.Id).ToArray();
            foreach (var review in orderedHistory)
            {
                SchedulerSync.Apply(projected, review.Result, review.ReviewedAtUtc, reviewSystem,
                    SchedulerSync.Read<ReviewCalendarPayload>(review.ReviewCalendarJson));
            }
            // A valid legacy projection may include a historical baseline whose events were never stored.
            // It is captured with a watermark by PullAsync, never reset to the available partial history.
            if (saved.TotalReviews > projected.TotalReviews && saved.TotalSuccesses >= projected.TotalSuccesses) continue;
            // Legacy receipt order was not recorded. A known future-clock outlier makes timestamp
            // sorting unable to verify its accepted projection. Preserve it only when event/result
            // counts agree, then let a real new review recover the schedule; never rewrite evidence.
            if (saved.TotalReviews == projected.TotalReviews && saved.TotalSuccesses == projected.TotalSuccesses &&
                history.Any(item => item.ReviewedAtUtc > DateTimeOffset.UtcNow.Add(SchedulerSync.FutureClockTolerance))) continue;
            // An omitted historical offset can change the calendar day by at most one day.
            // Preserve this date-only ambiguity when all other reconstructed state agrees.
            var legacyCalendarDay = orderedHistory[^1].ReviewCalendarJson is null &&
                Math.Abs(saved.DueDate.DayNumber - projected.DueDate.DayNumber) <= 1;
            if (saved.Box != projected.Box || (saved.DueDate != projected.DueDate && !legacyCalendarDay) || saved.LastReviewedAtUtc != projected.LastReviewedAtUtc ||
                saved.TotalReviews != projected.TotalReviews || saved.TotalSuccesses != projected.TotalSuccesses ||
                saved.ConsecutiveSuccesses != projected.ConsecutiveSuccesses || saved.SchedulerStateJson != projected.SchedulerStateJson) throw Inconsistent();
        }

        var now = DateTimeOffset.UtcNow;
        var deviceId = Guid.NewGuid();
        void Record(string type, Guid entityId, string operation, string payload, DateTimeOffset changedAt)
        {
            version = checked(version + 1);
            database.SyncChanges.Add(new SyncChange
            {
                UserId = userId, Version = version, DeviceId = deviceId, ClientChangeId = Guid.NewGuid(),
                ClientChangedAtUtc = changedAt, ServerChangedAtUtc = now, EntityType = type, EntityId = entityId,
                Operation = operation, PayloadJson = payload, Fingerprint = "bootstrap"
            });
        }
        foreach (var deck in decks)
        {
            Record("deck", deck.Id, deck.ArchivedAtUtc is null ? "upsert" : "archive", SyncService.DeckSnapshot(deck), deck.UpdatedAtUtc);
            await database.Decks.Where(item => item.Id == deck.Id && item.UserId == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SyncVersion, version), cancellationToken);
        }
        foreach (var card in cards)
        {
            Record("card", card.Id, card.ArchivedAtUtc is null ? "upsert" : "archive", SyncService.CardSnapshot(card), card.UpdatedAtUtc);
            await database.Cards.Where(item => item.Id == card.Id && item.Deck.UserId == userId && item.Deck.CollectionId == null)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SyncVersion, version), cancellationToken);
        }
        foreach (var review in reviews.OrderBy(item => item.ReviewedAtUtc).ThenBy(item => item.Id))
            Record("reviewEvent", review.Id, "create", JsonSerializer.Serialize(new ReviewEventPayload(review.DeckId,
                review.CardId, review.PreviousBox, review.NewBox, review.Result, review.ReviewedAtUtc, review.StudySessionId,
                SchedulerSync.Read<SchedulerEventPayload>(review.SchedulerJson),
                SchedulerSync.Read<ReviewCalendarPayload>(review.ReviewCalendarJson)),
                SyncValidator.JsonOptions), review.ReviewedAtUtc);
        foreach (var state in states)
        {
            Record("reviewState", state.CardId, "upsert", SyncService.StateSnapshot(state), state.UpdatedAtUtc);
            await database.CardReviewStates.Where(item => item.CardId == state.CardId && item.Card.Deck.UserId == userId && item.Card.Deck.CollectionId == null)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SyncVersion, version), cancellationToken);
        }
        if (settings is not null)
        {
            Record("settings", userId, "upsert", SyncService.SettingsSnapshot(settings), settings.UpdatedAtUtc);
            await database.UserSettings.Where(item => item.UserId == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.SyncVersion, version), cancellationToken);
        }
        if (version > 0)
        {
            await database.SyncHeads.Where(item => item.UserId == userId)
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.Version, version), cancellationToken);
            await database.SaveChangesAsync(cancellationToken);
        }
        return version;
    }

    private static SyncException Inconsistent() => new(
        "Account history requires an authoritative repair before synchronization. Local data must be retained.",
        code: "sync_history_incomplete", statusCode: 409);
}
