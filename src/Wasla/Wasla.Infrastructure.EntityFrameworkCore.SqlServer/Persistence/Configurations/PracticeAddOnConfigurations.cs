using BuildingBlock.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Doctors;
using Wasla.Domain.Practices;
using Wasla.Domain.Security;
using Wasla.Domain.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Configurations;

internal sealed class PracticeAddOnRequestConfiguration : IWriteEntityConfiguration<PracticeAddOnRequest>
{
    public void ConfigureAggregate(EntityTypeBuilder<PracticeAddOnRequest> b)
    {
        b.ToTable("PracticeAddOnRequests");
        b.Property(x => x.Reason).HasMaxLength(2000);
        b.Property(x => x.RowVersion).IsRowVersion();
        b.HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorPractice>().WithMany().HasForeignKey(x => x.PracticeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorSubscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeSubscriptionAllocation>().WithMany().HasForeignKey(x => x.AllocationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RequestedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ReviewedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.Status, x.CreatedOnUtc });
        b.HasIndex(x => new { x.DoctorId, x.PracticeId, x.Status });
        b.Ignore(x => x.SubmittedQuote);
        b.Ignore(x => x.AcceptedQuote);
        b.Ignore(x => x.ConfirmedQuote);
        b.Ignore(x => x.DomainEvents);
    }
}

internal sealed class PracticeAddOnPeriodConfiguration : IWriteEntityConfiguration<PracticeAddOnPeriod>
{
    public void ConfigureAggregate(EntityTypeBuilder<PracticeAddOnPeriod> b)
    {
        b.ToTable("PracticeAddOnPeriods", t =>
        {
            t.UseSqlOutputClause(false);
            t.HasCheckConstraint("CK_PracticeAddOnPeriods_Time",
                "[StartsAtUtc] < [EndsAtUtc] AND [PurchasedDays] > 0 AND ([SupersededAtUtc] IS NULL OR ([StartsAtUtc] <= [SupersededAtUtc] AND [SupersededAtUtc] < [EndsAtUtc]))");
            t.HasCheckConstraint("CK_PracticeAddOnPeriods_Paid",
                "CAST([FullPeriodPrice] AS decimal(18,2)) > 0 AND CAST([CashPaidAmount] AS decimal(18,2)) >= 0 AND CAST([AppliedCreditAmount] AS decimal(18,2)) >= 0 AND CAST([CashPaidAmount] AS decimal(18,2)) + CAST([AppliedCreditAmount] AS decimal(18,2)) <= CAST([FullPeriodPrice] AS decimal(18,2)) AND (CAST([CashPaidAmount] AS decimal(18,2)) = 0 OR [PaymentId] IS NOT NULL)");
        });
        b.Property(x => x.Code).HasMaxLength(100);
        b.Property(x => x.CatalogVersion).HasMaxLength(200);
        b.Property(x => x.Currency).HasMaxLength(3);
        b.Property(x => x.FullPeriodPrice).HasPrecision(18, 2);
        b.Property(x => x.CashPaidAmount).HasPrecision(18, 2);
        b.Property(x => x.AppliedCreditAmount).HasPrecision(18, 2);
        b.Property(x => x.RowVersion).IsRowVersion();
        b.HasOne<DoctorSubscription>().WithMany().HasForeignKey(x => x.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeSubscriptionAllocation>().WithMany().HasForeignKey(x => x.AllocationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeAddOnRequest>().WithMany().HasForeignKey(x => x.PurchaseRequestId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SubscriptionPayment>().WithMany().HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.Restrict);
        b.HasMany(x => x.Features).WithOne().HasForeignKey(x => x.PracticeAddOnPeriodId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.SubscriptionId, x.AllocationId, x.Code }).IsUnique().HasFilter("[SupersededAtUtc] IS NULL");
        b.Ignore(x => x.EffectivePaidAmount);
        b.Ignore(x => x.DomainEvents);
    }
}

internal sealed class PracticeAddOnFeatureConfiguration : IWriteEntityConfiguration<PracticeAddOnFeature>
{
    public void ConfigureAggregate(EntityTypeBuilder<PracticeAddOnFeature> b)
    {
        b.ToTable("PracticeAddOnFeatures");
        b.HasKey(x => new { x.PracticeAddOnPeriodId, x.FeatureId });
        b.Property(x => x.Code).HasMaxLength(200);
        b.HasOne<CommercialFeature>().WithMany().HasForeignKey(x => x.FeatureId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class PracticeAddOnCreditConfiguration : IWriteEntityConfiguration<PracticeAddOnCredit>
{
    public void ConfigureAggregate(EntityTypeBuilder<PracticeAddOnCredit> b)
    {
        b.ToTable("PracticeAddOnCredits", t => t.HasCheckConstraint("CK_PracticeAddOnCredits_Amount",
            "[CalculatedAmount] >= 0 AND [AppliedAmount] >= 0"));
        b.Property(x => x.CalculatedAmount).HasPrecision(28, 12);
        b.Property(x => x.AppliedAmount).HasPrecision(18, 2);
        b.HasOne<PracticeAddOnPeriod>().WithOne().HasForeignKey<PracticeAddOnCredit>(x => x.Id).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeAddOnPeriod>().WithOne().HasForeignKey<PracticeAddOnCredit>(x => x.ReplacementId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<SubscriptionPayment>().WithMany().HasForeignKey(x => x.PaymentId).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => x.OperationId);
    }
}

internal sealed class PracticeAddOnTransferConfiguration : IWriteEntityConfiguration<PracticeAddOnTransfer>
{
    public void ConfigureAggregate(EntityTypeBuilder<PracticeAddOnTransfer> b)
    {
        b.ToTable("PracticeAddOnTransfers");
        b.Property(x => x.RowVersion).IsRowVersion();
        b.HasOne<Doctor>().WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorPractice>().WithMany().HasForeignKey(x => x.PracticeId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<DoctorSubscription>().WithMany().HasForeignKey(x => x.TargetPeriodId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeSubscriptionAllocation>().WithMany().HasForeignKey(x => x.SourceAllocationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<PracticeSubscriptionAllocation>().WithMany().HasForeignKey(x => x.ResultAllocationId).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.RequestedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ConfirmedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ClosedBy).OnDelete(DeleteBehavior.Restrict);
        b.HasIndex(x => new { x.Status, x.CreatedOnUtc });
        b.HasIndex(x => x.PracticeId).IsUnique().HasFilter("[Status] = 1").HasDatabaseName("UX_OnePendingAddOnTransferPerPractice");
        b.HasIndex(x => new { x.DoctorId, x.CreatedOnUtc });
        b.Ignore(x => x.AcceptedQuote);
        b.Ignore(x => x.DomainEvents);
    }
}

internal sealed class SubscriptionPaymentLineConfiguration : IWriteEntityConfiguration<SubscriptionPaymentLine>
{
    public void ConfigureAggregate(EntityTypeBuilder<SubscriptionPaymentLine> b)
    {
        b.ToTable("SubscriptionPaymentLines", t => t.HasCheckConstraint("CK_SubscriptionPaymentLines_Amounts",
            "[CashAmount] >= 0 AND [CreditAmount] >= 0"));
        b.Property(x => x.Code).HasMaxLength(100);
        b.Property(x => x.CashAmount).HasPrecision(18, 2);
        b.Property(x => x.CreditAmount).HasPrecision(18, 2);
        b.HasOne<PracticeAddOnPeriod>().WithOne().HasForeignKey<SubscriptionPaymentLine>(x => x.AddOnPeriodId).OnDelete(DeleteBehavior.Restrict);
    }
}
