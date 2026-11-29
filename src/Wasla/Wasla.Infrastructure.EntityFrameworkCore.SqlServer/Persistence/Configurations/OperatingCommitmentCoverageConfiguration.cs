using BuildingBlock.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.OperatingFinance;
using Wasla.Domain.Practices;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Configurations;

internal sealed class OperatingCommitmentCoverageConfiguration : IWriteEntityConfiguration<OperatingCommitmentCoverage>
{
    public void ConfigureAggregate(EntityTypeBuilder<OperatingCommitmentCoverage> b)
    {
        b.ToTable("OperatingCommitmentCoverages");
        b.HasKey(x => new { x.RevisionId, x.PracticeId });
        b.Property(x => x.FeatureCode).HasMaxLength(200);
        b.HasOne<OperatingObligationRevision>().WithMany().HasForeignKey(x => x.RevisionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorPractice>().WithMany().HasForeignKey(x => x.PracticeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeSubscriptionAllocation>().WithMany().HasForeignKey(x => x.AllocationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorSubscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeAddOnPeriod>().WithMany().HasForeignKey(x => x.AddOnPeriodId).OnDelete(DeleteBehavior.Restrict);
    }
}
