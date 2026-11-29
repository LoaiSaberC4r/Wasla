using Wasla.Domain.Subscriptions;

namespace Wasla.Domain.OperatingFinance;

public sealed class OperatingCommitmentCoverage
{
    private OperatingCommitmentCoverage() { }

    public OperatingCommitmentCoverage(Guid revisionId, Guid practiceId, Guid allocationId, Guid subscriptionId,
        Guid? addOnPeriodId, string featureCode, FeatureAccessLevel accessLevel, DateTime effectiveAtUtc)
    {
        RevisionId = revisionId;
        PracticeId = practiceId;
        AllocationId = allocationId;
        SubscriptionId = subscriptionId;
        AddOnPeriodId = addOnPeriodId;
        FeatureCode = featureCode;
        AccessLevel = accessLevel;
        EffectiveAtUtc = effectiveAtUtc;
    }

    public Guid RevisionId { get; private set; }
    public Guid PracticeId { get; private set; }
    public Guid AllocationId { get; private set; }
    public Guid SubscriptionId { get; private set; }
    public Guid? AddOnPeriodId { get; private set; }
    public string FeatureCode { get; private set; } = "";
    public FeatureAccessLevel AccessLevel { get; private set; }
    public DateTime EffectiveAtUtc { get; private set; }
}
