using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Application.Features.Medications;
using Wasla.Domain.Medications;
using Wasla.Domain.Archives;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Practices;
using Wasla.Domain.Reservations;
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
            Assert.Equal(1, await db.ReservationProjectionInvalidations.CountAsync(i =>
                i.IdempotencyKey.StartsWith($"reservation-expired:{readyId:N}:"), ct));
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

        await RefreshAsync();
        Assert.Equal(inserts, writes.Inserted);
        Assert.Equal(affectedSlots, writes.Deleted);
        await RefreshAsync();
        Assert.Equal(inserts, writes.Inserted);
        Assert.Equal(affectedSlots, writes.Deleted);
        await app.WithDbAsync(async db =>
            Assert.Equal(inserts - affectedSlots, await db.PublicPracticeAvailabilitySlots.CountAsync(s =>
                s.DoctorPracticeId == app.PracticeId, ct)));

        async Task RefreshAsync()
        {
            await using var scope = app.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<IPublicDiscoveryRankingProjectionRefresher>()
                .RefreshPracticesAsync([app.PracticeId], ct);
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
