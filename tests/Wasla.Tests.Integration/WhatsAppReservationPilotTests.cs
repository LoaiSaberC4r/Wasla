using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Families;
using Wasla.Domain.Notifications;
using Wasla.Domain.Reservations;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;
using Wasla.Infrastructure.WhatsApp;
using static Wasla.Tests.Integration.Phase13ApiFixture;
using static Wasla.Tests.Integration.Phase17NotificationFixture;

namespace Wasla.Tests.Integration;

public sealed class WhatsAppReservationPilotTests
{
    private const string Phone = "+12025550100";
    private const string Deliveries = "/api/v1/admin/notification-deliveries";
    private static readonly string[] SupportedEvents = ["Appointment.ReminderDue", "Reservation.Cancelled", "Reservation.Created",
        "Reservation.Rescheduled", "Reservation.RestoredFromNoShow"];
    private static readonly string[] PreferenceChannels = ["Email", "InApp"];
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Reservation_lifecycle_reuses_durable_events_and_concurrent_workers_send_each_delivery_once()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var pilot = await ConfigurePilotAsync(app);
        await app.WithDbAsync(async db =>
        {
            var patientRecord = await db.Patients.SingleAsync(p => p.Id == app.PatientId, Ct);
            Assert.True(patientRecord.UpdateProfile(patientRecord.NameAr, patientRecord.NameEn, patientRecord.PhoneNumber, "patient@example.test").IsSuccess);
            await TrustEmailAsync(db, pilot.Pilot.Allowlist[0].ApplicationUserId, app.Clock.UtcNow);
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
    [InlineData("unlisted", false)]
    [InlineData("binding", false)]
    [InlineData("unverified", false)]
    [InlineData("no-consent", false)]
    [InlineData("historical", false)]
    [InlineData("invalid-config", false)]
    [InlineData("disabled", false)]
    [InlineData("phone-mismatch", false)]
    [InlineData("approved", true)]
    public async Task Pilot_admission_limits_delivery_to_current_approved_identities(string change, bool admitted)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        var options = await ConfigurePilotAsync(app);
        var id = await ReservationAsync(app, trusted: true);
        var entry = options.Pilot.Allowlist[0];
        switch (change)
        {
            case "unlisted": options.Pilot.Allowlist = []; break;
            case "binding": entry.PatientId = app.OtherPatientId; break;
            case "unverified": entry.OwnershipVerified = false; break;
            case "no-consent": entry.ConsentGranted = false; break;
            case "historical":
                app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(2);
                options.Pilot.ActivatedAtUtc = app.Clock.UtcNow;
                break;
            case "invalid-config": options.BaseUrl = "http://insecure.example.test"; break;
            case "disabled": options.Enabled = false; break;
            case "phone-mismatch": entry.PhoneNumber = "+12025550101"; break;
        }
        await DispatchAsync(app);
        Assert.Equal(admitted ? 1 : 0, (await MessagesAsync(app)).Length);
        await app.WithDbAsync(async db => Assert.True(await db.NotificationDeliveries.AnyAsync(d =>
            d.Channel == NotificationChannel.InApp && db.NotificationEvents.Any(e => e.SourceId == id && e.Id == d.NotificationEventId), Ct)));
        if (change != "historical") return;

        app.Clock.UtcNow = app.Clock.UtcNow.AddHours(2);
        await DispatchAsync(app);
        Assert.Empty(await MessagesAsync(app));
        await app.WithDbAsync(async db => Assert.True(await db.EmailOutboxMessages.AnyAsync(m => m.NotificationDeliveryId != null, Ct)));
    }

    [Theory]
    [InlineData("consent")]
    [InlineData("phone")]
    [InlineData("phone-reverted")]
    [InlineData("deactivation")]
    [InlineData("cancelled")]
    [InlineData("disabled")]
    [InlineData("reactivated")]
    public async Task Send_time_suppression_uses_current_eligibility(string change)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        var options = await ConfigurePilotAsync(app);
        var id = await ReservationAsync(app);
        await DispatchAsync(app);
        var queued = Assert.Single(await MessagesAsync(app));
        switch (change)
        {
            case "consent": options.Pilot.Allowlist[0].ConsentGranted = false; break;
            case "phone": await ChangeContactAsync(app, "+12025550101"); break;
            case "phone-reverted":
                await ChangeContactAsync(app, "+12025550101");
                await ChangeContactAsync(app, Phone);
                break;
            case "deactivation":
                await app.WithDbAsync(async db =>
                {
                    var user = await db.ApplicationUsers.SingleAsync(u => u.Id == options.Pilot.Allowlist[0].ApplicationUserId, Ct);
                    user.Deactivate();
                    await db.SaveChangesAsync(Ct);
                });
                break;
            case "cancelled": await MutateAsync(app, id, r => Cancel(app, r)); break;
            case "disabled": options.Enabled = false; break;
            case "reactivated":
                app.Clock.UtcNow = app.Clock.UtcNow.AddSeconds(1);
                options.Pilot.ActivatedAtUtc = app.Clock.UtcNow;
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
        await ConfigurePilotAsync(app);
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
        await ConfigurePilotAsync(app);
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
        await ConfigurePilotAsync(app);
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
        var options = await ConfigurePilotAsync(app);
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
        await ConfigurePilotAsync(app);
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
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Retry_is_bounded_audited_versioned_and_never_retries_unknown_outcomes()
    {
        await using var app = await Phase14MedicationApiTests.CreateAsync(sql: true);
        var options = await ConfigurePilotAsync(app);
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
            Assert.Single(await db.NotificationAudits.Where(a => a.DeliveryId == id && a.Action == "DeliveryRetryAccepted").ToArrayAsync(Ct));
            Assert.Equal(2, await db.NotificationAudits.CountAsync(a => a.DeliveryId == id && a.Action == "DeliveryRetryDenied", Ct));
        });
    }

