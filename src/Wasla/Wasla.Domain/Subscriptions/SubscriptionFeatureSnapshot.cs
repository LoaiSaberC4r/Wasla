using BuildingBlock.Domain.EntitiesHelper;

namespace Wasla.Domain.Subscriptions;

public sealed class SubscriptionFeatureSnapshot : Entity<Guid>
{
    private SubscriptionFeatureSnapshot() { }
    public SubscriptionFeatureSnapshot(Guid id, Guid subscriptionId, Guid featureId, string featureCodeSnapshot, FeatureAccessLevel accessLevel, DateTime createdOnUtc,
        DateTime? effectiveFromUtc = null) : base(id)
    {
        SubscriptionId = subscriptionId;
        FeatureId = featureId;
        FeatureCodeSnapshot = featureCodeSnapshot;
        AccessLevel = accessLevel;
        CreatedOnUtc = createdOnUtc;
        EffectiveFromUtc = effectiveFromUtc;
    }
    public Guid SubscriptionId { get; private set; }
    public Guid FeatureId { get; private set; }
    public string FeatureCodeSnapshot { get; private set; } = "";
    public FeatureAccessLevel AccessLevel { get; private set; }
    public DateTime CreatedOnUtc { get; private set; }
    public DateTime? EffectiveFromUtc { get; private set; }
    public DateTime? EffectiveUntilUtc { get; private set; }
    public void End(DateTime endUtc) => EffectiveUntilUtc ??= endUtc;
}
