using Flashcards.Domain;
using Flashcards.Infrastructure.Persistence;
using Flashcards.Infrastructure.Sync;
using Microsoft.EntityFrameworkCore;

namespace Flashcards.Infrastructure.Subscriptions;

public sealed record SubscriptionInfo(Guid Id, string Plan, string StoredStatus, string Status,
    DateTimeOffset StartsAtUtc, DateTimeOffset ExpiresAtUtc, DateTimeOffset CreatedAtUtc, DateTimeOffset UpdatedAtUtc);
public sealed record LearningUsage(int Decks, int Cards);
public sealed record EntitlementResponse(string CurrentPlan, bool IsActive, DateTimeOffset? StartsAtUtc,
    DateTimeOffset? ExpiresAtUtc, PlanFeatures Features, PlanLimits Limits, bool IsPurchasable,
    bool PurchaseSupported, bool WithinFreeTierLimits, LearningUsage Usage, DateTimeOffset ValidatedAtUtc);
public sealed record SubscriptionResponse(SubscriptionInfo? Subscription, EntitlementResponse Entitlements);

public sealed class EntitlementService(FlashcardsDbContext database, PlanCatalog catalog, TimeProvider clock)
{
    public async Task<SubscriptionResponse> GetAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var subscription = await ActiveRowAsync(userId, cancellationToken) ??
            await database.Subscriptions.AsNoTracking().Where(item => item.UserId == userId)
                .OrderByDescending(item => item.CreatedAtUtc).ThenByDescending(item => item.Id)
                .FirstOrDefaultAsync(cancellationToken);
        var now = clock.GetUtcNow();
        var status = EffectiveStatus(subscription, now);
        var plan = subscription is null ? null : catalog.Find(subscription.Plan);
        var active = status == "Active" && plan?.Limits is not null && plan.Features is not null;
        var usage = await UsageAsync(userId, active, cancellationToken);
        var entitlements = new EntitlementResponse(active ? plan!.Plan : "Free", active,
            subscription?.StartsAtUtc, subscription?.ExpiresAtUtc, active ? plan!.Features! : PlanCatalog.FreeFeatures,
            active ? plan!.Limits! : PlanCatalog.FreeLimits, false, false,
            usage.Cards <= PlanCatalog.FreeLimits.Cards, usage, now);
        return new SubscriptionResponse(subscription is null ? null : new SubscriptionInfo(subscription.Id,
            subscription.Plan.ToString(), subscription.Status.ToString(), status!, subscription.StartsAtUtc,
            subscription.ExpiresAtUtc, subscription.CreatedAtUtc, subscription.UpdatedAtUtc), entitlements);
    }

    public Task EnsureDeckCreationAllowedAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;

    public async Task EnsureCardCreationAllowedAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        await EnsureAllowedAsync(userId, "card", cancellationToken);
    }

    public Task EnsureStudyAllowedAsync(Guid userId, CancellationToken cancellationToken = default) =>
        EnsureAllowedAsync(userId, "study", cancellationToken);

    internal async Task EnsureRestoreAllowedAsync(Guid userId, int addedDecks, int addedCards, CancellationToken cancellationToken)
    {
        if (addedDecks == 0 && addedCards == 0) return;
        var limits = await EffectiveLimitsAsync(userId, cancellationToken);
        var usage = await UsageAsync(userId, limits.Cards == null, cancellationToken);
        if (addedDecks > 0 && limits.Decks is int maximumDecks && usage.Decks + addedDecks > maximumDecks)
            throw new FreeTierLimitException("free_tier_deck_limit", "Restoring these decks would exceed your active deck limit. Existing data is preserved.", limits, usage);
        if (addedCards > 0 && limits.Cards is int maximumCards && usage.Cards + addedCards > maximumCards)
            throw new FreeTierLimitException("free_tier_card_limit", "Restoring these cards would exceed your active card limit. Existing data is preserved.", limits, usage);
        EnsureUsageAllowed(limits, new LearningUsage(usage.Decks + addedDecks, usage.Cards + addedCards), "study");
    }

    public async Task<EntitlementResponse> AuthorizeStudyAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var response = (await GetAsync(userId, cancellationToken)).Entitlements;
        EnsureUsageAllowed(response.Limits, response.Usage, "study");
        return response;
    }

    private async Task EnsureAllowedAsync(Guid userId, string operation, CancellationToken cancellationToken)
    {
        var limits = await EffectiveLimitsAsync(userId, cancellationToken);
        if (limits.Decks is null && limits.Cards is null) return;
        var usage = await UsageAsync(userId, limits.Cards == null, cancellationToken);
        EnsureUsageAllowed(limits, usage, operation);
    }

    private static void EnsureUsageAllowed(PlanLimits limits, LearningUsage usage, string operation)
    {
        if (operation == "card" && limits.Cards is int cardMaximum && usage.Cards >= cardMaximum)
            throw new FreeTierLimitException("free_tier_card_limit", $"The free plan allows {cardMaximum} active cards in total. Existing data is preserved.", limits, usage);
        if (operation == "deck" && limits.Decks is int deckMaximum && usage.Decks >= deckMaximum)
            throw new FreeTierLimitException("free_tier_deck_limit", $"The free plan allows {deckMaximum} active deck. Existing data is preserved.", limits, usage);
        if ((limits.Decks is int decks && usage.Decks > decks) || (limits.Cards is int cards && usage.Cards > cards))
            throw new FreeTierLimitException("free_tier_dataset_limit",
                "Your data exceeds the free plan limits: 120 active cards. Study and new content require Plus or explicitly reducing active data. Viewing, exporting and editing remain available.", limits, usage);
    }

    private Task<Subscription?> ActiveRowAsync(Guid userId, CancellationToken cancellationToken) =>
        database.Subscriptions.AsNoTracking().SingleOrDefaultAsync(item => item.UserId == userId && item.Status == SubscriptionStatus.Active, cancellationToken);

    private async Task<PlanLimits> EffectiveLimitsAsync(Guid userId, CancellationToken cancellationToken)
    {
        var subscription = await ActiveRowAsync(userId, cancellationToken);
        return EffectiveStatus(subscription, clock.GetUtcNow()) == "Active"
            ? catalog.Find(subscription!.Plan).Limits ?? PlanCatalog.FreeLimits
            : PlanCatalog.FreeLimits;
    }

    private async Task<LearningUsage> UsageAsync(Guid userId, bool plus, CancellationToken cancellationToken)
    {
        return
        await database.Users.AsNoTracking().Where(item => item.Id == userId)
            .Select(item => new LearningUsage(
                database.UserDecks.Count(deck => deck.UserId == userId && deck.IsActive && deck.DeletedAtUtc == null && (plus || !deck.Deck.RequiresPlus)),
                database.Cards.Count(card => card.ArchivedAtUtc == null && database.UserDecks.Any(deck => deck.DeckId == card.DeckId && deck.UserId == userId && deck.IsActive && deck.DeletedAtUtc == null && (plus || !deck.Deck.RequiresPlus)))))
            .SingleOrDefaultAsync(cancellationToken) ?? new LearningUsage(0, 0);
    }

    private static string? EffectiveStatus(Subscription? subscription, DateTimeOffset now)
    {
        if (subscription is null) return null;
        if (subscription.Status == SubscriptionStatus.Cancelled) return "Cancelled";
        if (subscription.Status == SubscriptionStatus.Expired || now >= subscription.ExpiresAtUtc) return "Expired";
        if (now < subscription.StartsAtUtc) return "Scheduled";
        if (subscription.Plan == SubscriptionPlan.Full) return "Unavailable";
        return "Active";
    }
}
