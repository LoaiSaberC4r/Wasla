using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Application.Features.Reservations;
using Wasla.Application.Features.Medications;
using Wasla.Domain.Medications;
using Wasla.Domain.Archives;
using Wasla.Domain.Common;
using Wasla.Domain.Doctors;
using Wasla.Domain.Patients;
using Wasla.Domain.Practices;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Domain.Subscriptions;
using static Wasla.Tests.Integration.Phase13ApiFixture;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Tests.Integration;

[Trait("Category", "SQLServerConcurrency")]
public sealed class Phase02RuntimeSqlTests
{
    [Fact]
    public async Task Expiration_paginates_past_a_full_batch_of_days_without_end_evidence()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var now = app.Clock.UtcNow;
        var date = app.Today;
        var readyId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            var otherDoctor = await db.DoctorPractices.Where(p => p.Id == app.OtherPracticeId)
                .Select(p => p.DoctorId).SingleAsync(ct);
            var otherSegment = Guid.NewGuid();
            var otherType = Guid.NewGuid();
            db.DoctorPracticeSegments.Add(DoctorPracticeSegment.CreateDefault(otherSegment, app.OtherPracticeId, app.DoctorUserId).Value);
            db.DoctorPracticeVisitTypes.Add(DoctorPracticeVisitType.CreateDefault(otherType, app.OtherPracticeId,
                DoctorPracticeVisitTypeCode.NewConsultation, app.DoctorUserId).Value);
            for (var minute = 0; minute < 100; minute++)
            {
                var patient = Guid.NewGuid();
                db.Patients.Add(Patient.Create(patient, "مريض", "Synthetic patient", new(1990, 1, 1),
                    Gender.Male, null, null, null, null, null, date).Value);
                db.Reservations.Add(Create(Guid.NewGuid(), otherDoctor, app.OtherPracticeId, patient, otherSegment,
                    otherType, now.AddHours(-3).AddMinutes(minute)));
            }

