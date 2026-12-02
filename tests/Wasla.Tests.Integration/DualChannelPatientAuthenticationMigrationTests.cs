using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Common;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Tests.Integration;

public sealed class DualChannelPatientAuthenticationMigrationTests
{
    private const string Previous = "20261202091907_WhatsAppFullNotificationIntegration";
    private const string Current = "20261202142415_DualChannelPatientAuthentication";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public void Snapshot_matches_the_model_and_script_contains_filtered_unique_indexes()
    {
        using var db = Context("Server=localhost;Database=ModelOnly;Integrated Security=True;TrustServerCertificate=True");
        Assert.False(db.Database.HasPendingModelChanges());
        var script = db.GetService<IMigrator>().GenerateScript(Previous, Current);
        Assert.Contains("[Email] IS NOT NULL", script, StringComparison.Ordinal);
        Assert.Contains("[VerifiedMobileNumber] IS NOT NULL", script, StringComparison.Ordinal);
        Assert.Contains("UX_AccountRecoveryRequests_ApprovedAccount", script, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", script, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Populated_upgrade_preserves_login_and_links_and_concurrent_mobile_enrollment_has_one_winner()
    {
        var source = Environment.GetEnvironmentVariable("WASLA_SQLSERVER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(source), "Disposable SQL Server configuration required.");
        var connection = new SqlConnectionStringBuilder(source) { InitialCatalog = "WaslaDualAuthMigration_" + Guid.NewGuid().ToString("N") }.ConnectionString;
        await using var db = Context(connection);
        var userId = Guid.NewGuid();
        var patientId = Guid.NewGuid();
        var linkId = Guid.NewGuid();
        var outboxId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        const string originalHash = "synthetic-legacy-password-hash";
        try
        {
            await db.GetService<IMigrator>().MigrateAsync(Previous, Ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [ApplicationUsers] ([Id], [UserName], [Email], [PhoneNumber], [PasswordHash], [UserType], [IsActive],
                    [IsFirstLogin], [PasswordChangedOnUtc], [CreatedOnUtc])
                VALUES ({userId}, N'legacy-patient', N'legacy@example.test', N'01012345678', {originalHash}, 4, 1, 0, {now}, {now});
                INSERT INTO [Patients] ([Id], [NameAr], [DateOfBirth], [Gender], [PhoneNumber], [Email], [CreatedOnUtc])
                VALUES ({patientId}, N'Synthetic legacy patient', '1990-01-01', 1, N'01012345678', N'legacy@example.test', {now});
                INSERT INTO [PatientAccountLinks] ([Id], [ApplicationUserId], [PatientId], [Source], [VerifiedOnUtc], [CreatedOnUtc])
                VALUES ({linkId}, {userId}, {patientId}, 1, {now}, {now});
                INSERT INTO [EmailOutboxMessages] ([Id], [IdempotencyKey], [RecipientEmail], [Subject], [HtmlBody], [TextBody], [Status], [CreatedOnUtc], [AttemptCount])
                VALUES ({outboxId}, N'patient-otp:synthetic', N'legacy@example.test', N'Identity verification', N'legacy-cleartext-code', N'legacy-cleartext-code', 1, {now}, 0);
                """, Ct);
            await db.Database.MigrateAsync(Ct);
            var legacy = await db.ApplicationUsers.AsNoTracking().SingleAsync(Ct);
            Assert.Equal(userId, legacy.Id);
            Assert.Equal(originalHash, legacy.PasswordHash);
            Assert.True(legacy.LegacyPatientEmailLogin);
            Assert.True(legacy.CanLogInByEmail);
            Assert.Null(legacy.EmailVerifiedOnUtc);
            Assert.Null(legacy.VerifiedMobileNumber);
            Assert.Null(legacy.PhoneRevision);
            Assert.Equal(patientId, (await db.PatientAccountLinks.SingleAsync(l => l.Id == linkId, Ct)).PatientId);
            var outbox = await db.EmailOutboxMessages.SingleAsync(m => m.Id == outboxId, Ct);
            Assert.Equal(EmailOutboxStatus.Suppressed, outbox.Status);
            Assert.Empty(outbox.HtmlBody);
            Assert.Null(outbox.TextBody);

            var first = Guid.NewGuid();
            var second = Guid.NewGuid();
            db.ApplicationUsers.Add(ApplicationUser.CreateVerifiedPatient(first, "first", "first@example.test", VerificationChannel.Email,
                "01012345678", "hash-one", now).Value);
            db.ApplicationUsers.Add(ApplicationUser.CreateVerifiedPatient(second, "second", "second@example.test", VerificationChannel.Email,
                "01012345678", "hash-two", now).Value);
            await db.SaveChangesAsync(Ct);
            var outcomes = await Task.WhenAll(EnrollAsync(first, "+201012345678"), EnrollAsync(second, "00201012345678"));
            Assert.Single(outcomes, success => success);
            Assert.Equal(3, await db.ApplicationUsers.AsNoTracking().CountAsync(u => u.PhoneNumber == "01012345678", Ct));
            Assert.Equal(1, await db.ApplicationUsers.AsNoTracking().CountAsync(u => u.VerifiedMobileNumber == "01012345678", Ct));

            db.ApplicationUsers.Add(ApplicationUser.CreateVerifiedPatient(Guid.NewGuid(), "mobile-one", "01112345678", VerificationChannel.WhatsApp,
                "01112345678", "hash-three", now).Value);
            db.ApplicationUsers.Add(ApplicationUser.CreateVerifiedPatient(Guid.NewGuid(), "mobile-two", "01212345678", VerificationChannel.WhatsApp,
                "01212345678", "hash-four", now).Value);
            await db.SaveChangesAsync(Ct);
            Assert.Equal(2, await db.ApplicationUsers.CountAsync(u => u.Email == null && u.UserType == UserType.Patient, Ct));
        }
        finally { await db.Database.EnsureDeletedAsync(Ct); }

        async Task<bool> EnrollAsync(Guid id, string number)
        {
            await using var writer = Context(connection);
            var user = await writer.ApplicationUsers.SingleAsync(u => u.Id == id, Ct);
            Assert.True(user.EstablishPatientCredential(VerificationChannel.WhatsApp, number, now).IsSuccess);
            try { await writer.SaveChangesAsync(Ct); return true; }
            catch (DbUpdateException e) when (e.InnerException is SqlException { Number: 2601 or 2627 }) { return false; }
        }
    }

    private static WaslaDbContext Context(string connection) => new(new DbContextOptionsBuilder<WaslaDbContext>().UseSqlServer(connection).Options);
}
