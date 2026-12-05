using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Features.OperatingFinance;
using Wasla.Domain.OperatingFinance;
using Wasla.Domain.Subscriptions;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed class Phase18OperatingFinanceApiTests
{
    private const string Base = "/api/v1/doctors/me";
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Atomic_paidnow_replay_reversal_resettlement_and_scope_denials(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor"); using var other = await app.ClientAsync("other-doctor");
        using var reception = await app.ClientAsync("reception"); using var patient = await app.ClientAsync("patient");
        var body = Expense(app, paidNow: true);
        using var created = await PostAsync(doctor, Base + "/expenses", body, "paid-now");
        Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var o = await GetAsync(doctor, Base + $"/expenses/obligations/{id}");
        Assert.Equal("Paid", o.GetProperty("status").GetString());
        var settlementId = o.GetProperty("activeSettlementId").GetGuid();
        using var replay = await PostAsync(doctor, Base + "/expenses", body, "paid-now");
        Assert.Equal(id, (await JsonAsync(replay)).GetProperty("id").GetGuid());
        using var changedKey = await PostAsync(doctor, Base + "/expenses", Expense(app, true, 651), "paid-now");
        Assert.Equal(HttpStatusCode.Conflict, changedKey.StatusCode);
        using var otherDetail = await other.GetAsync(Base + $"/expenses/obligations/{id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, otherDetail.StatusCode);
        using var receptionDetail = await reception.GetAsync(Base + $"/expenses/obligations/{id}", TestContext.Current.CancellationToken);
        using var patientDetail = await patient.GetAsync(Base + $"/expenses/obligations/{id}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, receptionDetail.StatusCode); Assert.Equal(HttpStatusCode.Forbidden, patientDetail.StatusCode);
        var receipt = await GetAsync(doctor, Base + $"/expense-settlements/{settlementId}/receipt");
        var reverseBody = new { businessDate = app.Today, reason = "wrong recorded method", rowVersion = o.GetProperty("rowVersion").GetString() };
        using var reversed = await PostAsync(doctor, Base + $"/expense-settlements/{settlementId}/reverse", reverseBody, "reverse");
        Assert.True(reversed.StatusCode == HttpStatusCode.OK, await reversed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        o = await GetAsync(doctor, Base + $"/expenses/obligations/{id}");
        using var doubled = await PostAsync(doctor, Base + $"/expense-settlements/{settlementId}/reverse",
            reverseBody with { }, "other-reverse");
        Assert.Equal(HttpStatusCode.Conflict, doubled.StatusCode);
        using var resettled = await PostAsync(doctor, Base + $"/expenses/obligations/{id}/settle", new
        { amount = 650, paidBusinessDate = app.Today, paymentMethod = "Cash", rowVersion = o.GetProperty("rowVersion").GetString() }, "resettle");
        Assert.Equal(HttpStatusCode.OK, resettled.StatusCode);
        var oldReceipt = await GetAsync(doctor, Base + $"/expense-settlements/{settlementId}/receipt");
        Assert.Equal(receipt.GetProperty("receiptNumber").GetString(), oldReceipt.GetProperty("receiptNumber").GetString());
        Assert.True(oldReceipt.GetProperty("isReversed").GetBoolean());
        await app.WithDbAsync(async db =>
        {
            var ct = TestContext.Current.CancellationToken;
            Assert.Equal(1, await db.OperatingObligations.CountAsync(ct));
            Assert.Equal(2, await db.OperatingSettlements.CountAsync(ct));
            Assert.Equal(1, await db.OperatingSettlementReversals.CountAsync(ct));
        });
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Paidnow_failure_rolls_back_root_history_and_idempotency_then_allows_retry(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql); using var doctor = await app.ClientAsync("doctor");
        using var fail = await PostAsync(doctor, Base + "/expenses", new
        {
            amount = 650, businessDate = app.Today, dueBusinessDate = app.Today, category = "Utilities", descriptionAr = "فاتورة",
            allocations = new[] { new { practiceId = app.PracticeId, percentage = 100 } }, reason = "invoice", paidNow = true,
            payment = new { amount = 650, paidBusinessDate = app.Today.AddDays(1), paymentMethod = "Cash" }
        }, "atomic-retry");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, fail.StatusCode);
        await app.WithDbAsync(async db =>
        { var ct = TestContext.Current.CancellationToken; Assert.Empty(await db.OperatingObligations.ToArrayAsync(ct));
            Assert.Empty(await db.OperatingFinanceHistories.ToArrayAsync(ct)); Assert.Empty(await db.FinancialIdempotencyRecords.Where(r => r.Operation.StartsWith("P18.")).ToArrayAsync(ct)); });
        using var retry = await PostAsync(doctor, Base + "/expenses", Expense(app, true), "atomic-retry");
        Assert.True(retry.StatusCode == HttpStatusCode.OK, await retry.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task Salary_and_recurring_generation_is_unique_and_variable_bill_is_not_autopaid(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql); using var doctor = await app.ClientAsync("doctor");
        Guid reception = Guid.Empty;
        await app.WithDbAsync(async db => reception = await db.Receptions.Where(r => r.OwnerDoctorId == app.DoctorId).Select(r => r.Id).SingleAsync(TestContext.Current.CancellationToken));
        var start = new DateOnly(app.Today.Year, app.Today.Month, 1);
        // This scenario exercises generation for a commercially covered first-of-month occurrence.
        await app.WithDbAsync(async db =>
        {
            var ct = TestContext.Current.CancellationToken;
            var period = await db.DoctorSubscriptions.SingleAsync(p => p.DoctorId == app.DoctorId, ct);
            var allocation = await db.PracticeSubscriptionAllocations.SingleAsync(a => a.DoctorPracticeId == app.PracticeId, ct);
            var coveredFrom = TimeZoneInfo.ConvertTimeToUtc(start.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"));
            db.Entry(period).Property(p => p.StartsAtUtc).CurrentValue = coveredFrom;
            db.Entry(allocation).Property(a => a.AllocatedFromUtc).CurrentValue = coveredFrom;
            await db.SaveChangesAsync(ct);
        });
        using var salary = await PostAsync(doctor, Base + "/reception-salary-plans", new
        { amount = 3000, dueDay = 1, effectiveFrom = start, receptionId = reception, descriptionAr = "راتب", allocations = new[] { new { practiceId = app.PracticeId, percentage = 100 } } }, "salary");
        Assert.True(salary.StatusCode == HttpStatusCode.OK, await salary.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var recurring = await PostAsync(doctor, Base + "/recurring-expense-plans", new
        { amount = 500, dueDay = 1, effectiveFrom = start, category = "Utilities", cadence = "Monthly", amountPolicy = "Variable", descriptionAr = "كهرباء", allocations = new[] { new { practiceId = app.PracticeId, percentage = 100 } } }, "recurring");
        Assert.Equal(HttpStatusCode.OK, recurring.StatusCode);
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var generator = scope.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>();
            Assert.Equal(2, await generator.GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken));
            Assert.Equal(0, await generator.GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken));
        }
        var list = await GetAsync(doctor, Base + "/expenses/obligations");
        var obligation = list.GetProperty("items")[0]; var id = obligation.GetProperty("id").GetGuid();
        Assert.False(obligation.GetProperty("actualAmountConfirmed").GetBoolean());
        using var premature = await PostAsync(doctor, Base + $"/expenses/obligations/{id}/settle", new
        { amount = 500, paidBusinessDate = app.Today, paymentMethod = "Cash", rowVersion = obligation.GetProperty("rowVersion").GetString() }, "premature");
        Assert.Equal(HttpStatusCode.Conflict, premature.StatusCode);
        using var confirmed = await PostAsync(doctor, Base + $"/expenses/obligations/{id}/confirm-actual", new
        { amount = 650, reason = "actual invoice", rowVersion = obligation.GetProperty("rowVersion").GetString() }, "confirm");
        Assert.True(confirmed.StatusCode == HttpStatusCode.OK, await confirmed.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        obligation = await GetAsync(doctor, Base + $"/expenses/obligations/{id}");
        Assert.Equal("Unpaid", obligation.GetProperty("status").GetString()); Assert.Equal(650, obligation.GetProperty("amount").GetDecimal());
    }
    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Generator_commits_each_plan_retries_an_rolled_back_plan_and_refreshes_commercial_coverage()
    {
        var ct = TestContext.Current.CancellationToken;
        var fault = new GenerationCommitFault();
        await using var app = await Phase13ApiFixture.CreateAsync(sqlServer: true, commands: fault);
        using var doctor = await app.ClientAsync("doctor");
        var firstMonth = new DateOnly(app.Today.Year, app.Today.Month, 1);
        var nextMonth = firstMonth.AddMonths(1);
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo");
        var coverageFrom = TimeZoneInfo.ConvertTimeToUtc(firstMonth.ToDateTime(TimeOnly.MinValue), zone);
        var nextCoverageFrom = TimeZoneInfo.ConvertTimeToUtc(nextMonth.ToDateTime(TimeOnly.MinValue), zone);
        await app.WithDbAsync(async db =>
        {
            var period = await db.DoctorSubscriptions.SingleAsync(p => p.DoctorId == app.DoctorId, ct);
            var allocation = await db.PracticeSubscriptionAllocations.SingleAsync(a => a.DoctorPracticeId == app.PracticeId, ct);
            db.Entry(period).Property(p => p.StartsAtUtc).CurrentValue = coverageFrom;
            db.Entry(period).Property(p => p.EndsAtUtc).CurrentValue = nextCoverageFrom.AddDays(40);
            db.Entry(allocation).Property(a => a.AllocatedFromUtc).CurrentValue = coverageFrom;
            await db.SaveChangesAsync(ct);
        });

        foreach (var amount in new[] { 500, 700 })
        {
            using var created = await PostAsync(doctor, Base + "/recurring-expense-plans", new
            {
                amount, dueDay = 1, effectiveFrom = firstMonth, category = "Utilities", cadence = "Monthly", amountPolicy = "Fixed",
                descriptionAr = $"مصروف {amount}", allocations = new[] { new { practiceId = app.PracticeId, percentage = 100 } }
            }, $"generation-{amount}");
            Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync(ct));
        }

        await using var scope = app.Services.CreateAsyncScope();
        var generator = scope.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>();
        fault.Armed = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => generator.GenerateAsync(app.DoctorId, ct));
        Assert.Equal("Synthetic failure before plan commit.", error.Message);
        await AssertObligationsAsync(1);

        await using var competitor = app.Services.CreateAsyncScope();
        var other = competitor.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>();
        var counts = await Task.WhenAll(generator.GenerateAsync(app.DoctorId, ct), other.GenerateAsync(app.DoctorId, ct));
        Assert.Contains(0, counts);
        Assert.Contains(1, counts);
        await AssertObligationsAsync(2);

        await app.WithDbAsync(async db =>
        {
            var allocation = await db.PracticeSubscriptionAllocations.SingleAsync(a => a.DoctorPracticeId == app.PracticeId, ct);
            Assert.True(allocation.Release(app.Clock.UtcNow, app.DoctorUserId, "Coverage change").IsSuccess);
            await db.SaveChangesAsync(ct);
        });
        app.Clock.UtcNow = nextCoverageFrom.AddHours(8);
        Assert.Equal(0, await generator.GenerateAsync(app.DoctorId, ct));
        await AssertObligationsAsync(2);
        await app.WithDbAsync(async db =>
        {
            var period = await db.DoctorSubscriptions.SingleAsync(p => p.DoctorId == app.DoctorId, ct);
            db.PracticeSubscriptionAllocations.Add(new PracticeSubscriptionAllocation(app.PracticeId, period.SubscriptionContractId,
                nextCoverageFrom, app.DoctorUserId));
            await db.SaveChangesAsync(ct);
        });
        Assert.Equal(2, await generator.GenerateAsync(app.DoctorId, ct));
        await AssertObligationsAsync(4);

        Task AssertObligationsAsync(int expected) => app.WithDbAsync(async db =>
        {
            var rows = await db.OperatingObligations.Select(row => new { row.PlanId, row.OccurrenceKey }).ToArrayAsync(ct);
            Assert.Equal(expected, rows.Length);
            Assert.Equal(expected, rows.Distinct().Count());
            Assert.Equal(expected, await db.OperatingFinanceHistories.CountAsync(row => row.Operation == "Generated", ct));
        });
    }

    private sealed class GenerationCommitFault : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        private int saves;

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (Armed && eventData.Context?.ChangeTracker.Entries<OperatingObligation>().Any() == true && ++saves == 2)
            {
                Armed = false;
                throw new InvalidOperationException("Synthetic failure before plan commit.");
            }
            return await base.SavedChangesAsync(eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task Sql_concurrent_full_settlements_have_one_winner_and_cross_doctor_allocations_are_rejected()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true); using var doctor = await app.ClientAsync("doctor");
        using var created = await PostAsync(doctor, Base + "/expenses", Expense(app, false), "unpaid");
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var id = (await JsonAsync(created)).GetProperty("id").GetGuid();
        var obligation = await GetAsync(doctor, Base + $"/expenses/obligations/{id}");
        var body = new { amount = 650, paidBusinessDate = app.Today, paymentMethod = "Cash", rowVersion = obligation.GetProperty("rowVersion").GetString() };
        var responses = await Task.WhenAll(PostAsync(doctor, Base + $"/expenses/obligations/{id}/settle", body, "race-a"),
            PostAsync(doctor, Base + $"/expenses/obligations/{id}/settle", body, "race-b"));
        try { Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK); Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict); }
        finally { foreach (var r in responses) r.Dispose(); }
        await app.WithDbAsync(async db =>
        {
            var duplicateId = Guid.NewGuid(); var duplicateReceipt = "OPS-" + duplicateId.ToString("N");
            var duplicate = await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [OperatingSettlements] ([Id], [DoctorId], [ObligationId], [ObligationRevisionId], [ReceiptNumber], [AmountMinorUnits],
                    [CurrencyCode], [PaymentMethod], [Reference], [BusinessDate], [ReportTimeZoneId], [BackdateReason], [ActorApplicationUserId], [RecordedAtUtc])
                SELECT {duplicateId}, [DoctorId], [ObligationId], [ObligationRevisionId], {duplicateReceipt}, [AmountMinorUnits],
                    [CurrencyCode], [PaymentMethod], [Reference], [BusinessDate], [ReportTimeZoneId], [BackdateReason], [ActorApplicationUserId], [RecordedAtUtc]
                FROM [OperatingSettlements] WHERE [ObligationId] = {id};
                """, TestContext.Current.CancellationToken));
            Assert.Equal(51018, duplicate.Number);
        });
        using var cross = await PostAsync(doctor, Base + "/expenses", new
        { amount = 1, businessDate = app.Today, dueBusinessDate = app.Today, category = "Other", descriptionAr = "اختبار",
            allocations = new[] { new { practiceId = app.OtherPracticeId, percentage = 100 } }, reason = "scope test" }, "cross");
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cross.StatusCode);
        await app.WithDbAsync(async db =>
        {
            var invalid = OperatingObligation.Create(Guid.NewGuid(), app.DoctorId, OperatingObligationKind.OneTimeExpense,
                null, null, null, app.Today, app.Today, 1, ExpenseAmountPolicy.Fixed, ExpenseCategoryCode.Other,
                "اختبار", null, [new(app.OtherPracticeId, 100)], app.DoctorUserId, app.Clock.UtcNow).Value;
            db.OperatingObligations.Add(invalid);
            await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync(TestContext.Current.CancellationToken));
        });
    }
    private static object Expense(Phase13ApiFixture app, bool paidNow, decimal amount = 650) => new
    {
        amount, businessDate = app.Today, dueBusinessDate = app.Today, category = "Utilities", descriptionAr = "فاتورة كهرباء",
        allocations = new[] { new { practiceId = app.PracticeId, percentage = 100 } }, reason = "invoice", paidNow,
        payment = paidNow ? new { amount, paidBusinessDate = app.Today, paymentMethod = "Cash" } : null
    };
}