    private static async Task<WhatsAppOptions> ConfigurePilotAsync(Phase13ApiFixture app)
    {
        var entry = await ChangeContactAsync(app, Phone);
        var options = app.Services.GetRequiredService<IOptionsMonitor<WhatsAppOptions>>().CurrentValue;
        options.Enabled = true;
        options.Provider = "WAHA";
        options.ApiKey = "synthetic-test-key";
        options.BaseUrl = "https://waha.example.test";
        options.Pilot.Enabled = true;
        options.Pilot.ActivatedAtUtc = app.Clock.UtcNow.AddSeconds(-1);
        options.Pilot.Allowlist = [entry];
        app.Services.GetRequiredService<IOptions<NotificationOptions>>().Value.OwnReservationEmails = false;
        return options;
    }

    private static async Task<WhatsAppPilotEntry> ChangeContactAsync(Phase13ApiFixture app, string phone)
    {
        var entry = new WhatsAppPilotEntry { PatientId = app.PatientId, PhoneNumber = phone, OwnershipVerified = true, ConsentGranted = true };
        await app.WithDbAsync(async db =>
        {
            entry.ApplicationUserId = (await db.PatientAccountLinks.SingleAsync(l => l.PatientId == app.PatientId, Ct)).ApplicationUserId;
            var user = await db.ApplicationUsers.SingleAsync(u => u.Id == entry.ApplicationUserId, Ct);
            user.UpdateContact(user.Email, phone);
            await db.SaveChangesAsync(Ct);
            entry.PhoneRevision = user.PhoneRevision;
        });
        return entry;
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

    private static async Task<int> WorkAsync(Phase13ApiFixture app, FakeSender sender, CancellationToken? cancellationToken = null)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<WaslaDbContext>();
        var processor = new WhatsAppOutboxProcessor(db, services.GetRequiredService<WhatsAppDeliveryGuard>(),
            services.GetRequiredService<WhatsAppConfiguration>(), new BoundSender(sender, db), app.Clock, NullLogger<WhatsAppOutboxProcessor>.Instance);
        return await processor.ProcessBatchAsync(cancellationToken ?? Ct);
    }

    private sealed class FakeSender
    {
        public ConcurrentQueue<WhatsAppMessage> Messages { get; } = new();
        public Func<WaslaDbContext, CancellationToken, Task<WhatsAppSubmission>> Respond { get; set; } = (_, _) =>
            Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Accepted, ProviderMessageId: "3EB0A1"));
    }

    private sealed class BoundSender(FakeSender sender, WaslaDbContext db) : IWhatsAppSender
    {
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
