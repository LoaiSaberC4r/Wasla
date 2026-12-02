using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using static Wasla.Tests.Integration.Phase17NotificationFixture;

namespace Wasla.Tests.Integration;

public sealed class WhatsAppPilotMigrationTests
{
    private const string Previous = "20261129191439_CommercialReviewRemediation";
    private const string Pilot = "20261201153532_WhatsAppReservationPilot";

    [Fact]
    public void Pilot_migration_is_additive_and_matches_the_current_model()
    {
        using var db = new WaslaDbContext(new DbContextOptionsBuilder<WaslaDbContext>()
            .UseSqlServer("Server=localhost;Database=ModelOnly;Integrated Security=True;TrustServerCertificate=True").Options);
        Assert.False(db.Database.HasPendingModelChanges());
        var sql = db.GetService<IMigrator>().GenerateScript(Previous, Pilot);
        Assert.Contains("CREATE TABLE [WhatsAppOutboxMessages]", sql, StringComparison.Ordinal);
        Assert.Contains("ALTER TABLE [ApplicationUsers] ADD [PhoneRevision] uniqueidentifier NULL", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX [IX_WhatsAppOutboxMessages_LogicalDeliveryKey]", sql, StringComparison.Ordinal);
        Assert.Contains("CREATE UNIQUE INDEX [IX_WhatsAppOutboxMessages_NotificationDeliveryId]", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("INSERT INTO [WhatsAppOutboxMessages]", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Populated_previous_schema_upgrades_with_reservation_and_notification_history_intact()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var ct = TestContext.Current.CancellationToken;
        var id = await ReservationAsync(app, trusted: true);
        await DispatchAsync(app);
        app.Clock.UtcNow = app.Clock.UtcNow.AddHours(2);
        await DispatchAsync(app);
        Assert.Equal(1, await SendEmailsAsync(app));
        await app.WithDbAsync(async db =>
        {
            var link = await db.PatientAccountLinks.SingleAsync(l => l.PatientId == app.PatientId, ct);
            var preference = new NotificationPreference(link.ApplicationUserId, NotificationCategory.AppointmentReminder,
                NotificationChannel.Email, false, "en", app.Clock.UtcNow);
            db.NotificationPreferences.Add(preference);
            await db.SaveChangesAsync(ct);

            var history = await db.Reservations.AsNoTracking().Where(r => r.Id == id).SelectMany(r => r.History).Select(h => h.Id).ToArrayAsync(ct);
            var deliveries = await db.NotificationDeliveries.AsNoTracking().Select(d => d.Id).OrderBy(key => key).ToArrayAsync(ct);
            var email = await db.EmailOutboxMessages.AsNoTracking().SingleAsync(m => m.NotificationDeliveryId != null, ct);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync(Previous, ct);
            await migrator.MigrateAsync(Pilot, ct);

            Assert.Equal(history, await db.Reservations.AsNoTracking().Where(r => r.Id == id).SelectMany(r => r.History).Select(h => h.Id).ToArrayAsync(ct));
            Assert.Equal(deliveries, await db.NotificationDeliveries.AsNoTracking().Select(d => d.Id).OrderBy(key => key).ToArrayAsync(ct));
            Assert.Equal(email.Status, (await db.EmailOutboxMessages.AsNoTracking().SingleAsync(m => m.Id == email.Id, ct)).Status);
            Assert.False((await db.NotificationPreferences.AsNoTracking().SingleAsync(p => p.Id == preference.Id, ct)).Enabled);
            Assert.Null(await db.ApplicationUsers.Where(u => u.Id == link.ApplicationUserId).Select(u => u.PhoneRevision).SingleAsync(ct));
            // The pilot step predates the additional readiness and audit columns in the current model.
            Assert.False(await db.WhatsAppOutboxMessages.AnyAsync(ct));
        });
    }
}
