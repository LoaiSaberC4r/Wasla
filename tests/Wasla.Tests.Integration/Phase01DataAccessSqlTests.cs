using System.Data.Common;
using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Features.Tickets.Common;
using Wasla.Application.Persistence;
using Wasla.Domain.Clinical;
using Wasla.Domain.Practices;
using Wasla.Domain.Security;
using Wasla.Domain.Tickets;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed class Phase01DataAccessSqlTests
{
    [Fact]
    public async Task Active_ticket_positions_use_three_reads_for_one_or_several_practices()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new ReadCounter();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: commands);
        var now = app.Clock.UtcNow;
        var waiting = WalkIn(app.PracticeId, app.PatientId, app.Today, app.SegmentId, app.ConsultationTypeId, now);
        var called = WalkIn(app.PracticeId, app.OtherPatientId, app.Today.AddDays(-1), app.SegmentId, app.ConsultationTypeId, now.AddDays(-1));
        Assert.True(called.Call(app.DoctorUserId, now.AddDays(-1)).IsSuccess);
        await app.WithDbAsync(async db =>
        {
            db.Tickets.AddRange(waiting, called);
            await db.SaveChangesAsync(ct);
        });

        await using var scope = app.Services.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<ITicketQueueReader>();
        var before = commands.Reads;
        var single = Assert.Single(await reader.ListPatientActiveAsync(app.PatientId, ct));
        Assert.Equal(3, commands.Reads - before);
        Assert.Equal(waiting.Id, single.TicketId);
        Assert.Equal(1, single.PatientsAheadNow);
        var queue = await reader.GetPracticeQueueAsync(app.PracticeId, app.Today, ct);
        Assert.Equal(waiting.Id, Assert.Single(queue.Waiting).TicketId);
        var calledResponse = Assert.IsType<PracticeQueueTicketResponse>(queue.Called);
        Assert.Equal(called.Id, calledResponse.TicketId);
        Assert.Equal(1, calledResponse.AttemptsInCurrentCycle);
        Assert.Equal(called.CallAttempts.Single().Outcome, calledResponse.LatestAttemptOutcome);

        using var reception = await app.ClientAsync("reception");
        var worklistUrl = $"/api/v1/reception/practices/{app.PracticeId}/worklist";
        var initialWorklist = await GetAsync(reception, worklistUrl + "?pageSize=1");
        Assert.Equal(waiting.Id, initialWorklist.GetProperty("items")[0].GetProperty("id").GetGuid());
        using var created = await PostAsync(reception, $"/api/v1/reception/practices/{app.PracticeId}/handovers",
            new { summary = "Synthetic handover" });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var handoverId = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var firstPage = await GetAsync(reception, worklistUrl + "?pageSize=1");
        var secondPage = await GetAsync(reception, worklistUrl + "?pageSize=1&pageNumber=2");
        Assert.Equal(2, firstPage.GetProperty("totalCount").GetInt64());
        Assert.Equal(2, secondPage.GetProperty("totalCount").GetInt64());
        Assert.Equal(new[] { waiting.Id, handoverId }.Order(),
            new[] { firstPage.GetProperty("items")[0].GetProperty("id").GetGuid(),
                secondPage.GetProperty("items")[0].GetProperty("id").GetGuid() }.Order());
        var handovers = await GetAsync(reception, worklistUrl + "?category=OpenHandover&pageSize=1");
        Assert.Equal(handoverId, handovers.GetProperty("items")[0].GetProperty("id").GetGuid());
        using var unauthorized = await reception.GetAsync($"/api/v1/reception/practices/{app.OtherPracticeId}/worklist", ct);
        Assert.True(unauthorized.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);

        var additional = new List<Guid>();
        await app.WithDbAsync(async db =>
        {
            for (var i = 1; i <= 8; i++)
            {
                var practiceId = Guid.NewGuid();
                var segmentId = Guid.NewGuid();
                var typeId = Guid.NewGuid();
                db.DoctorPractices.Add(DoctorPractice.Create(practiceId, app.DoctorId, $"Synthetic {i}",
                    $"Synthetic {i}", 1, 1, 1, "Synthetic address", 30, 31, app.DoctorUserId).Value);
                db.DoctorPracticeSegments.Add(DoctorPracticeSegment.CreateDefault(segmentId, practiceId, app.DoctorUserId).Value);
                db.DoctorPracticeVisitTypes.Add(DoctorPracticeVisitType.CreateDefault(typeId, practiceId,
                    DoctorPracticeVisitTypeCode.NewConsultation, app.DoctorUserId).Value);
                var ticket = WalkIn(practiceId, app.PatientId, app.Today, segmentId, typeId, now.AddSeconds(i));
                db.Tickets.Add(ticket);
                additional.Add(ticket.Id);
            }
            await db.SaveChangesAsync(ct);
        });

        before = commands.Reads;
        var multiple = await reader.ListPatientActiveAsync(app.PatientId, ct);
        Assert.Equal(3, commands.Reads - before);
        Assert.Equal(additional.AsEnumerable().Reverse().Append(waiting.Id), multiple.Select(t => t.TicketId));
        Assert.All(multiple.Take(8), row => Assert.Equal(0, row.PatientsAheadNow));
        Assert.Equal(1, multiple[^1].PatientsAheadNow);

        before = commands.Reads;
        Assert.Empty(await reader.ListPatientActiveAsync(Guid.NewGuid(), ct));
        Assert.Equal(1, commands.Reads - before);

        Ticket WalkIn(Guid practiceId, Guid patientId, DateOnly businessDate, Guid segmentId, Guid typeId, DateTime timestamp)
            => Ticket.CreateWalkIn(new TicketCreationSnapshot(Guid.NewGuid(), app.DoctorId, practiceId, patientId,
                null, businessDate, 1, TicketSource.WalkIn, segmentId, "Synthetic", "Synthetic", 0, typeId,
                "NewConsultation", "Synthetic", "Synthetic", 300, "Africa/Cairo", timestamp, timestamp,
                CheckInMode.WalkIn, app.DoctorUserId, null)).Value;
    }

    [Fact]
    public async Task Medical_overview_reads_do_not_grow_with_patient_visit_history()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new ReadCounter();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: commands);
        using var patient = await app.ClientAsync("patient");
        const string url = "/api/v1/patients/me/medical-record/overview?pageSize=5";
        await SeedVisitsAsync(1, 1);
        var before = commands.Reads;
        var small = await GetAsync(patient, url);
        var smallReads = commands.Reads - before;
        Assert.Equal(1, small.GetProperty("summary").GetProperty("completedVisitCount").GetInt32());

        await SeedVisitsAsync(2, 12);
        before = commands.Reads;
        var larger = await GetAsync(patient, url);
        Assert.Equal(smallReads, commands.Reads - before);
        Assert.Equal(12, larger.GetProperty("summary").GetProperty("completedVisitCount").GetInt32());
        Assert.Equal(5, larger.GetProperty("timeline").GetProperty("items").GetArrayLength());
        Assert.True(larger.GetProperty("timeline").GetProperty("hasMore").GetBoolean());

        Task SeedVisitsAsync(int first, int last) => app.WithDbAsync(async db =>
        {
            for (var number = first; number <= last; number++)
            {
                var time = app.Clock.UtcNow.AddMinutes(-number);
                var ticket = Ticket.CreateWalkIn(new TicketCreationSnapshot(Guid.NewGuid(), app.DoctorId, app.PracticeId,
                    app.PatientId, null, app.Today, number, TicketSource.WalkIn, app.SegmentId, "Synthetic", "Synthetic",
                    0, app.ConsultationTypeId, "NewConsultation", "Synthetic", "Synthetic", 300, "Africa/Cairo",
                    time, time, CheckInMode.WalkIn, app.DoctorUserId, null)).Value;
                Assert.True(ticket.Call(app.DoctorUserId, time).IsSuccess);
                Assert.True(ticket.StartVisit(app.DoctorUserId, time).IsSuccess);
                var encounter = MedicalEncounter.Start(ticket, app.DoctorUserId, time).Value;
                encounter.UpdateClinicalNotes("Synthetic clinical note", app.DoctorUserId, time);
                Assert.True(encounter.Complete(ticket, app.DoctorUserId, time, EncounterVisibility.Visible).IsSuccess);
                Assert.True(ticket.Complete(app.DoctorUserId, time).IsSuccess);
                db.Tickets.Add(ticket);
                db.MedicalEncounters.Add(encounter);
            }
            await db.SaveChangesAsync(ct);
        });
    }

    [Fact]
    public async Task Practice_and_reception_reads_are_batched_and_keep_active_assignment_scope()
    {
        var ct = TestContext.Current.CancellationToken;
        var commands = new ReadCounter();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: commands);
        using var doctor = await app.ClientAsync("doctor");
        using var reception = await app.ClientAsync("reception");
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<IWaslaDataStore>();

        var (practiceCount, smallPractices) = await ReadAsync(doctor, "/api/v1/doctors/me/practices");
        var (managementCount, smallReceptions) = await ReadAsync(doctor, "/api/v1/doctors/me/receptions");
        var (receptionCount, smallContexts) = await ReadAsync(reception, "/api/v1/reception/practices");
        Assert.Equal(1, smallPractices.GetArrayLength());
        Assert.Equal(1, smallReceptions[0].GetProperty("assignments").GetArrayLength());
        Assert.Equal(1, smallContexts.GetArrayLength());
        var before = commands.Reads;
        var originalSchedule = await store.ListDoctorSchedulesForDateAsync(app.DoctorId, app.Today, ct);
        var scheduleCount = commands.Reads - before;
        Assert.Equal(app.PracticeId, Assert.Single(originalSchedule.Periods).DoctorPracticeId);

        await app.WithDbAsync(async db =>
        {
            var assignedReception = await db.ReceptionPracticeAssignments
                .Where(a => a.Id == app.ReceptionAssignmentId).Select(a => a.ReceptionId).SingleAsync(ct);
            for (var i = 1; i <= 6; i++)
            {
                var practiceId = Guid.NewGuid();
                db.DoctorPractices.Add(DoctorPractice.Create(practiceId, app.DoctorId, $"Synthetic {i}", $"Synthetic {i}",
                    1, 1, 1, "Synthetic address", 30, 31, app.DoctorUserId).Value);
                db.DoctorPracticeSchedulePeriods.Add(DoctorPracticeSchedulePeriod.Create(Guid.NewGuid(), practiceId,
                    app.Today.DayOfWeek, new TimeOnly(9, 0), new TimeOnly(12, 0), 20, app.DoctorUserId).Value);
                var assignment = ReceptionPracticeAssignment.Create(Guid.NewGuid(), assignedReception, practiceId, app.DoctorUserId).Value;
                if (i % 2 == 0) assignment.Deactivate(app.DoctorUserId);
                db.ReceptionPracticeAssignments.Add(assignment);
                db.ReceptionPracticeAssignmentPermissions.Add(new ReceptionPracticeAssignmentPermission(Guid.NewGuid(),
                    assignment.Id, SystemPermissionIds.For(PermissionNames.PracticeTicketsView), app.DoctorUserId, app.Clock.UtcNow));
            }
            await db.SaveChangesAsync(ct);
        });

        var (largerPracticeCount, practices) = await ReadAsync(doctor, "/api/v1/doctors/me/practices");
        var (largerManagementCount, receptions) = await ReadAsync(doctor, "/api/v1/doctors/me/receptions");
        var (largerReceptionCount, contexts) = await ReadAsync(reception, "/api/v1/reception/practices");
        Assert.Equal(practiceCount, largerPracticeCount);
        Assert.Equal(managementCount, largerManagementCount);
        Assert.Equal(receptionCount, largerReceptionCount);
        Assert.Equal(7, practices.GetArrayLength());
        Assert.Equal(7, receptions[0].GetProperty("assignments").GetArrayLength());
        Assert.Equal(4, contexts.GetArrayLength());

        before = commands.Reads;
        var schedule = await store.ListDoctorSchedulesForDateAsync(app.DoctorId, app.Today, ct);
        Assert.Equal(scheduleCount, commands.Reads - before);
        Assert.Equal(7, schedule.Periods.Count);
        Assert.All(schedule.Periods, period => Assert.Equal(app.Today.DayOfWeek, period.DayOfWeek));
        Assert.DoesNotContain(schedule.Periods, period => period.DoctorPracticeId == app.OtherPracticeId);

        async Task<(int Reads, JsonElement Response)> ReadAsync(HttpClient client, string url)
        {
            var start = commands.Reads;
            var response = await GetAsync(client, url);
            return (commands.Reads - start, response);
        }
    }

    private sealed class ReadCounter : DbCommandInterceptor
    {
        public int Reads { get; private set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Reads++;
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }
}
