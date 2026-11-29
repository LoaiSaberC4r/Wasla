using Wasla.Application.Features.Subscriptions;
using Wasla.Domain.OperatingFinance;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal static class OperatingCommercialCoverage
{
    internal static string Feature(bool salary) => salary ? "SALARY_MANAGEMENT" : "OPERATING_EXPENSES";

    internal static OperatingCommitmentCoverage[]? Prove(Guid revisionId, IEnumerable<Guid> practices,
        IReadOnlyList<SubscriptionReadWindow> windows, bool salary, DateTime effectiveAtUtc, bool currentOnly)
    {
        var proof = new List<OperatingCommitmentCoverage>();
        foreach (var id in practices.Distinct())
        {
            var source = windows.Where(w => w.PracticeId == id && w.FeatureCode == Feature(salary) &&
                    w.AccessLevel == FeatureAccessLevel.Full && w.AllocationId.HasValue && w.SubscriptionId.HasValue &&
                    (!currentOnly || w.Current) && w.Contains(effectiveAtUtc))
                .OrderBy(w => w.AddOnPeriodId.HasValue).ThenByDescending(w => w.StartsAtUtc).FirstOrDefault();
            if (source is null) return null;
            proof.Add(new(revisionId, id, source.AllocationId!.Value, source.SubscriptionId!.Value,
                source.AddOnPeriodId, source.FeatureCode, source.AccessLevel, effectiveAtUtc));
        }
        return proof.Count == 0 ? null : proof.ToArray();
    }
}
