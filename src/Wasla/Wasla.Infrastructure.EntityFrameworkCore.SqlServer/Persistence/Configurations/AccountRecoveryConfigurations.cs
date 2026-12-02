using BuildingBlock.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence.Configurations;

internal sealed class AccountRecoveryRequestConfiguration : IWriteEntityConfiguration<AccountRecoveryRequest>
{
    public void ConfigureAggregate(EntityTypeBuilder<AccountRecoveryRequest> builder)
    {
        PatientIdentityConfiguration.Common(builder, "AccountRecoveryRequests");
        builder.Property(x => x.ReplacementMobile).HasMaxLength(11);
        builder.Property(x => x.SubmissionKey).HasMaxLength(100);
        builder.Property(x => x.ResubmissionKey).HasMaxLength(100);
        builder.Property(x => x.CompletionKey).HasMaxLength(100);
        builder.Property(x => x.AccountBinding).HasMaxLength(128);
        builder.Property(x => x.ApplicantName).HasMaxLength(200);
        builder.HasIndex(x => new { x.ReplacementMobile, x.SubmissionKey }).IsUnique();
        builder.HasIndex(x => x.SourceChallengeId).IsUnique();
        builder.HasIndex(x => new { x.AccountId, x.Status });
        builder.HasIndex(x => new { x.Status, x.ExpiresOnUtc });
        builder.HasIndex(x => new { x.Status, x.CreatedOnUtc });
        builder.HasIndex(x => x.AccountId).IsUnique().HasDatabaseName("UX_AccountRecoveryRequests_ApprovedAccount")
            .HasFilter("[AccountId] IS NOT NULL AND [Status] = 3");
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.AccountId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Patient>().WithMany().HasForeignKey(x => x.PatientId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PatientOnboardingChallenge>().WithMany().HasForeignKey(x => x.SourceChallengeId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ReviewedBy).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AccountRecoveryEvidenceConfiguration : IWriteEntityConfiguration<AccountRecoveryEvidence>
{
    public void ConfigureAggregate(EntityTypeBuilder<AccountRecoveryEvidence> builder)
    {
        PatientIdentityConfiguration.Common(builder, "AccountRecoveryEvidence");
        builder.HasIndex(x => new { x.RequestId, x.Revision, x.Type }).IsUnique();
        builder.HasOne<AccountRecoveryRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class AccountRecoveryHistoryConfiguration : IWriteEntityConfiguration<AccountRecoveryHistory>
{
    public void ConfigureAggregate(EntityTypeBuilder<AccountRecoveryHistory> builder)
    {
        PatientIdentityConfiguration.Common(builder, "AccountRecoveryHistory");
        builder.HasIndex(x => new { x.RequestId, x.OccurredOnUtc, x.Id });
        builder.HasOne<AccountRecoveryRequest>().WithMany().HasForeignKey(x => x.RequestId).OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<ApplicationUser>().WithMany().HasForeignKey(x => x.ActorId).OnDelete(DeleteBehavior.Restrict);
    }
}