            db.Reservations.Add(Create(readyId, app.DoctorId, app.PracticeId, app.PatientId, app.SegmentId,
                app.ConsultationTypeId, now.AddMinutes(-30)));
            await db.SaveChangesAsync(ct);
            await db.PracticeOperationalDays.Where(day => day.DoctorPracticeId == app.PracticeId && day.BusinessDate == date)
                .ExecuteDeleteAsync(ct);
            db.PracticeOperationalDays.Add(PracticeOperationalDay.Observe(app.PracticeId, date, "Africa/Cairo",
                now.AddMinutes(-10), "synthetic evidence", now.AddHours(-2)));
            await db.SaveChangesAsync(ct);
        });

        using var worker = new ReservationExpirationBackgroundService(app.Services.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<ReservationExpirationBackgroundService>.Instance);
        await worker.ProcessBatchAsync(ct);
        await AssertStatusAsync(ReservationStatus.Active);
        await worker.ProcessBatchAsync(ct);
        await worker.ProcessBatchAsync(ct);
        await AssertStatusAsync(ReservationStatus.Expired);
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(100, await db.Reservations.CountAsync(r => r.Status == ReservationStatus.Active, ct));
            var invalidation = await db.ReservationProjectionInvalidations.SingleAsync(i =>
                i.IdempotencyKey.StartsWith($"reservation-expired:{readyId:N}:"), ct);
            Assert.Equal(date, invalidation.BusinessDate);
            Assert.Equal(app.PracticeId, invalidation.PracticeId);
            Assert.False(invalidation.FullPracticeRefresh);
            Assert.Null(invalidation.PreviousBusinessDate);
        });

        Task AssertStatusAsync(ReservationStatus status) => app.WithDbAsync(async db =>
            Assert.Equal(status, await db.Reservations.Where(r => r.Id == readyId).Select(r => r.Status).SingleAsync(ct)));

        Reservation Create(Guid id, Guid doctor, Guid practice, Guid patient, Guid segment, Guid type, DateTime start) =>
            Reservation.Create(new(id, id.ToString("N"), doctor, practice, patient, segment, type,
                ReservationBookingSource.Reception, app.DoctorUserId, null, start, DateTime.SpecifyKind(
                    TimeZoneInfo.ConvertTimeFromUtc(start, TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo")), DateTimeKind.Unspecified),
                date, "Africa/Cairo", 20, "عادي", "Synthetic", 0, "NewConsultation", "كشف", "Synthetic", 300,
                null, now.AddHours(-4))).Value;
    }

    [Fact]
    public async Task Availability_reconciliation_writes_only_slots_affected_by_a_closed_date()
    {
        var ct = TestContext.Current.CancellationToken;
        var writes = new ProjectionWrites();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: writes);
        var date = app.Today.AddDays(2);
        await RefreshAsync();
        var inserts = writes.Inserted;
        Assert.True(inserts > 100);
        var affectedSlots = 0;
        await app.WithDbAsync(async db =>
        {
            affectedSlots = await db.PublicPracticeAvailabilitySlots.CountAsync(s =>
                s.DoctorPracticeId == app.PracticeId && s.LocalDate == date, ct);
            Assert.True(affectedSlots > 0);
            db.DoctorPracticeScheduleExceptions.Add(DoctorPracticeScheduleException.Create(Guid.NewGuid(),
                app.PracticeId, date, DoctorPracticeScheduleExceptionType.DayOff, null, null, null, app.DoctorUserId).Value);
            await db.SaveChangesAsync(ct);
        });

        await RefreshAsync(date);
        Assert.Equal(inserts, writes.Inserted);
        Assert.Equal(affectedSlots, writes.Deleted);
        await RefreshAsync();
        Assert.Equal(inserts, writes.Inserted);
        Assert.Equal(affectedSlots, writes.Deleted);
        await app.WithDbAsync(async db =>
            Assert.Equal(inserts - affectedSlots, await db.PublicPracticeAvailabilitySlots.CountAsync(s =>
                s.DoctorPracticeId == app.PracticeId, ct)));

        async Task RefreshAsync(DateOnly? affected = null)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
            var reader = new OccupancyProbe(scope.ServiceProvider.GetRequiredService<IPracticeReservationOccupancyReader>());
            var refresher = new PublicDiscoveryRankingProjectionRefresher(db, app.Clock, reader,
                scope.ServiceProvider.GetRequiredService<IPublicDoctorPopularityReader>());
            if (affected is { } day)
            {
                await refresher.RefreshPracticeDatesAsync(new Dictionary<Guid, IReadOnlyCollection<DateOnly>> { [app.PracticeId] = [day] }, ct);
                Assert.Equal((day, day), Assert.Single(reader.Reads));
            }
            else
            {
                await refresher.RefreshPracticesAsync([app.PracticeId], ct);
                var coverage = Assert.Single(reader.Reads);
                Assert.Equal(59, coverage.Through.DayNumber - coverage.From.DayNumber);
            }
        }
    }

    [Fact]
    public async Task Full_refresh_cannot_overwrite_a_newer_date_refresh_after_reservation_commit()
    {
        var ct = TestContext.Current.CancellationToken;
        var lockAttempt = new ProjectionLockProbe();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: lockAttempt);
        var day = app.Today.AddDays(2);
        var time = new TimeOnly(10, 0);
        var start = TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time), TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"));
        var oldRead = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var oldScope = app.Services.CreateAsyncScope();
        await using var newScope = app.Services.CreateAsyncScope();
        var older = Refresher(oldScope, async () =>
        {
            oldRead.TrySetResult();
            await release.Task.WaitAsync(ct);
        }, out _);
        var newer = Refresher(newScope, null, out var probe);
        var fullRefresh = older.RefreshPracticesAsync([app.PracticeId], ct);
        Task targetedRefresh;
        try
        {
            await oldRead.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
            var id = await Phase17NotificationFixture.ReservationAsync(app, start);
            await using (var outboxScope = app.Services.CreateAsyncScope())
            {
                var outbox = outboxScope.ServiceProvider.GetRequiredService<IReservationProjectionInvalidationOutbox>();
                await outbox.QueueAsync(new($"synthetic-projection:{id:N}", app.PracticeId, app.DoctorId, true, false, day), ct);
                await outboxScope.ServiceProvider.GetRequiredService<WaslaDbContext>().SaveChangesAsync(ct);
            }
            var processor = new ReservationProjectionInvalidationProcessor(newScope.ServiceProvider.GetRequiredService<WaslaDbContext>(),
                newer, NullLogger<ReservationProjectionInvalidationProcessor>.Instance);
            lockAttempt.Watch = true;
            targetedRefresh = processor.ProcessBatchAsync(ct);
            await lockAttempt.Started.Task.WaitAsync(TimeSpan.FromSeconds(40), ct);
            Assert.Empty(probe.Reads);
        }
        finally { release.TrySetResult(); }

        await Task.WhenAll(fullRefresh, targetedRefresh);
        Assert.Equal((day, day), Assert.Single(probe.Reads));
        var targeted = await ReadSlotsAsync();
        Assert.DoesNotContain((day, time), targeted);
        await newer.RefreshPracticesAsync([app.PracticeId], ct);
        Assert.Equal(targeted, await ReadSlotsAsync());

        PublicDiscoveryRankingProjectionRefresher Refresher(AsyncServiceScope scope, Func<Task>? afterRead, out OccupancyProbe probe)
        {
            var services = scope.ServiceProvider;
            probe = new OccupancyProbe(services.GetRequiredService<IPracticeReservationOccupancyReader>(), afterRead);
            return new(services.GetRequiredService<WaslaDbContext>(), app.Clock, probe,
                services.GetRequiredService<IPublicDoctorPopularityReader>());
        }

        async Task<(DateOnly, TimeOnly)[]> ReadSlotsAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
            var rows = await db.PublicPracticeAvailabilitySlots.AsNoTracking().Where(slot => slot.DoctorPracticeId == app.PracticeId)
                .OrderBy(slot => slot.LocalDate).ThenBy(slot => slot.LocalTime)
                .Select(slot => new { slot.LocalDate, slot.LocalTime }).ToArrayAsync(ct);
            return rows.Select(slot => (slot.LocalDate, slot.LocalTime)).ToArray();
        }
    }

    private sealed class ProjectionLockProbe : DbCommandInterceptor
    {
        public bool Watch { get; set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Watch && command.CommandText.Contains("Public availability refresh coordination", StringComparison.Ordinal))
                Started.TrySetResult();
            return new(result);
        }
    }

    [Fact]
    public async Task Booking_reschedule_and_cancellation_refresh_only_their_dates_and_retry_a_failed_refresh()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await CreateAsync(sqlServer: true);
        using var patient = await app.ClientAsync("patient");
        var firstDay = app.Today.AddDays(2);
        var secondDay = firstDay.AddDays(1);
        var time = new TimeOnly(18, 0);
        await FullRefreshAsync();
        var baseline = await SlotsAsync();
        Assert.Contains((firstDay, time), baseline);
        Assert.Contains((secondDay, time), baseline);

        using var booked = await PostAsync(patient, "/api/v1/reservations", new
        {
            patientId = app.PatientId, doctorPracticeId = app.PracticeId, businessDate = firstDay,
            slotStartTime = "18:00", segmentId = app.SegmentId, visitTypeId = app.ConsultationTypeId
        });
        Assert.True(booked.StatusCode == System.Net.HttpStatusCode.Created, await booked.Content.ReadAsStringAsync(ct));
        var booking = await JsonAsync(booked);
        var id = booking.GetProperty("reservationId").GetGuid();
        var path = $"/api/v1/reservations/mine/{id}";
        var created = await ProcessAsync();
        Assert.Equal(1, created.Processed);
        Assert.Equal((firstDay, firstDay), Assert.Single(created.Reads));
        var bookedSlots = await SlotsAsync();
        Assert.Equal(baseline.Where(slot => slot != (firstDay, time)), bookedSlots);

        using var moved = await PostAsync(patient, path + "/reschedule", new
        { businessDate = secondDay, slotStartTime = "18:00", rowVersion = booking.GetProperty("rowVersion").GetString() });
        Assert.True(moved.IsSuccessStatusCode, await moved.Content.ReadAsStringAsync(ct));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var outbox = scope.ServiceProvider.GetRequiredService<IReservationProjectionInvalidationOutbox>();
            await outbox.QueueAsync(new($"synthetic-overlap:{id:N}", app.PracticeId, app.DoctorId, true, false, secondDay), ct);
            await scope.ServiceProvider.GetRequiredService<WaslaDbContext>().SaveChangesAsync(ct);
        }

        var failed = await ProcessAsync(() => throw new InvalidOperationException("Synthetic occupancy failure"));
        Assert.Equal(2, failed.Processed);
        Assert.Single(failed.Reads);
        Assert.Equal(bookedSlots, await SlotsAsync());
        await app.WithDbAsync(async db =>
        {
            var pending = db.ReservationProjectionInvalidations.Where(i => i.ProcessedOnUtc == null);
            var rows = await pending.ToArrayAsync(ct);
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal(1, row.AttemptCount);
                Assert.Null(row.ProcessingToken);
                Assert.Equal(nameof(InvalidOperationException), row.LastError);
            });
            Assert.Contains(rows, row => row.PreviousBusinessDate == firstDay && row.BusinessDate == secondDay);
            await pending.ExecuteUpdateAsync(update => update.SetProperty(i => i.NextAttemptOnUtc, DateTime.UtcNow.AddMinutes(-1)), ct);
        });

        var retried = await ProcessAsync();
        Assert.Equal(2, retried.Processed);
        Assert.Equal(new[] { (firstDay, firstDay), (secondDay, secondDay) }, retried.Reads.OrderBy(r => r.From));
        var movedSlots = await SlotsAsync();
        Assert.Equal(baseline.Where(slot => slot != (secondDay, time)), movedSlots);
        await FullRefreshAsync();
        Assert.Equal(movedSlots, await SlotsAsync());

        var details = await GetAsync(patient, path);
        using var cancelled = await PostAsync(patient, path + "/cancel", new
        { reasonCode = "PatientChangedPlans", rowVersion = details.GetProperty("rowVersion").GetString() });
        Assert.True(cancelled.IsSuccessStatusCode, await cancelled.Content.ReadAsStringAsync(ct));
        var cancellation = await ProcessAsync();
        Assert.Equal(1, cancellation.Processed);
        Assert.Equal((secondDay, secondDay), Assert.Single(cancellation.Reads));
        Assert.Equal(baseline, await SlotsAsync());

        var firstProjected = app.Today;
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(1);
        await FullRefreshAsync();
        var advanced = await SlotsAsync();
        Assert.DoesNotContain(advanced, slot => slot.Date == firstProjected);
        Assert.Contains(advanced, slot => slot.Date == app.Today.AddDays(59));
        Assert.Equal(baseline.Where(slot => slot.Date >= app.Today), advanced.Where(slot => slot.Date <= firstProjected.AddDays(59)));

        using var root = await app.ClientAsync("root");
        var doctorPath = $"/api/v1/admin/doctors/{app.DoctorId}";
        string? rowVersion = null;
        await app.WithDbAsync(async db => rowVersion = Convert.ToBase64String(await db.Doctors.Where(d => d.Id == app.DoctorId)
            .Select(d => d.RowVersion).SingleAsync(ct)));
        using var suspended = await PostAsync(root, doctorPath + "/suspend", new { reason = "Synthetic eligibility change", rowVersion });
        Assert.True(suspended.IsSuccessStatusCode, await suspended.Content.ReadAsStringAsync(ct));
        Assert.Equal(1, (await ProcessAsync()).Processed);
        Assert.Empty(await SlotsAsync());
        using var reactivated = await PostAsync(root, doctorPath + "/reactivate", new
        { rowVersion = (await JsonAsync(suspended)).GetProperty("rowVersion").GetString() });
        Assert.True(reactivated.IsSuccessStatusCode, await reactivated.Content.ReadAsStringAsync(ct));
        var reactivation = await ProcessAsync();
        Assert.Equal(1, reactivation.Processed);
        Assert.Equal((app.Today, app.Today.AddDays(59)), Assert.Single(reactivation.Reads));
        Assert.Equal(advanced, await SlotsAsync());

        async Task FullRefreshAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPublicDiscoveryRankingProjectionRefresher>().RefreshPracticesAsync([app.PracticeId], ct);
        }

        async Task<(int Processed, (DateOnly From, DateOnly Through)[] Reads)> ProcessAsync(Func<Task>? afterRead = null)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
            var probe = new OccupancyProbe(scope.ServiceProvider.GetRequiredService<IPracticeReservationOccupancyReader>(), afterRead);
            var refresher = new PublicDiscoveryRankingProjectionRefresher(db, app.Clock, probe,
                scope.ServiceProvider.GetRequiredService<IPublicDoctorPopularityReader>());
            var processor = new ReservationProjectionInvalidationProcessor(db, refresher, NullLogger<ReservationProjectionInvalidationProcessor>.Instance);
            return (await processor.ProcessBatchAsync(ct), probe.Reads.ToArray());
        }

        async Task<(DateOnly Date, TimeOnly Time)[]> SlotsAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
            var slots = await db.PublicPracticeAvailabilitySlots.AsNoTracking().Where(row => row.DoctorPracticeId == app.PracticeId)
                .OrderBy(row => row.LocalDate).ThenBy(row => row.LocalTime).Select(row => new { row.LocalDate, row.LocalTime }).ToArrayAsync(ct);
            return slots.Select(row => (row.LocalDate, row.LocalTime)).ToArray();
        }
    }

    private sealed class OccupancyProbe(IPracticeReservationOccupancyReader inner, Func<Task>? afterRead = null) : IPracticeReservationOccupancyReader
    {
        public List<(DateOnly From, DateOnly Through)> Reads { get; } = [];

        public async Task<IReadOnlyDictionary<(Guid PracticeId, DateOnly Date), PracticeOccupancySnapshot>> ReadAsync(
            IReadOnlyCollection<Guid> practiceIds, DateOnly fromDate, DateOnly throughDate, CancellationToken ct)
        {
            Reads.Add((fromDate, throughDate));
            var result = await inner.ReadAsync(practiceIds, fromDate, throughDate, ct);
            if (afterRead is not null) await afterRead();
            return result;
        }
    }

    [Fact]
    public async Task Large_import_matches_existing_identity_and_stages_missing_source_drugs()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true);
        var now = app.Clock.UtcNow;
        var rows = Enumerable.Range(0, 2_101).Select(index => new
        {
            commercial_name_en = $"Medicine {index}",
            commercial_name_ar = (string?)null,
            scientific_name = "Synthetic compound",
            manufacturer = "Synthetic manufacturer",
            drug_class = (string?)null,
            route = "Oral",
            price_egp = (decimal?)12m
        }).ToArray();
        var file = JsonSerializer.SerializeToUtf8Bytes(rows);
        var first = DrugImportParser.Parse(file).Value[0];
        var missingData = first.Data with { CommercialNameEn = "Absent source medicine" };
        var existingId = Guid.Empty;
        var missingId = Guid.Empty;
        await app.WithDbAsync(async db =>
        {
            var existing = DrugCatalog.Create(first.Data, DrugOriginType.MedicianDB, app.DoctorUserId, now,
                fingerprint: first.IdentityFingerprint, contentHash: first.ContentHash).Value;
            var missing = DrugCatalog.Create(missingData, DrugOriginType.MedicianDB, app.DoctorUserId, now,
                fingerprint: DrugImportParser.Hash("synthetic source identity")).Value;
            existingId = existing.Id;
            missingId = missing.Id;
            db.DrugCatalogs.AddRange(existing, missing);
            await db.SaveChangesAsync(ct);
        });

        await using var scope = app.Services.CreateAsyncScope();
        var importer = scope.ServiceProvider.GetRequiredService<IDrugCatalogImportService>();
        var staged = await importer.StageAsync(file, null, null, app.DoctorUserId, now, ct);

        Assert.True(staged.IsSuccess);
        Assert.Equal(2_102, staged.Value.Records.Count);
        var match = Assert.Single(staged.Value.Records, row => row.MatchedDrugCatalogId == existingId);
        Assert.Equal(DrugImportChangeType.Unchanged, match.ChangeType);
        var missingRecord = Assert.Single(staged.Value.Records, row => row.MatchedDrugCatalogId == missingId);
        Assert.Equal(DrugImportChangeType.MissingFromSource, missingRecord.ChangeType);
    }

    [Fact]
    public async Task Reception_attention_reads_one_actor_and_keeps_each_practice_delegation()
    {
        var ct = TestContext.Current.CancellationToken;
        var reads = new AccessReads();
        await using var app = await CreateAsync(sqlServer: true, commands: reads);
        using var reception = await app.ClientAsync("reception");
        const string url = "/api/v1/reception/attention";
        var firstCheckpoint = reads.Reads;
        var firstRoles = reads.RoleReads;
        var firstCommercial = reads.CommercialRuleReads;
        var first = await GetAsync(reception, url);
        var onePracticeRoleReads = reads.RoleReads - firstRoles;
        var onePracticeCommercialReads = reads.CommercialRuleReads - firstCommercial;
        var single = reads.Reads - firstCheckpoint;
        var permittedPractice = Guid.NewGuid();
        var forbiddenPractice = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            var account = await db.ReceptionPracticeAssignments.Where(a => a.Id == app.ReceptionAssignmentId)
                .Select(a => a.ReceptionId).SingleAsync(ct);
            var period = await db.DoctorSubscriptions.Where(p => p.DoctorId == app.DoctorId).SingleAsync(ct);
            foreach (var practiceId in new[] { permittedPractice, forbiddenPractice })
            {
                var practice = DoctorPractice.Create(practiceId, app.DoctorId, "Synthetic practice", "Synthetic practice",
                    1, 1, 1, "Synthetic address", 30, 31, app.DoctorUserId).Value;
                practice.Activate(true, true, true, app.DoctorUserId);
                db.DoctorPractices.Add(practice);
                db.DoctorPracticeConfigurations.Add(DoctorPracticeConfiguration.CreateDefault(Guid.NewGuid(), practiceId, app.DoctorUserId).Value);
                db.PracticeSubscriptionAllocations.Add(new PracticeSubscriptionAllocation(practiceId, period.SubscriptionContractId,
                    period.StartsAtUtc!.Value, app.DoctorUserId));
                var assignment = ReceptionPracticeAssignment.Create(Guid.NewGuid(), account, practiceId, app.DoctorUserId).Value;
                db.ReceptionPracticeAssignments.Add(assignment);
                db.ReceptionPracticeAssignmentPermissions.Add(new ReceptionPracticeAssignmentPermission(Guid.NewGuid(), assignment.Id,
                    SystemPermissionIds.For(practiceId == permittedPractice ? Phase18PermissionNames.ReceptionDashboard : PermissionNames.PracticeTicketsView),
                    app.DoctorUserId, app.Clock.UtcNow));
            }
            await db.SaveChangesAsync(ct);
        });
        var checkpoint = reads.Reads;
        var roleCheckpoint = reads.RoleReads;
        var commercialCheckpoint = reads.CommercialRuleReads;
        var multiple = await GetAsync(reception, url);
        // The second practice has dashboard delegation only, so the global handover count is omitted.
        Assert.Contains("Operations.QueueAttentionIsAnOperationalSignalNotAnSla", first.GetProperty("warnings").ToString(), StringComparison.Ordinal);
        Assert.Contains("Handovers.UnavailableForCurrentDelegation", multiple.GetProperty("warnings").ToString(), StringComparison.Ordinal);
        Assert.Equal(single - 1, reads.Reads - checkpoint);
        Assert.True(onePracticeCommercialReads > 0);
        Assert.Equal(onePracticeCommercialReads, reads.CommercialRuleReads - commercialCheckpoint);
        Assert.Equal(onePracticeRoleReads, reads.RoleReads - roleCheckpoint);
        Assert.Equal(1, reads.RoleReads - roleCheckpoint);

        using var allowed = await reception.GetAsync($"{url}?practiceId={permittedPractice}", ct);
        Assert.Equal(System.Net.HttpStatusCode.OK, allowed.StatusCode);
        using var forbidden = await reception.GetAsync($"{url}?practiceId={forbiddenPractice}", ct);
        Assert.Contains(forbidden.StatusCode, new[] { System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.NotFound });

        await app.WithDbAsync(async db =>
        {
            var delegated = await db.ReceptionPracticeAssignmentPermissions.SingleAsync(grant =>
                grant.PermissionId == SystemPermissionIds.For(Phase18PermissionNames.ReceptionDashboard) &&
                db.ReceptionPracticeAssignments.Any(a => a.Id == grant.AssignmentId && a.DoctorPracticeId == permittedPractice), ct);
            db.ReceptionPracticeAssignmentPermissions.Remove(delegated);
            await db.SaveChangesAsync(ct);
        });
        using var revoked = await reception.GetAsync($"{url}?practiceId={permittedPractice}", ct);
        Assert.Contains(revoked.StatusCode, new[] { System.Net.HttpStatusCode.Forbidden, System.Net.HttpStatusCode.NotFound });
    }

    [Fact]
    public async Task Renewal_catalog_is_loaded_once_for_multiple_previews_and_skipped_for_accepted_terms()
    {
        var ct = TestContext.Current.CancellationToken;
        var reads = new AccessReads();
        await using var app = await CreateAsync(sqlServer: true, commands: reads);
        using var doctor = await app.ClientAsync("doctor");
        const string url = "/api/v1/doctors/me/subscriptions";
        var checkpoint = reads.CatalogLoads;
        var single = await GetAsync(doctor, url);
        var expected = Assert.Single(single.EnumerateArray()).GetProperty("renewalPreview").GetRawText();
        Assert.Equal(1, reads.CatalogLoads - checkpoint);

        await app.WithDbAsync(async db =>
        {
            var existing = await db.DoctorSubscriptions.AsNoTracking().SingleAsync(p => p.DoctorId == app.DoctorId, ct);
            for (var i = 0; i < 2; i++)
            {
                var period = DoctorSubscription.Select(app.DoctorId, existing.Terms, app.Clock.UtcNow).Value;
                Assert.True(period.Activate(app.Clock.UtcNow.AddDays(-1), app.DoctorUserId).IsSuccess);
                db.DoctorSubscriptions.Add(period);
            }
            await db.SaveChangesAsync(ct);
        });
        checkpoint = reads.CatalogLoads;
        var multiple = await GetAsync(doctor, url);
        Assert.Equal(3, multiple.GetArrayLength());
        Assert.All(multiple.EnumerateArray(), item => Assert.Equal(expected, item.GetProperty("renewalPreview").GetRawText()));
        Assert.Equal(1, reads.CatalogLoads - checkpoint);

        await app.WithDbAsync(async db =>
        {
            var periods = await db.DoctorSubscriptions.AsNoTracking().Where(p => p.DoctorId == app.DoctorId).ToArrayAsync(ct);
            foreach (var period in periods)
                db.Set<SubscriptionChangeRequest>().Add(new SubscriptionChangeRequest(period.Id, app.DoctorUserId,
                    SubscriptionChangeType.Renewal, period.Terms, 0, app.Clock.UtcNow));
            await db.SaveChangesAsync(ct);
        });
        checkpoint = reads.CatalogLoads;
        var accepted = await GetAsync(doctor, url);
        Assert.Equal(3, accepted.GetArrayLength());
        Assert.All(accepted.EnumerateArray(), item => Assert.Equal(System.Text.Json.JsonValueKind.Object,
            item.GetProperty("renewalPreview").ValueKind));
        Assert.Equal(0, reads.CatalogLoads - checkpoint);
    }

    [Fact]
    public async Task Suspension_batches_legacy_revisions_and_captures_each_reservation_cancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        var reads = new AccessReads();
        await using var app = await CreateAsync(sqlServer: true, commands: reads);
        using var root = await app.ClientAsync("root");
        const int count = 202;
        var ids = new List<Guid>(count);
        var secondPracticeId = Guid.NewGuid();
        var secondSegmentId = Guid.NewGuid();
        var secondVisitId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            var second = DoctorPractice.Create(secondPracticeId, app.DoctorId, "Second practice", "Second practice",
                1, 1, 1, "Synthetic address", 30, 31, app.DoctorUserId).Value;
            second.Activate(true, true, true, app.DoctorUserId);
            db.AddRange(second, DoctorPracticeConfiguration.CreateDefault(Guid.NewGuid(), second.Id, app.DoctorUserId).Value,
                DoctorPracticeSegment.CreateDefault(secondSegmentId, second.Id, app.DoctorUserId).Value,
                DoctorPracticeVisitType.CreateDefault(secondVisitId, second.Id, DoctorPracticeVisitTypeCode.NewConsultation, app.DoctorUserId).Value);
            await db.SaveChangesAsync(ct);

            var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
            var patient = await db.PatientAccountLinks.Where(link => link.PatientId == app.PatientId).Select(link => link.ApplicationUserId).SingleAsync(ct);
            for (var index = 0; index < count; index++)
            {
                var id = Guid.NewGuid();
                var primary = index % 2 == 0;
                var date = app.Today.AddDays(1 + index / 2);
                var local = date.ToDateTime(new TimeOnly(18, 0));
                db.Reservations.Add(Reservation.Create(new(id, "WSL-R-" + id.ToString("N")[..12], app.DoctorId,
                    primary ? app.PracticeId : secondPracticeId, app.PatientId, primary ? app.SegmentId : secondSegmentId,
                    primary ? app.ConsultationTypeId : secondVisitId, ReservationBookingSource.Patient, patient, null,
                    TimeZoneInfo.ConvertTimeToUtc(local, zone), local, date, zone.Id, 20,
                    "Synthetic segment", "Normal", 0, "NewConsultation", "Synthetic visit", "New consultation", 300,
                    null, app.Clock.UtcNow)).Value);
                ids.Add(id);
            }
            await db.SaveChangesAsync(ct);
        });
        var versions = new Dictionary<Guid, string>();
        var rowVersion = "";
        await app.WithDbAsync(async db =>
        {
            rowVersion = Convert.ToBase64String(await db.Doctors.Where(d => d.Id == app.DoctorId)
                .Select(d => d.RowVersion).SingleAsync(ct));
            var records = await db.Reservations.Where(r => ids.Contains(r.Id)).Select(r => new { r.Id, r.AppointmentRevisionHistoryId })
                .ToArrayAsync(ct);
            versions = records.ToDictionary(row => row.Id, row => row.AppointmentRevisionHistoryId!.Value.ToString("N"));
            var currentRevisionReservation = ids[^1];
            await db.Reservations.Where(r => ids.Contains(r.Id) && r.Id != currentRevisionReservation)
                .ExecuteUpdateAsync(update => update.SetProperty(r => r.AppointmentRevisionHistoryId, (Guid?)null), ct);
        });

        var checkpoint = reads.LegacyRevisionReads;
        using var response = await PostAsync(root, $"/api/v1/admin/doctors/{app.DoctorId}/suspend",
            new { reason = "Synthetic governance operation", rowVersion });
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, reads.LegacyRevisionReads - checkpoint);
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(ids.Count, await db.Reservations.CountAsync(r => ids.Contains(r.Id) && r.Status == ReservationStatus.Cancelled, ct));
            var events = await db.NotificationEvents.Where(e => ids.Contains(e.SourceId) && e.EventType == "Reservation.Cancelled").ToArrayAsync(ct);
            Assert.Equal(ids.Count, events.Length);
            Assert.All(events, item => Assert.Equal(versions[item.SourceId], item.SourceRevisionKey));
            var invalidations = await db.ReservationProjectionInvalidations.Where(i => i.FullPracticeRefresh &&
                i.IdempotencyKey.StartsWith("reservation-doctor-suspended:")).GroupBy(i => i.PracticeId)
                .Select(group => new { PracticeId = group.Key, Count = group.Count() }).ToArrayAsync(ct);
            Assert.Equal(2, invalidations.Length);
            Assert.All(invalidations, group => Assert.Equal(count / 2, group.Count));
            Assert.Equal(count, await db.ReservationHistories.CountAsync(h => ids.Contains(h.ReservationId) &&
                h.EventType == ReservationHistoryEventType.Cancelled, ct));
        });
    }

    private sealed class AccessReads : DbCommandInterceptor
    {
        public int Reads { get; private set; }
        public int RoleReads { get; private set; }
        public int CommercialRuleReads { get; private set; }
        public int CatalogLoads { get; private set; }
        public int LegacyRevisionReads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (command.CommandText.Contains("[UserRoles]", StringComparison.Ordinal) &&
                command.CommandText.Contains("[Roles]", StringComparison.Ordinal))
                RoleReads++;
            if (command.CommandText.Contains("FROM [FeaturePermissionMappings]", StringComparison.Ordinal)) CommercialRuleReads++;
            if (command.CommandText.Contains("FROM [CommercialProducts]", StringComparison.Ordinal)) CatalogLoads++;
            if (command.CommandText.Contains("AS [Revision]", StringComparison.Ordinal) &&
                command.CommandText.Contains("[ReservationHistories]", StringComparison.Ordinal)) LegacyRevisionReads++;
            return new(result);
        }
    }

    [Fact]
    public async Task Suspension_save_failure_rolls_back_governance_cancellations_and_durable_work()
    {
        var ct = TestContext.Current.CancellationToken;
        var failure = new SuspensionCommitFault();
        await using var app = await CreateAsync(sqlServer: true, commands: failure);
        using var root = await app.ClientAsync("root");
        var id = await Phase17NotificationFixture.ReservationAsync(app, app.Clock.UtcNow.AddDays(2));
        string? rowVersion = null;
        await app.WithDbAsync(async db => rowVersion = Convert.ToBase64String(await db.Doctors.Where(d => d.Id == app.DoctorId)
            .Select(d => d.RowVersion).SingleAsync(ct)));
        var path = $"/api/v1/admin/doctors/{app.DoctorId}/suspend";
        var body = new { reason = "Synthetic suspension rollback", rowVersion };
        failure.Armed = true;
        using var aborted = await PostAsync(root, path, body);
        Assert.False(aborted.IsSuccessStatusCode);
        Assert.True(failure.Fired);
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(DoctorApprovalStatus.Approved, await db.Doctors.Where(d => d.Id == app.DoctorId).Select(d => d.ApprovalStatus).SingleAsync(ct));
            Assert.Equal(ReservationStatus.Active, await db.Reservations.Where(r => r.Id == id).Select(r => r.Status).SingleAsync(ct));
            Assert.False(await db.ReservationHistories.AnyAsync(h => h.ReservationId == id && h.EventType == ReservationHistoryEventType.Cancelled, ct));
            Assert.False(await db.NotificationEvents.AnyAsync(e => e.SourceId == id && e.EventType == "Reservation.Cancelled", ct));
            Assert.Empty(await db.ReservationProjectionInvalidations.ToArrayAsync(ct));
        });
        using var retry = await PostAsync(root, path, body);
        Assert.True(retry.IsSuccessStatusCode, await retry.Content.ReadAsStringAsync(ct));
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.ReservationHistories.CountAsync(h => h.ReservationId == id && h.EventType == ReservationHistoryEventType.Cancelled, ct));
            Assert.Single(await db.ReservationProjectionInvalidations.ToArrayAsync(ct));
        });
    }

    private sealed class SuspensionCommitFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public bool Fired { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context?.ChangeTracker.Entries<DoctorStatusHistory>()
                .Any(entry => entry.Entity.ToStatus == DoctorApprovalStatus.Suspended) == true)
            {
                Armed = false;
                Fired = true;
                throw new InvalidOperationException("Synthetic suspension failure before commit.");
            }
            return new(result);
        }
    }

    private sealed class ProjectionWrites : DbCommandInterceptor
    {
        public int Inserted { get; private set; }
        public int Deleted { get; private set; }

        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO [PublicPracticeAvailabilitySlots]", StringComparison.Ordinal))
                Inserted += result;
            if (command.CommandText.StartsWith("DELETE slot FROM [PublicPracticeAvailabilitySlots]", StringComparison.Ordinal))
                Deleted += result;
            return new(result);
        }
    }
}
