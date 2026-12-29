using Flashcards.Domain;

namespace Flashcards.Infrastructure.Subscriptions;

public sealed record PlanLimits(int? Decks, int? Cards);
public sealed record PlanFeatures(bool UnlimitedDecks, bool UnlimitedCards);
public sealed record PlanPrice(int DurationMonths, int PriceToman);
public sealed record PlanDefinition(string Plan, bool IsPurchasable, string UnavailableReason,
    PlanLimits? Limits, PlanFeatures? Features, IReadOnlyList<PlanPrice> Prices);
public sealed record PlanCatalogResponse(string Currency, bool PurchaseSupported, PlanLimits FreeLimits,
    IReadOnlyList<PlanDefinition> Plans);

public sealed class PlanCatalog(MyketSettings? myket = null)
{
    public bool PurchaseSupported => myket?.IsConfigured == true;
    public static readonly PlanLimits FreeLimits = new(null, 120);
    public static readonly PlanFeatures FreeFeatures = new(true, false);
    private static readonly PlanDefinition Plus = new("Plus", false, "payment_provider_not_configured",
        new PlanLimits(null, null), new PlanFeatures(true, true), Array.AsReadOnly(new[]
        {
            new PlanPrice(1, 70000), new PlanPrice(6, 294000), new PlanPrice(12, 420000)
        }));
    private static readonly PlanDefinition Full = new("Full", false, "coming_soon", null, null,
        Array.AsReadOnly(Array.Empty<PlanPrice>()));

    public PlanDefinition Find(SubscriptionPlan plan) => plan switch
    {
        SubscriptionPlan.Plus => Plus with { IsPurchasable = PurchaseSupported,
            UnavailableReason = PurchaseSupported ? "" : Plus.UnavailableReason },
        SubscriptionPlan.Full => Full,
        _ => throw new InvalidOperationException("Unsupported subscription plan.")
    };

    public PlanCatalogResponse Get(bool supportsMyket = true)
    {
        var plus = Find(SubscriptionPlan.Plus);
        if (!supportsMyket && plus.IsPurchasable)
            plus = plus with { IsPurchasable = false, UnavailableReason = "app_update_required" };
        return new("Toman", supportsMyket && PurchaseSupported, FreeLimits, Array.AsReadOnly(new[] { plus, Full }));
    }
}
