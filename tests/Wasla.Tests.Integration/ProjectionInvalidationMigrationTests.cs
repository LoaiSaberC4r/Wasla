using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using Wasla.Application.Features.PublicDiscovery;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Tests.Integration;

public sealed class ProjectionInvalidationMigrationTests
{
    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Upgrade_preserves_existing_claims_and_processes_unknown_dates_as_a_full_refresh()
    {
        var connection = Environment.GetEnvironmentVariable("WASLA_SQLSERVER_CONNECTION_STRING");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(connection), "Disposable SQL Server configuration required.");
        var ct = TestContext.Current.CancellationToken;
        var settings = new SqlConnectionStringBuilder(connection) { InitialCatalog = "WaslaProjectionUpgrade_" + Guid.NewGuid().ToString("N") };
        var options = new DbContextOptionsBuilder<WaslaDbContext>().UseSqlServer(settings.ConnectionString).Options;
        await using var db = new WaslaDbContext(options);
        var id = Guid.NewGuid();
        var practice = Guid.NewGuid();
        var doctor = Guid.NewGuid();
        var now = DateTime.UtcNow;
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261202142415_DualChannelPatientAuthentication", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [ReservationProjectionInvalidations]
                    ([Id], [IdempotencyKey], [PracticeId], [DoctorId], [RefreshAvailability], [RefreshPopularity], [CreatedOnUtc], [AttemptCount])
                VALUES ({id}, N'synthetic-legacy-invalidation', {practice}, {doctor}, 1, 1, {now}, 2)
                """, ct);
            await migrator.MigrateAsync(cancellationToken: ct);
            Assert.False(db.Database.HasPendingModelChanges());
            var old = await db.ReservationProjectionInvalidations.AsNoTracking().SingleAsync(ct);
            Assert.Equal(id, old.Id);
            Assert.False(old.FullPracticeRefresh);
            Assert.Null(old.BusinessDate);
            Assert.Null(old.PreviousBusinessDate);
            Assert.Equal(2, old.AttemptCount);
            Assert.Null(old.ProcessedOnUtc);

            var refresher = new RecordingRefresher();
            var processor = new ReservationProjectionInvalidationProcessor(db, refresher, NullLogger<ReservationProjectionInvalidationProcessor>.Instance);
            Assert.Equal(1, await processor.ProcessBatchAsync(ct));
            Assert.Equal(practice, Assert.Single(refresher.FullPractices));
            var processed = await db.ReservationProjectionInvalidations.AsNoTracking().SingleAsync(ct);
            Assert.Equal(3, processed.AttemptCount);
            Assert.NotNull(processed.ProcessedOnUtc);
        }
        finally { await db.Database.EnsureDeletedAsync(CancellationToken.None); }
    }

    private sealed class RecordingRefresher : IPublicDiscoveryRankingProjectionRefresher
    {
        public List<Guid> FullPractices { get; } = [];
        public Task RefreshPracticesAsync(IReadOnlyCollection<Guid> practices, CancellationToken ct)
        {
            FullPractices.AddRange(practices);
            return Task.CompletedTask;
        }

        public Task RefreshPracticeDatesAsync(IReadOnlyDictionary<Guid, IReadOnlyCollection<DateOnly>> practiceDates, CancellationToken ct) =>
            throw new InvalidOperationException("Legacy rows require full-practice refresh.");
        public Task RefreshDoctorsAsync(IReadOnlyCollection<Guid> doctors, CancellationToken ct) => Task.CompletedTask;
        public Task RefreshAllAsync(CancellationToken ct) => Task.CompletedTask;
    }
}
