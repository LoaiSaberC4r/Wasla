using System.Collections.Concurrent;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Features.Notifications;
using Wasla.Application.Persistence;
using Wasla.Domain.Families;
using Wasla.Domain.Common;
using Wasla.Domain.Doctors;
using Wasla.Domain.Notifications;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;
using Wasla.Infrastructure.WhatsApp;
using static Wasla.Tests.Integration.Phase13ApiFixture;
using static Wasla.Tests.Integration.Phase17NotificationFixture;

namespace Wasla.Tests.Integration;

public sealed class WhatsAppAvailabilityTests
{
    private const string Phone = "+201012345678";
    private const string Deliveries = "/api/v1/admin/notification-deliveries";
    private static readonly string[] SupportedEvents = ["Appointment.ReminderDue", "Reservation.Cancelled", "Reservation.Created",
        "Reservation.Rescheduled", "Reservation.RestoredFromNoShow"];
    private static readonly string[] PreferenceChannels = ["Email", "InApp"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Recipient_destination_reads_stay_flat_and_detect_an_owner_outside_the_batch()
    {
        var reads = new DestinationReads();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: reads);
        await ConfigureWhatsAppAsync(app);
        var id = await ReservationAsync(app);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
        var guard = scope.ServiceProvider.GetRequiredService<WhatsAppDeliveryGuard>();
        var source = await db.NotificationEvents.SingleAsync(e => e.SourceId == id && e.EventType == "Reservation.Created", Ct);
        var first = new NotificationRecipient("first", await PatientUserIdAsync(app), app.PatientId, null);
        var secondId = await db.PatientAccountLinks.Where(l => l.PatientId == app.OtherPatientId).Select(l => l.ApplicationUserId).SingleAsync(Ct);
        var second = first with { LogicalKey = "second", UserId = secondId, PatientId = app.OtherPatientId };
        var wrongPatient = second with { LogicalKey = "wrong-patient", PatientId = app.PatientId };
        const string secondPhone = "01112345679";
        await app.WithDbAsync(async writer =>
        {
            var account = await writer.ApplicationUsers.SingleAsync(u => u.Id == secondId, Ct);
            Assert.True(account.UpdateContactPhone(secondPhone).IsSuccess);
            Assert.True(account.EstablishPatientCredential(VerificationChannel.WhatsApp, secondPhone, app.Clock.UtcNow).IsSuccess);
            await writer.SaveChangesAsync(Ct);
        });

        var checkpoint = reads.Count;
        var single = await guard.DestinationsAsync(source, [first], Ct);
        Assert.Equal(Phone, Assert.Single(single).Value.Phone);
        Assert.Equal(3, reads.Count - checkpoint);

        checkpoint = reads.Count;
        var multiple = await guard.DestinationsAsync(source, [first, second, wrongPatient], Ct);
        Assert.Equal(3, reads.Count - checkpoint);
        Assert.Equal(2, multiple.Count);
        Assert.Equal(single[first], multiple[first]);
        Assert.Equal("+201112345679", multiple[second].Phone);
        Assert.False(multiple.ContainsKey(wrongPatient));

        await app.WithDbAsync(writer => writer.ApplicationUsers.Where(u => u.UserName == "reception")
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PhoneNumber, "0020 (10) 1234-5678"), Ct));
        var remaining = await guard.DestinationsAsync(source, [first, second], Ct);
        Assert.Equal(second, Assert.Single(remaining).Key);
        Assert.Null(await guard.DestinationAsync(source, first, Ct));
    }

    private sealed class DestinationReads : DbCommandInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Count++;
            return new(result);
        }
    }

    [Fact]
    public async Task Starting_provider_defers_without_a_submission_marker_then_sends_to_the_Egyptian_account()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var options = await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app);
        await DispatchAsync(app);
        var sender = new FakeSender { Readiness = WhatsAppReadinessState.Starting };

        Assert.Equal(1, await WorkAsync(app, sender));
        var deferred = Assert.Single(await MessagesAsync(app));
        Assert.Equal(WhatsAppOutboxStatus.Deferred, deferred.Status);
        Assert.Equal("WhatsApp.Readiness.Starting", deferred.FailureCode);
        Assert.Equal(0, deferred.AttemptCount);
        Assert.Null(deferred.LastAttemptAtUtc);
        Assert.Null(deferred.SubmissionStartedAtUtc);
        Assert.Empty(sender.Messages);
        Assert.Equal(0, await WorkAsync(app, sender));
        using var admin = await app.ClientAsync("root");
        var rows = await GetAsync(admin, Deliveries + "?channel=WhatsApp&status=Deferred");
        Assert.Single(rows.GetProperty("items").EnumerateArray());

        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(options.Readiness.InitialRetryDelaySeconds);
        sender.Readiness = WhatsAppReadinessState.Working;
        Assert.Equal(1, await WorkAsync(app, sender));
        Assert.Equal(Phone, Assert.Single(sender.Messages).PhoneNumber);
        var accepted = Assert.Single(await MessagesAsync(app));
        Assert.Equal(WhatsAppOutboxStatus.ProviderAccepted, accepted.Status);
        Assert.Equal(1, accepted.AttemptCount);
    }

    [Fact]
    public async Task Revalidates_phone_revision_after_readiness_deferral()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var options = await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app);
        await DispatchAsync(app);
        var sender = new FakeSender { Readiness = WhatsAppReadinessState.Unavailable };
        await WorkAsync(app, sender);

        await ChangeContactAsync(app, "01112345678");
        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(options.Readiness.InitialRetryDelaySeconds);
        sender.Readiness = WhatsAppReadinessState.Working;
        await WorkAsync(app, sender);
        var row = Assert.Single(await MessagesAsync(app));
        Assert.Equal(WhatsAppOutboxStatus.Suppressed, row.Status);
        Assert.Equal("WhatsApp.RecipientIneligible", row.FailureCode);
        Assert.Null(row.SubmissionStartedAtUtc);
        Assert.Equal(0, row.AttemptCount);
        Assert.Empty(sender.Messages);
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Pilot_upgrade_preserves_unknown_work_and_supports_legacy_formatted_phones()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app);
        await DispatchAsync(app);
        var sender = new FakeSender { Respond = (_, _) => Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Unknown, "WhatsApp.Timeout")) };
        await WorkAsync(app, sender);
        var before = Assert.Single(await MessagesAsync(app));
        var userId = await PatientUserIdAsync(app);
        Guid? expectedRevision = null;
        await app.WithDbAsync(async db =>
        {
            var account = db.ApplicationUsers.Where(u => u.Id == userId);
            expectedRevision = await account.Select(u => u.PhoneRevision).SingleAsync(Ct);
            // Recreate a reservation-pilot account in this disposable database. The historical
            // migration correctly refuses a downgrade that would discard mobile credentials.
            await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.VerifiedMobileNumber, (string?)null)
                .SetProperty(u => u.MobileVerifiedOnUtc, (DateTime?)null), Ct);
            var migrations = db.GetService<IMigrator>();
            await migrations.MigrateAsync("20261201153532_WhatsAppReservationPilot", Ct);
            await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.PhoneNumber, "+20 (10) 1234-5678"), Ct);
            await db.Patients.Where(p => p.Id == app.PatientId)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.PhoneNumber, "0020 10 1234 5678"), Ct);
            await migrations.MigrateAsync(cancellationToken: Ct);
        });

        var after = Assert.Single(await MessagesAsync(app));
        Assert.Equal(before.Id, after.Id);
        Assert.Equal(before.LogicalDeliveryKey, after.LogicalDeliveryKey);
        Assert.Equal(WhatsAppOutboxStatus.Unknown, after.Status);
        Assert.Equal(before.AttemptCount, after.AttemptCount);
        Assert.Equal(0, await WorkAsync(app, sender));
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IPatientIdentityStore>();
        var match = await store.MatchAsync(new(null, "01012345678", null, null), 1, 20, false, Ct);
        Assert.Equal(app.PatientId, Assert.Single(match.Items).Id);
        await app.WithDbAsync(async db =>
        {
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == userId, Ct);
            Assert.Equal(expectedRevision, user.PhoneRevision);
            Assert.True(user.UpdateContactPhone("01012345678").IsSuccess);
            Assert.Equal(expectedRevision, user.PhoneRevision);
            await db.SaveChangesAsync(Ct);
        });
    }

    [Fact]
    public async Task Expanded_capture_admits_pending_doctor_and_first_login_reception_with_exact_bindings()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        await ConfigureWhatsAppAsync(app);
        await app.WithDbAsync(async db =>
        {
            var now = app.Clock.UtcNow;
            var password = await db.ApplicationUsers.Where(u => u.Id == app.DoctorUserId).Select(u => u.PasswordHash).SingleAsync(Ct);
            var user = ApplicationUser.Create(Guid.NewGuid(), "pending-whatsapp-doctor", "pending-whatsapp-doctor@example.test", "01112345678",
                password, UserType.Doctor, false, now).Value;
            var profile = Doctor.Create(Guid.NewGuid(), user.Id, "طبيب", "Doctor", new DateOnly(1985, 1, 1), Gender.Male,
                null, "front", "back", "card", null, app.Today).Value;
            db.AddRange(user, profile, new DoctorStatusHistory(Guid.NewGuid(), profile.Id, null, DoctorApprovalStatus.Pending, null, null, now));
            await db.SaveChangesAsync(Ct);
        });
        using var doctorClient = await app.ClientAsync("doctor");
        using var created = await PostAsync(doctorClient, "/api/v1/doctors/me/receptions", new
        {
            userName = "new-whatsapp-reception", email = "new-whatsapp-reception@example.test", phoneNumber = "01212345678",
            temporaryPassword = "SyntheticLogin123!", nameAr = "الاستقبال"
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        await DispatchAsync(app);
        await DispatchAsync(app);
        var rows = await MessagesAsync(app);
        Assert.Equal(2, rows.Length);
        Assert.Contains(rows, row => row.TemplateCode == EmailTemplateKeys.DoctorRegistrationReceived && row.PhoneNumber == "+201112345678");
        Assert.Contains(rows, row => row.TemplateCode == EmailTemplateKeys.ReceptionAccountCreated && row.PhoneNumber == "+201212345678");
        var createdAccount = await JsonAsync(created);
        await app.WithDbAsync(async db =>
        {
            var receptionUser = createdAccount.GetProperty("applicationUserId").GetGuid();
            var delivery = await db.NotificationDeliveries.SingleAsync(d => d.TemplateCode == EmailTemplateKeys.ReceptionAccountCreated, Ct);
            Assert.Equal(receptionUser, delivery.RecipientApplicationUserId);
        });
        var sender = new FakeSender();
        await WorkAsync(app, sender);
        Assert.Equal(2, sender.Messages.Count);
        Assert.All(sender.Messages, message => Assert.DoesNotContain("new-whatsapp-reception", message.Text, StringComparison.Ordinal));
        Assert.All(sender.Messages, message => Assert.DoesNotContain("SyntheticLogin123!", message.Text, StringComparison.Ordinal));
        Assert.All(await MessagesAsync(app), row => Assert.Equal(WhatsAppOutboxStatus.ProviderAccepted, row.Status));
        await app.WithDbAsync(async db => Assert.False(await db.NotificationDeliveries.AnyAsync(d =>
            d.Channel != NotificationChannel.WhatsApp && (d.TemplateCode == EmailTemplateKeys.DoctorRegistrationReceived ||
                d.TemplateCode == EmailTemplateKeys.ReceptionAccountCreated), Ct)));
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Reservation_lifecycle_reuses_durable_events_and_concurrent_workers_send_each_delivery_once()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        await ConfigureWhatsAppAsync(app);
        var patientUserId = await PatientUserIdAsync(app);
        await app.WithDbAsync(async db =>
        {
            var patientRecord = await db.Patients.SingleAsync(p => p.Id == app.PatientId, Ct);
            Assert.True(patientRecord.UpdateProfile(patientRecord.NameAr, patientRecord.NameEn, patientRecord.PhoneNumber, "patient@example.test").IsSuccess);
            await TrustEmailAsync(db, patientUserId, app.Clock.UtcNow);
            await db.SaveChangesAsync(Ct);
        });
        using var patient = await app.ClientAsync("patient");
        var key = Guid.NewGuid().ToString("N");
        var booking = SubscriptionReservationCapabilityTests.Booking(app);
        using var created = await PostAsync(patient, "/api/v1/reservations", booking, key);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("reservationId").GetGuid();
        using var replay = await PostAsync(patient, "/api/v1/reservations", booking, key);
        Assert.Equal(HttpStatusCode.Created, replay.StatusCode);
        Assert.Equal(id, (await JsonAsync(replay)).GetProperty("reservationId").GetGuid());
        var sender = new FakeSender();
        await Task.WhenAll(DispatchAsync(app), DispatchAsync(app));
        await Task.WhenAll(WorkAsync(app, sender), WorkAsync(app, sender));

        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(1);
        await MutateAsync(app, id, r => Reschedule(app, r));
        await DispatchAsync(app);
        await WorkAsync(app, sender);

        await app.WithDbAsync(async db =>
        {
            var due = await (from i in db.NotificationIntents
                             join e in db.NotificationEvents on i.NotificationEventId equals e.Id
                             where e.SourceId == id && e.EventType == "Appointment.ReminderDue" && i.Status == NotificationIntentStatus.Scheduled
                             select i.DueAtUtc).SingleAsync(Ct);
            app.Clock.UtcNow = DateTime.SpecifyKind(due, DateTimeKind.Utc);
        });
        await DispatchAsync(app);
        await WorkAsync(app, sender);

        await MutateAsync(app, id, r => Assert.True(r.MarkNoShow(null, app.Clock.UtcNow).IsSuccess));
        await MutateAsync(app, id, r => Assert.True(r.RestoreFromNoShow(app.DoctorUserId, app.Clock.UtcNow).IsSuccess));
        await DispatchAsync(app);
        await WorkAsync(app, sender);
        await MutateAsync(app, id, r => Cancel(app, r));
        await DispatchAsync(app);
        await WorkAsync(app, sender);

        Assert.Equal(5, sender.Messages.Count);
        await app.WithDbAsync(async db =>
        {
            var rows = await (from w in db.WhatsAppOutboxMessages
                              join d in db.NotificationDeliveries on w.NotificationDeliveryId equals d.Id
                              join i in db.NotificationIntents on d.NotificationIntentId equals i.Id
                              join e in db.NotificationEvents on d.NotificationEventId equals e.Id
                              where e.SourceId == id
                              select new { w, d, i, e }).ToArrayAsync(Ct);
            Assert.Equal(SupportedEvents, rows.Select(r => r.e.EventType).OrderBy(x => x, StringComparer.Ordinal));
            Assert.All(rows, row =>
            {
                Assert.Equal(NotificationChannel.WhatsApp, row.d.Channel);
                Assert.Equal(NotificationIntentStatus.Dispatched, row.i.Status);
                Assert.Equal(row.d.LogicalDeliveryKey, row.w.LogicalDeliveryKey);
                Assert.Equal(WhatsAppOutboxStatus.ProviderAccepted, row.w.Status);
                Assert.Equal(1, row.w.AttemptCount);
                Assert.NotNull(row.w.SubmissionStartedAtUtc);
                Assert.Null(row.w.PhoneNumber);
                Assert.Null(row.w.MessageText);
            });
            Assert.True(await db.UserNotifications.AnyAsync(n => n.EventType == "Reservation.Created", Ct));
            Assert.True(await db.EmailOutboxMessages.AnyAsync(m => m.NotificationDeliveryId == null, Ct));
            Assert.True(await db.EmailOutboxMessages.AnyAsync(m => m.NotificationDeliveryId != null, Ct));
            Assert.Single(await db.NotificationEvents.Where(e => e.SourceId == id && e.EventType == "Reservation.Created").ToArrayAsync(Ct));
        });
        var preferences = await GetAsync(patient, "/api/v1/notifications/me/preferences");
        var items = preferences.GetProperty("preferences").EnumerateArray().ToArray();
        Assert.Equal(4, items.Length);
        Assert.All(items, item => Assert.Contains(item.GetProperty("channel").GetString(), PreferenceChannels));
        using var unsupported = await patient.PutAsJsonAsync("/api/v1/notifications/me/preferences", new
        {
            preferredLanguage = "en", rowVersion = preferences.GetProperty("rowVersion").GetString(),
            preferences = new[] { new { category = "AppointmentReminder", channel = "WhatsApp", enabled = true } }
        }, Ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unsupported.StatusCode);
    }

    [Theory]
    [InlineData("invalid-phone", false)]
    [InlineData("binding", false)]
    [InlineData("unverified", false)]
    [InlineData("shared", false)]
    [InlineData("historical", false)]
    [InlineData("invalid-config", false)]
    [InlineData("disabled", false)]
    [InlineData("phone-mismatch", false)]
    [InlineData("verified", true)]
    public async Task Dispatch_requires_a_current_unambiguous_account_and_verified_mobile(string change, bool admitted)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        var options = await ConfigureWhatsAppAsync(app, verifyMobile: change != "unverified");
        var id = await ReservationAsync(app, trusted: true);
        switch (change)
        {
            case "invalid-phone":
                var account = await PatientUserIdAsync(app);
                await app.WithDbAsync(db => db.ApplicationUsers.Where(u => u.Id == account)
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.PhoneNumber, "invalid number"), Ct));
                break;
            case "binding":
                await app.WithDbAsync(db => db.PatientAccountLinks.Where(l => l.PatientId == app.PatientId).ExecuteDeleteAsync(Ct));
                break;
            case "shared":
                await app.WithDbAsync(db => db.ApplicationUsers.Where(u => u.UserName == "reception")
                    .ExecuteUpdateAsync(s => s.SetProperty(u => u.PhoneNumber, "0020 (10) 1234-5678"), Ct));
                break;
            case "historical":
                app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(2);
                options.Activation.ActivatedAtUtc = app.Clock.UtcNow;
                break;
            case "invalid-config": options.BaseUrl = "http://insecure.example.test"; break;
            case "disabled": options.Enabled = false; break;
            case "phone-mismatch": await ChangeContactAsync(app, "+201012345679"); break;
        }
        await DispatchAsync(app);
        Assert.Equal(admitted ? 1 : 0, (await MessagesAsync(app)).Length);
        if (change != "binding")
            await app.WithDbAsync(async db => Assert.True(await db.NotificationDeliveries.AnyAsync(d =>
                d.Channel == NotificationChannel.InApp && db.NotificationEvents.Any(e => e.SourceId == id && e.Id == d.NotificationEventId), Ct)));
        if (change != "historical") return;

        app.Clock.UtcNow = app.Clock.UtcNow.AddHours(2);
        await DispatchAsync(app);
        Assert.Empty(await MessagesAsync(app));
        await app.WithDbAsync(async db => Assert.True(await db.EmailOutboxMessages.AnyAsync(m => m.NotificationDeliveryId != null, Ct)));
    }

    [Theory]
    [InlineData("verified-mobile")]
    [InlineData("verified-mobile-reverted")]
    [InlineData("phone")]
    [InlineData("phone-reverted")]
    [InlineData("deactivation")]
    [InlineData("cancelled")]
    [InlineData("disabled")]
    [InlineData("reactivated")]
    public async Task Send_time_suppression_uses_current_eligibility(string change)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        var options = await ConfigureWhatsAppAsync(app);
        var id = await ReservationAsync(app);
        await DispatchAsync(app);
        var queued = Assert.Single(await MessagesAsync(app));
        switch (change)
        {
            case "verified-mobile": await ChangeVerifiedMobileAsync(app, "+201012345679"); break;
            case "verified-mobile-reverted":
                await ChangeVerifiedMobileAsync(app, "+201012345679");
                await ChangeVerifiedMobileAsync(app, Phone);
                break;
            case "phone": await ChangeContactAsync(app, "+201012345679"); break;
            case "phone-reverted":
                await ChangeContactAsync(app, "+201012345679");
                await ChangeContactAsync(app, Phone);
                break;
            case "deactivation":
                var userId = await PatientUserIdAsync(app);
                await app.WithDbAsync(async db =>
                {
                    var user = await db.ApplicationUsers.SingleAsync(u => u.Id == userId, Ct);
                    user.Deactivate();
                    await db.SaveChangesAsync(Ct);
                });
                break;
            case "cancelled": await MutateAsync(app, id, r => Cancel(app, r)); break;
            case "disabled": options.Enabled = false; break;
            case "reactivated":
                app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(1);
                options.Activation.ActivatedAtUtc = app.Clock.UtcNow;
                break;
        }
        var sender = new FakeSender();
        await WorkAsync(app, sender);
        Assert.Empty(sender.Messages);
        var result = Assert.Single(await MessagesAsync(app));
        Assert.Equal(queued.Id, result.Id);
        Assert.Equal(change == "disabled" ? WhatsAppOutboxStatus.Pending : WhatsAppOutboxStatus.Suppressed, result.Status);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reminder_is_suppressed_after_expiration_or_a_new_appointment_revision(bool rescheduled)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        await ConfigureWhatsAppAsync(app);
        var id = await ReservationAsync(app);
        await DispatchAsync(app);
        await WorkAsync(app, new FakeSender());
        app.Clock.UtcNow = app.Clock.UtcNow.AddHours(2);
        await DispatchAsync(app);
        if (rescheduled) await MutateAsync(app, id, r => Reschedule(app, r));
        else app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(16);

        var sender = new FakeSender();
        await WorkAsync(app, sender);
        Assert.Empty(sender.Messages);
        Assert.Equal(WhatsAppOutboxStatus.Suppressed, Assert.Single(await MessagesAsync(app), m => m.TemplateCode == "Appointment.ReminderDue").Status);
    }

    [Fact]
    public async Task Revoked_family_operational_authority_suppresses_already_queued_work()
    {
        await using var family = await Phase16FamilyFixture.CreateAsync(adultRole: FamilyMemberRole.LegalGuardian);
        var app = family.App;
        await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app, patientId: family.ChildId);
        await DispatchAsync(app);
        Assert.Single(await MessagesAsync(app));
        await app.WithDbAsync(async db =>
        {
            var admin = await db.ApplicationUsers.SingleAsync(u => u.UserName == "admin", Ct);
            var proof = await db.Set<ParentChildOperationalAuthority>().SingleAsync(p => p.ChildPatientId == family.ChildId && p.ParentPatientId == app.PatientId, Ct);
            proof.Revoke(admin.Id, app.Clock.UtcNow, "Synthetic authority revocation");
            await db.SaveChangesAsync(Ct);
        });
        var sender = new FakeSender();
        await WorkAsync(app, sender);
        Assert.Empty(sender.Messages);
        Assert.Equal(WhatsAppOutboxStatus.Suppressed, Assert.Single(await MessagesAsync(app)).Status);
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Dispatcher_rollback_leaves_no_sendable_work_then_retries_atomically()
    {
        var interceptor = new RejectWhatsAppSave();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: interceptor);
        await ConfigureWhatsAppAsync(app);
        var id = await ReservationAsync(app);
        interceptor.Reject = true;
        await DispatchAsync(app);
        Assert.Empty(await MessagesAsync(app));
        await app.WithDbAsync(async db =>
        {
            var source = await db.NotificationEvents.SingleAsync(e => e.SourceId == id && e.EventType == "Reservation.Created", Ct);
            Assert.False(await db.NotificationDeliveries.AnyAsync(d => d.NotificationEventId == source.Id, Ct));
            Assert.Equal(NotificationIntentStatus.Scheduled, (await db.NotificationIntents.SingleAsync(i => i.NotificationEventId == source.Id, Ct)).Status);
        });
        interceptor.Reject = false;
        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(1);
        await DispatchAsync(app);
        Assert.Single(await MessagesAsync(app));
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Lease_recovery_distinguishes_pre_submission_from_interrupted_external_work()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var options = await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app);
        await DispatchAsync(app);
        await app.WithDbAsync(async db => await db.WhatsAppOutboxMessages.ExecuteUpdateAsync(s => s
            .SetProperty(m => m.Status, WhatsAppOutboxStatus.Processing).SetProperty(m => m.ProcessingToken, Guid.NewGuid())
            .SetProperty(m => m.LeaseUntilUtc, app.Clock.UtcNow.AddSeconds(-1)).SetProperty(m => m.AttemptCount, 1), Ct));

        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var sender = new FakeSender
        {
            Respond = (db, ct) =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                Assert.Null(System.Transactions.Transaction.Current);
                cancelled.Cancel();
                return Task.FromCanceled<WhatsAppSubmission>(ct);
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorkAsync(app, sender, cancelled.Token));
        var interrupted = Assert.Single(await MessagesAsync(app));
        Assert.Equal(2, interrupted.AttemptCount);
        Assert.NotNull(interrupted.SubmissionStartedAtUtc);
        Assert.Equal(WhatsAppOutboxStatus.Processing, interrupted.Status);
        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(options.Outbox.ClaimLeaseSeconds + 1);
        await Task.WhenAll(WorkAsync(app, sender), WorkAsync(app, sender));
        var recovered = Assert.Single(await MessagesAsync(app));
        Assert.Equal(WhatsAppOutboxStatus.Unknown, recovered.Status);
        Assert.Equal("WhatsApp.SubmissionInterrupted", recovered.FailureCode);
        Assert.Single(sender.Messages);
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Reservation_mutation_can_commit_while_waiting_for_the_provider_response()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        await ConfigureWhatsAppAsync(app);
        var id = await ReservationAsync(app);
        await DispatchAsync(app);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new FakeSender
        {
            Respond = async (db, ct) =>
            {
                Assert.Null(db.Database.CurrentTransaction);
                entered.SetResult();
                await release.Task.WaitAsync(ct);
                return new(WhatsAppSubmissionStatus.Accepted, ProviderMessageId: "3EB0A2");
            }
        };
        var work = WorkAsync(app, sender);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(20), Ct);
            await MutateAsync(app, id, r => Cancel(app, r)).WaitAsync(TimeSpan.FromSeconds(10), Ct);
        }
        finally
        {
            release.TrySetResult();
            await work;
        }
        Assert.Equal(WhatsAppOutboxStatus.ProviderAccepted, Assert.Single(await MessagesAsync(app)).Status);
    }

    [Fact]
    public async Task Administrative_retry_rejects_a_replaced_verified_mobile_even_after_it_changes_back()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        await ConfigureWhatsAppAsync(app);
        await ReservationAsync(app);
        await DispatchAsync(app);
        var sender = new FakeSender
        {
            Respond = (_, _) => Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.Rejected"))
        };
        await WorkAsync(app, sender);
        Assert.Equal(WhatsAppOutboxStatus.Failed, Assert.Single(await MessagesAsync(app)).Status);

        await ChangeVerifiedMobileAsync(app, "01112345678");
        await ChangeVerifiedMobileAsync(app, Phone);
        using var admin = await app.ClientAsync("root");
        var list = await GetAsync(admin, Deliveries + "?channel=WhatsApp&status=Failed");
        var delivery = Assert.Single(list.GetProperty("items").EnumerateArray());
        var id = delivery.GetProperty("id").GetGuid();
        using var retry = await PostAsync(admin, $"{Deliveries}/{id}/retry",
            new { reason = "Synthetic retry investigation", rowVersion = delivery.GetProperty("rowVersion").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        Assert.Equal(WhatsAppOutboxStatus.Failed, Assert.Single(await MessagesAsync(app)).Status);
        await app.WithDbAsync(async db => Assert.True(await db.NotificationAudits.AnyAsync(a =>
            a.DeliveryId == id && a.Action == "DeliveryRetryDenied" && a.OutcomeCode == "WhatsApp.RecipientIneligible", Ct)));
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Retry_is_bounded_audited_versioned_and_never_retries_unknown_outcomes()
    {
        await using var app = await Phase14MedicationApiTests.CreateAsync(sql: true);
        var options = await ConfigureWhatsAppAsync(app);
        options.Outbox.MaxAttempts = 2;
        await ReservationAsync(app);
        await DispatchAsync(app);
        var sender = new FakeSender
        {
            Respond = (_, _) => Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.TransientRejection, "WhatsApp.RateLimited"))
        };
        await WorkAsync(app, sender);
        var pending = Assert.Single(await MessagesAsync(app));
        Assert.Equal(WhatsAppOutboxStatus.Pending, pending.Status);
        Assert.Equal(app.Clock.UtcNow.AddSeconds(options.Outbox.InitialRetryDelaySeconds), pending.NextAttemptAtUtc);
        Assert.Null(pending.SubmissionStartedAtUtc);
        Assert.Equal(0, await WorkAsync(app, sender));
        app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(options.Outbox.InitialRetryDelaySeconds);
        await WorkAsync(app, sender);
        Assert.Equal(WhatsAppOutboxStatus.Failed, Assert.Single(await MessagesAsync(app)).Status);

        using var admin = await app.ClientAsync("admin");
        using var patient = await app.ClientAsync("patient");
        var list = await GetAsync(admin, Deliveries + "?channel=WhatsApp&status=Failed");
        var delivery = Assert.Single(list.GetProperty("items").EnumerateArray());
        var id = delivery.GetProperty("id").GetGuid();
        Assert.Equal(2, delivery.GetProperty("attemptCount").GetInt32());
        Assert.Equal("WhatsApp.RateLimited", delivery.GetProperty("failureCode").GetString());
        Assert.DoesNotContain(Phone, delivery.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("messageText", delivery.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var body = new { reason = "Synthetic retry investigation", rowVersion = delivery.GetProperty("rowVersion").GetString() };
        using var forbidden = await PostAsync(patient, $"{Deliveries}/{id}/retry", body);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);

        var results = await Task.WhenAll(PostAsync(admin, $"{Deliveries}/{id}/retry", body), PostAsync(admin, $"{Deliveries}/{id}/retry", body));
        try
        {
            Assert.Single(results, result => result.StatusCode == HttpStatusCode.NoContent);
            Assert.Single(results, result => result.StatusCode == HttpStatusCode.Conflict);
        }
        finally { foreach (var result in results) result.Dispose(); }

        sender.Respond = (_, _) => Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Unknown, "WhatsApp.Timeout"));
        await WorkAsync(app, sender);
        var unknownList = await GetAsync(admin, Deliveries + "?channel=WhatsApp&status=Unknown");
        var unknown = Assert.Single(unknownList.GetProperty("items").EnumerateArray());
        Assert.False(unknown.GetProperty("retryEligible").GetBoolean());
        using var unknownRetry = await PostAsync(admin, $"{Deliveries}/{id}/retry", new
        {
            reason = "Synthetic incident",
            rowVersion = unknown.GetProperty("rowVersion").GetString()
        });
        Assert.Equal(HttpStatusCode.Conflict, unknownRetry.StatusCode);
        Assert.Equal(0, await WorkAsync(app, sender));
        Assert.Equal(3, sender.Messages.Count);
        await app.WithDbAsync(async db =>
        {
            var retry = Assert.Single(await db.NotificationAudits.Where(a => a.DeliveryId == id && a.Action == "DeliveryRetryAccepted").ToArrayAsync(Ct));
            var completed = Assert.Single(await db.NotificationAudits.Where(a => a.DeliveryId == id && a.Action == "DeliveryRetryUnknown").ToArrayAsync(Ct));
            Assert.Equal(retry.ActorApplicationUserId, completed.ActorApplicationUserId);
            Assert.Equal(retry.Id.ToString("N"), completed.Reason);
            Assert.Equal(2, await db.NotificationAudits.CountAsync(a => a.DeliveryId == id && a.Action == "DeliveryRetryDenied", Ct));
        });
    }

    internal static async Task<WhatsAppOptions> ConfigureWhatsAppAsync(Phase13ApiFixture app, bool verifyMobile = true)
    {
        await ChangeContactAsync(app, Phone);
        if (verifyMobile) await ChangeVerifiedMobileAsync(app, Phone);
        var options = app.Services.GetRequiredService<IOptionsMonitor<WhatsAppOptions>>().CurrentValue;
        options.Enabled = true;
        options.Provider = "WAHA";
        options.ApiKey = "synthetic-test-key";
        options.BaseUrl = "https://waha.example.test";
        options.Activation.ActivatedAtUtc = app.Clock.UtcNow.AddSeconds(-1);
        app.Services.GetRequiredService<IOptions<NotificationOptions>>().Value.OwnReservationEmails = false;
        return options;
    }

    private static async Task<Guid> PatientUserIdAsync(Phase13ApiFixture app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
        return await db.PatientAccountLinks.Where(l => l.PatientId == app.PatientId).Select(l => l.ApplicationUserId).SingleAsync(Ct);
    }

    private static async Task ChangeContactAsync(Phase13ApiFixture app, string phone)
    {
        var userId = await PatientUserIdAsync(app);
        await app.WithDbAsync(async db =>
        {
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == userId, Ct);
            Assert.True(user.UpdateContactPhone(phone).IsSuccess);
            await db.SaveChangesAsync(Ct);
        });
    }

    private static async Task ChangeVerifiedMobileAsync(Phase13ApiFixture app, string phone)
    {
        var userId = await PatientUserIdAsync(app);
        await app.WithDbAsync(async db =>
        {
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == userId, Ct);
            Assert.True(user.EstablishPatientCredential(VerificationChannel.WhatsApp, phone, app.Clock.UtcNow).IsSuccess);
            await db.SaveChangesAsync(Ct);
        });
    }

    private static Task MutateAsync(Phase13ApiFixture app, Guid id, Action<Reservation> mutate) => app.WithDbAsync(async db =>
    {
        mutate(await db.Reservations.Include(r => r.History).SingleAsync(r => r.Id == id, Ct));
        await db.SaveChangesAsync(Ct);
    });

    private static void Reschedule(Phase13ApiFixture app, Reservation r)
    {
        var local = r.ScheduledLocalDateTime.AddHours(2);
        Assert.True(r.Reschedule(r.ScheduledStartUtc.AddHours(2), local, DateOnly.FromDateTime(local), 20, r.TimeZoneIdSnapshot,
            ReservationActionInitiator.Doctor, app.DoctorUserId, true, "Synthetic consent", app.Clock.UtcNow).IsSuccess);
    }

    private static void Cancel(Phase13ApiFixture app, Reservation r) => Assert.True(r.Cancel(
        ReservationCancellationInitiator.Patient, ReservationActionInitiator.Patient, r.CreatedByApplicationUserId,
        ReservationCancellationReasons.PatientChangedPlans, "PRIVATE_CANCEL_COMMENT", app.Clock.UtcNow).IsSuccess);

    private static async Task<WhatsAppOutboxMessage[]> MessagesAsync(Phase13ApiFixture app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<WaslaDbContext>().WhatsAppOutboxMessages.AsNoTracking().ToArrayAsync(Ct);
    }

    internal static async Task<int> WorkAsync(Phase13ApiFixture app, FakeSender sender, CancellationToken? cancellationToken = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<WaslaDbContext>();
        var provider = new BoundSender(sender, db);
        var processor = new WhatsAppOutboxProcessor(db, services.GetRequiredService<WhatsAppDeliveryGuard>(),
            services.GetRequiredService<WhatsAppConfiguration>(), provider, app.Clock, NullLogger<WhatsAppOutboxProcessor>.Instance, provider);
        return await processor.ProcessBatchAsync(cancellationToken ?? Ct);
    }

    internal sealed class FakeSender
    {
        public WhatsAppReadinessState Readiness { get; set; } = WhatsAppReadinessState.Working;
        public ConcurrentQueue<WhatsAppMessage> Messages { get; } = new();
        public Func<WaslaDbContext, CancellationToken, Task<WhatsAppSubmission>> Respond { get; set; } = (_, _) =>
            Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Accepted, ProviderMessageId: "3EB0A1"));
    }

    private sealed class BoundSender(FakeSender sender, WaslaDbContext db) : IWhatsAppSender, IWhatsAppReadinessProbe
    {
        public Task<WhatsAppReadiness> CheckAsync(WhatsAppOptions options, CancellationToken cancellationToken)
        {
            Assert.Null(db.Database.CurrentTransaction);
            return Task.FromResult(new WhatsAppReadiness(sender.Readiness));
        }

        public Task<WhatsAppSubmission> SendAsync(WhatsAppMessage message, WhatsAppOptions options, CancellationToken cancellationToken)
        {
            sender.Messages.Enqueue(message);
            return sender.Respond(db, cancellationToken);
        }
    }

    private sealed class RejectWhatsAppSave : SaveChangesInterceptor
    {
        public bool Reject { get; set; }
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Reject && eventData.Context!.ChangeTracker.Entries<WhatsAppOutboxMessage>().Any(e => e.State == EntityState.Added))
                throw new InvalidOperationException("Synthetic persistence failure");
            return ValueTask.FromResult(result);
        }
    }
}
