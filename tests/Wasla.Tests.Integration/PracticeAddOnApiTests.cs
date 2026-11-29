using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Configuration;
using Wasla.Application.Features.OperatingFinance;
using Wasla.Application.Features.Reporting;
using Wasla.Application.Features.Subscriptions;
using Wasla.Application.Persistence;
using Wasla.Domain.OperatingFinance;
using Wasla.Domain.Reporting;
using Wasla.Domain.Subscriptions;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed partial class PracticeAddOnApiTests
{
    private const string Doctor = "/api/v1/doctors/me";
    private const string Admin = "/api/v1/admin";
    private const string Finance = "FINANCIAL_MANAGEMENT";
    private const string Scheduling = "ADVANCED_SCHEDULING";
    private const string Insights = "ADVANCED_INSIGHTS";
    private const string Reports = "REPORTING_EXPORT";
    private const string Comparison = "CROSS_PRACTICE_COMPARISON";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Owner_reaccepts_stale_multi_module_quote_and_admin_confirms_once(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        using var other = await app.ClientAsync("other-doctor");
        var source = await StarterAsync(app, doctor, admin);
        var practice = app.PracticeId;
        using var invalid = await PostAsync(doctor, AddOns(practice) + "/quote", new { codes = new[] { Comparison } });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        using var wrongOwner = await PostAsync(other, AddOns(practice) + "/quote", new { codes = new[] { Finance } });
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        var proposed = new[] { Finance, Scheduling };
        var quote = await SendAsync(doctor, AddOns(practice) + "/quote", new { codes = proposed });
        Assert.Equal(278m, quote.GetProperty("quote").GetProperty("amountPayable").GetDecimal());
        using var usedPaymentKey = await PostAsync(doctor, AddOns(practice) + "/requests", new { codes = proposed, quoteVersion = Version(quote) }, "addon-source-payment");
        Assert.Equal(HttpStatusCode.Conflict, usedPaymentKey.StatusCode);
        var pending = await SendAsync(doctor, AddOns(practice) + "/requests", new { codes = proposed, quoteVersion = Version(quote) });
        Assert.Equal("PendingPayment", pending.GetProperty("status").GetString());
        Assert.False(await EntitledAsync(app, practice, "OPERATING_EXPENSES"));
        using var duplicate = await PostAsync(doctor, AddOns(practice) + "/requests", new { codes = proposed, quoteVersion = Version(quote) });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        var id = pending.GetProperty("id").GetGuid();
        var adminRequest = $"{Admin}/add-on-requests/{id}";
        var doctorRequest = $"{Doctor}/add-on-requests/{id}";
        using var forbidden = await PostAsync(doctor, adminRequest + "/approve", new { rowVersion = Row(pending), quoteVersion = Version(quote), amountReceived = 278m });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(1);
        using var stale = await PostAsync(admin, adminRequest + "/approve", new { rowVersion = Row(pending), quoteVersion = Version(quote), amountReceived = 278m });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var revised = await GetAsync(doctor, doctorRequest + "/quote");
        var accepted = await SendAsync(doctor, doctorRequest + "/accept-quote", new { rowVersion = Row(pending), quoteVersion = Version(revised) });
        var amount = revised.GetProperty("quote").GetProperty("amountPayable").GetDecimal();
        using var wrong = await PostAsync(admin, adminRequest + "/approve", new { rowVersion = Row(accepted), quoteVersion = Version(revised), amountReceived = amount - 1 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, wrong.StatusCode);
        var confirmation = new { rowVersion = Row(accepted), quoteVersion = Version(revised), amountReceived = amount, paidAtUtc = app.Clock.UtcNow.AddHours(-3) };
        var confirmed = await SendAsync(admin, adminRequest + "/approve", confirmation, "addon-confirm-retry");
        var replay = await SendAsync(admin, adminRequest + "/approve", confirmation, "addon-confirm-retry");
        Assert.Equal(confirmed.GetProperty("id").GetGuid(), replay.GetProperty("id").GetGuid());
        Assert.True(await EntitledAsync(app, practice, "OPERATING_EXPENSES"));
        Assert.False(await EntitledAsync(app, app.OtherPracticeId, "OPERATING_EXPENSES"));
        await app.WithDbAsync(async db =>
        {
            var rows = await db.PracticeAddOnPeriods.Where(p => p.PurchaseRequestId == id).ToArrayAsync();
            Assert.Equal(2, rows.Length);
            Assert.All(rows, row =>
            {
                Assert.Equal(app.Clock.UtcNow, row.StartsAtUtc);
                Assert.Equal(source.GetProperty("endsAtUtc").GetDateTime(), row.EndsAtUtc);
            });
            var payment = await db.SubscriptionPayments.Include(p => p.Lines).SingleAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnPurchase);
            Assert.Equal(amount, payment.Lines.Sum(l => l.CashAmount));
            Assert.Equal(2, payment.Lines.Count);
        });
        app.Clock.UtcNow = source.GetProperty("endsAtUtc").GetDateTime();
        Assert.False(await EntitledAsync(app, practice, "OPERATING_EXPENSES"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Add_on_credit_reduces_upgrade_without_backdating_added_base_features(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        app.Clock.UtcNow = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var period = await StarterAsync(app, doctor, admin);
        var subscriptionId = period.GetProperty("id").GetGuid();
        var contract = period.GetProperty("subscriptionContractId").GetGuid();
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(15);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(5);
        var source = await GetAsync(admin, $"{Admin}/subscriptions/{subscriptionId}");
        var preview = await GetAsync(doctor, $"{Doctor}/subscriptions/{contract}/upgrade-preview?targetPlan=PROFESSIONAL");
        var change = await SendAsync(doctor, $"{Doctor}/subscriptions/{contract}/change-requests", new
        { rowVersion = Row(source), changeType = "Upgrade", targetPlanCode = "PROFESSIONAL", addOnQuoteVersion = Version(preview) });
        var request = change.GetProperty("changeRequests")[0];
        var path = $"{Admin}/subscriptions/{subscriptionId}/change-requests/{request.GetProperty("id").GetGuid()}";
        var quote = await GetAsync(admin, path + "/upgrade-quote");
        Assert.Equal(50m, quote.GetProperty("appliedCredit").GetDecimal());
        Assert.Equal(450m, quote.GetProperty("amountPayable").GetDecimal());
        var reviewed = await SendAsync(admin, path + "/approve", new
        { rowVersion = Row(source), changeRowVersion = Row(request), addOnQuoteVersion = Version(quote), amountReceived = 450m });
        Assert.Equal(999m, reviewed.GetProperty("subscription").GetProperty("priceAmount").GetDecimal());
        Assert.Equal("Superseded", reviewed.GetProperty("addOns")[0].GetProperty("status").GetString());
        await using var scope = app.Services.CreateAsyncScope();
        var store = scope.ServiceProvider.GetRequiredService<ISubscriptionDataStore>();
        var windows = await store.ReadWindowsAsync(app.DoctorId, app.Clock.UtcNow, TestContext.Current.CancellationToken);
        var schedule = Assert.Single(windows, w => w.PracticeId == app.PracticeId && w.SubscriptionId == subscriptionId &&
            w.FeatureCode == "ADVANCED_SEGMENTS_PRIORITY_QUOTA");
        Assert.Equal(app.Clock.UtcNow, schedule.StartsAtUtc);
        Assert.False(schedule.Contains(app.Clock.UtcNow.AddTicks(-1)));
        Assert.True(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
    }

    [Fact]
    public async Task Credit_is_capped_at_base_difference_and_zero_cash_upgrade_is_audited()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance, Scheduling, "RECEPTION_HANDOVER", Reports]);
        var contract = period.GetProperty("subscriptionContractId").GetGuid();
        var basePath = $"{Admin}/subscriptions/{period.GetProperty("id").GetGuid()}";
        var current = await GetAsync(admin, basePath);
        var preview = await GetAsync(doctor, $"{Doctor}/subscriptions/{contract}/upgrade-preview?targetPlan=PROFESSIONAL");
        var change = await SendAsync(doctor, $"{Doctor}/subscriptions/{contract}/change-requests",
            new { rowVersion = Row(current), changeType = "Upgrade", targetPlanCode = "PROFESSIONAL", addOnQuoteVersion = Version(preview) });
        var request = change.GetProperty("changeRequests")[0];
        var path = $"{basePath}/change-requests/{request.GetProperty("id").GetGuid()}";
        var quote = await GetAsync(admin, path + "/upgrade-quote");
        Assert.Equal(526m, quote.GetProperty("calculatedCredit").GetDecimal());
        Assert.Equal(500m, quote.GetProperty("appliedCredit").GetDecimal());
        Assert.Equal(0m, quote.GetProperty("amountPayable").GetDecimal());
        await SendAsync(admin, path + "/approve", new { rowVersion = Row(current), changeRowVersion = Row(request), amountReceived = 0m, addOnQuoteVersion = Version(quote) });
        await app.WithDbAsync(async db =>
        {
            var payment = await db.SubscriptionPayments.Include(p => p.Lines).SingleAsync(p => p.PaymentType == SubscriptionPaymentType.UpgradeDifference);
            Assert.Equal(0m, payment.Amount);
            Assert.Equal(500m, Assert.Single(payment.Lines).CreditAmount);
            var credits = await db.PracticeAddOnCredits.ToArrayAsync();
            Assert.Equal(4, credits.Length);
            Assert.Equal(500m, credits.Sum(c => c.AppliedAmount));
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Upgrade_requires_owner_acceptance_after_credit_breakdown_changes(bool sql, bool creditDisappears)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var otherDoctor = await app.ClientAsync("other-doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var periodId = period.GetProperty("id").GetGuid();
        var contractId = period.GetProperty("subscriptionContractId").GetGuid();
        var contractPath = $"{Doctor}/subscriptions/{contractId}";
        var source = await GetAsync(admin, $"{Admin}/subscriptions/{periodId}");
        var preview = await GetAsync(doctor, contractPath + "/upgrade-preview?targetPlan=PROFESSIONAL");
        var intent = new { rowVersion = Row(source), changeType = "Upgrade", targetPlanCode = "PROFESSIONAL" };
        using var noAcceptance = await PostAsync(doctor, contractPath + "/change-requests", intent);
        Assert.Equal(HttpStatusCode.Conflict, noAcceptance.StatusCode);
        var submitted = await SendAsync(doctor, contractPath + "/change-requests",
            new { intent.rowVersion, intent.changeType, intent.targetPlanCode, addOnQuoteVersion = Version(preview) });
        var request = Assert.Single(submitted.GetProperty("changeRequests").EnumerateArray());
        Assert.Equal(Version(preview), Version(request.GetProperty("acceptedUpgradeQuote")));
        var requestId = request.GetProperty("id").GetGuid();
        var ownerPath = $"{contractPath}/change-requests/{requestId}";
        var adminPath = $"{Admin}/subscriptions/{periodId}/change-requests/{requestId}";

        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(2);
        if (creditDisappears)
            await app.WithDbAsync(async db =>
            {
                (await db.PracticeAddOnPeriods.SingleAsync()).Supersede(app.Clock.UtcNow);
                await db.SaveChangesAsync();
            });
        var revised = await GetAsync(doctor, ownerPath + "/upgrade-quote");
        Assert.NotEqual(preview.GetProperty("calculatedCredit").GetDecimal(), revised.GetProperty("calculatedCredit").GetDecimal());
        Assert.Equal(creditDisappears ? 0 : 1, revised.GetProperty("credits").GetArrayLength());
        Assert.Equal(Version(revised), Version(await GetAsync(admin, adminPath + "/upgrade-quote")));
        var approval = new { rowVersion = Row(source), changeRowVersion = Row(request), addOnQuoteVersion = Version(revised), amountReceived = revised.GetProperty("amountPayable").GetDecimal() };
        using var unaccepted = await PostAsync(admin, adminPath + "/approve", approval);
        Assert.Equal(HttpStatusCode.Conflict, unaccepted.StatusCode);
        await app.WithDbAsync(async db =>
        {
            Assert.False(await db.SubscriptionPayments.AnyAsync(p => p.PaymentType == SubscriptionPaymentType.UpgradeDifference));
            Assert.Empty(await db.PracticeAddOnCredits.ToArrayAsync());
        });
        var revisedAcceptance = new { rowVersion = Row(request), quoteVersion = Version(revised) };
        using var wrongOwner = await PostAsync(otherDoctor, ownerPath + "/accept-upgrade-quote", revisedAcceptance);
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);
        using var wrongRole = await PostAsync(admin, ownerPath + "/accept-upgrade-quote", revisedAcceptance);
        Assert.Equal(HttpStatusCode.Forbidden, wrongRole.StatusCode);
        using var staleQuote = await PostAsync(doctor, ownerPath + "/accept-upgrade-quote", new { rowVersion = Row(request), quoteVersion = Version(preview) });
        Assert.Equal(HttpStatusCode.Conflict, staleQuote.StatusCode);
        const string acceptKey = "accept-revised-upgrade";
        var accepted = await SendAsync(doctor, ownerPath + "/accept-upgrade-quote", revisedAcceptance, acceptKey);
        var updated = Assert.Single(accepted.GetProperty("changeRequests").EnumerateArray());
        Assert.Equal(Version(revised), updated.GetProperty("acceptedUpgradeQuoteVersion").GetString());
        Assert.Equal(revised.GetProperty("credits").GetRawText(), updated.GetProperty("acceptedUpgradeQuote").GetProperty("credits").GetRawText());
        Assert.NotEqual(Row(request), Row(updated));
        var replayed = await SendAsync(doctor, ownerPath + "/accept-upgrade-quote", revisedAcceptance, acceptKey);
        Assert.Equal(Row(updated), Row(Assert.Single(replayed.GetProperty("changeRequests").EnumerateArray())));
        using var staleRow = await PostAsync(admin, adminPath + "/approve", approval);
        Assert.Equal(HttpStatusCode.Conflict, staleRow.StatusCode);

        var confirmedBody = new { approval.rowVersion, changeRowVersion = Row(updated), approval.addOnQuoteVersion, approval.amountReceived };
        const string paymentKey = "confirm-revised-upgrade";
        await SendAsync(admin, adminPath + "/approve", confirmedBody, paymentKey);
        await SendAsync(admin, adminPath + "/approve", confirmedBody, paymentKey);
        using var duplicate = await PostAsync(admin, adminPath + "/approve", confirmedBody);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
        await app.WithDbAsync(async db =>
        {
            var payment = await db.SubscriptionPayments.SingleAsync(p => p.PaymentType == SubscriptionPaymentType.UpgradeDifference);
            Assert.Equal(approval.amountReceived, payment.Amount);
            Assert.Equal(creditDisappears ? 0 : 1, await db.PracticeAddOnCredits.CountAsync());
            Assert.Single(await db.SubscriptionHistories.Where(h => h.EventType == "UpgradeQuoteAccepted").ToArrayAsync());
        });
    }

    [Fact]
    public async Task Catalog_repricing_requires_new_acceptance_and_preserves_an_existing_grant()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var route = AddOns(app.PracticeId);
        var codes = new[] { Scheduling };
        var quote = await SendAsync(doctor, route + "/quote", new { codes });
        var pending = await SendAsync(doctor, route + "/requests", new { codes, quoteVersion = Version(quote) });
        var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(app.Services.GetRequiredService<IConfiguration>());
        configuration["SubscriptionCatalog:AddOns:ADVANCED_SCHEDULING:MonthlyPrice"] = "139";
        configuration["SubscriptionCatalog:AddOns:ADVANCED_SCHEDULING:AnnualPrice"] = "1390";
        configuration["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:MonthlyPrice"] = "159";
        configuration["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:AnnualPrice"] = "1590";
        configuration.Reload();
        var requestId = pending.GetProperty("id").GetGuid();
        using var stale = await PostAsync(admin, $"{Admin}/add-on-requests/{requestId}/approve",
            new { rowVersion = Row(pending), quoteVersion = Version(quote), amountReceived = 129m });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var current = await GetAsync(doctor, $"{Doctor}/add-on-requests/{requestId}/quote");
        Assert.Equal(139m, current.GetProperty("quote").GetProperty("amountPayable").GetDecimal());
        await app.WithDbAsync(async db => Assert.Equal(149m, (await db.PracticeAddOnPeriods.SingleAsync()).FullPeriodPrice));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Explicit_renewal_selection_binds_paid_future_allocations_and_grants_at_the_boundary(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        var subscriptionId = period.GetProperty("id").GetGuid();
        var contract = period.GetProperty("subscriptionContractId").GetGuid();
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance, Scheduling]);
        var allocation = (await GetAsync(doctor, Allocation(app.PracticeId))).GetProperty("allocation");
        var retained = new[] { new { practiceId = app.PracticeId, allocationId = allocation.GetProperty("id").GetGuid(), receptionIds = Array.Empty<Guid>() } };
        var selection = new { productCode = "FULL_PLATFORM", planCode = "STARTER", billingCycle = "Annual" };
        var addOns = new[] { new { practiceId = app.PracticeId, codes = new[] { Finance, Insights } } };
        var renewPath = $"{Doctor}/subscriptions/{contract}/renewal-";
        var preview = await SendAsync(doctor, renewPath + "preview", new { selection, retainedAllocations = retained, addOnSelections = addOns });
        var quote = preview.GetProperty("addOnQuote");
        Assert.Equal(3480m, quote.GetProperty("addOnAmount").GetDecimal());
        var adminPath = $"{Admin}/subscriptions/{subscriptionId}";
        var source = await GetAsync(admin, adminPath);
        await SendAsync(doctor, renewPath + "selection", new
        {
            rowVersion = Row(source), selection, retainedAllocations = retained, addOnSelections = addOns, addOnQuoteVersion = Version(quote)
        });
        var paid = await SendAsync(admin, adminPath + "/renew", new
        { rowVersion = Row(source), amountReceived = quote.GetProperty("amountPayable").GetDecimal(), addOnQuoteVersion = Version(quote) });
        Assert.All(paid.GetProperty("addOns").EnumerateArray(), row => Assert.Equal("Scheduled", row.GetProperty("status").GetString()));
        using var release = await PostAsync(doctor, Allocation(app.PracticeId) + "/release", new { rowVersion = Row(allocation) });
        Assert.Equal(HttpStatusCode.Conflict, release.StatusCode);
        Assert.False(await EntitledAsync(app, app.PracticeId, "ADVANCED_RULE_BASED_INSIGHTS"));
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();
        Assert.True(await EntitledAsync(app, app.PracticeId, "ADVANCED_RULE_BASED_INSIGHTS"));
        Assert.True(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        Assert.False(await EntitledAsync(app, app.PracticeId, "ADVANCED_SEGMENTS_PRIORITY_QUOTA"));
    }

    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Transfer_and_renewal_confirmation_cannot_both_consume_the_same_retained_allocation()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var source = await StarterAsync(app, doctor, admin);
        var target = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "concurrent-renewal-target");
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var practicePath = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, practicePath)).GetProperty("allocation");
        var allocationId = allocation.GetProperty("id").GetGuid();
        var sourceContractId = source.GetProperty("subscriptionContractId").GetGuid();
        var targetContractId = target.GetProperty("subscriptionContractId").GetGuid();
        var transfer = new
        {
            targetContractId, continuedReceptionIds = Array.Empty<Guid>(), retainedAddOnCodes = new[] { Finance }, allocationVersion = Row(allocation)
        };
        var transferQuote = await SendAsync(doctor, practicePath + "/transfer-quote", transfer);
        Assert.Equal(0m, transferQuote.GetProperty("quote").GetProperty("amountPayable").GetDecimal());
        var selection = new { productCode = "FULL_PLATFORM", planCode = "STARTER", billingCycle = "Monthly" };
        var retained = new[] { new { practiceId = app.PracticeId, allocationId, receptionIds = Array.Empty<Guid>() } };
        var addOns = new[] { new { practiceId = app.PracticeId, codes = new[] { Finance } } };
        var renewalPath = $"{Doctor}/subscriptions/{sourceContractId}/renewal-";
        var renewalQuote = (await SendAsync(doctor, renewalPath + "preview", new { selection, retainedAllocations = retained, addOnSelections = addOns })).GetProperty("addOnQuote");
        var adminPath = $"{Admin}/subscriptions/{source.GetProperty("id").GetGuid()}";
        var period = await GetAsync(admin, adminPath);
        await SendAsync(doctor, renewalPath + "selection", new
        {
            rowVersion = Row(period), selection, retainedAllocations = retained, addOnSelections = addOns, addOnQuoteVersion = Version(renewalQuote)
        });
        var move = PostAsync(doctor, practicePath + "/transfer-requests", new { selection = transfer, quoteVersion = Version(transferQuote) });
        var renew = PostAsync(admin, adminPath + "/renew", new
        {
            rowVersion = Row(period), amountReceived = renewalQuote.GetProperty("amountPayable").GetDecimal(), addOnQuoteVersion = Version(renewalQuote)
        });
        await Task.WhenAll(move, renew);
        using var transferResult = await move;
        using var renewalResult = await renew;
        Assert.True(transferResult.IsSuccessStatusCode ^ renewalResult.IsSuccessStatusCode,
            $"Transfer returned {transferResult.StatusCode} and renewal returned {renewalResult.StatusCode}.");
        var expectedConflict = transferResult.IsSuccessStatusCode ? renewalResult : transferResult;
        Assert.Equal(HttpStatusCode.Conflict, expectedConflict.StatusCode);
        var current = (await GetAsync(doctor, practicePath)).GetProperty("allocation");
        Assert.Equal(renewalResult.IsSuccessStatusCode ? sourceContractId : targetContractId, current.GetProperty("subscriptionContractId").GetGuid());
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(renewalResult.IsSuccessStatusCode ? 1 : 0, await db.SubscriptionPayments.CountAsync(p => p.PaymentType == SubscriptionPaymentType.Renewal));
            Assert.Equal(transferResult.IsSuccessStatusCode ? 1 : 0, await db.PracticeAddOnCredits.CountAsync());
            Assert.Equal(2, await db.PracticeAddOnPeriods.CountAsync());
        });
    }

    [Fact]
    public async Task Late_annual_to_monthly_downgrade_only_keeps_explicitly_selected_add_ons()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var subscriptionId = await SubscriptionTestData.ReplaceAsync(app, "PROFESSIONAL", cycle: BillingCycle.Annual);
        var adminPath = $"{Admin}/subscriptions/{subscriptionId}";
        var source = (await GetAsync(admin, adminPath)).GetProperty("subscription");
        var contract = source.GetProperty("subscriptionContractId").GetGuid();
        var allocation = (await GetAsync(doctor, Allocation(app.PracticeId))).GetProperty("allocation");
        var retained = new[] { new { practiceId = app.PracticeId, allocationId = allocation.GetProperty("id").GetGuid(), receptionIds = Array.Empty<Guid>() } };
        var selection = new { productCode = "FULL_PLATFORM", planCode = "STARTER", billingCycle = "Monthly" };
        var addOns = new[] { new { practiceId = app.PracticeId, codes = new[] { Finance } } };
        var renewPath = $"{Doctor}/subscriptions/{contract}/renewal-";

        app.Clock.UtcNow = source.GetProperty("endsAtUtc").GetDateTime().AddDays(2);
        await SubscriptionApiTests.Process(app, subscriptionId);
        var expired = await GetAsync(admin, adminPath);
        Assert.False(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        var preview = await SendAsync(doctor, renewPath + "preview", new { selection, retainedAllocations = retained, addOnSelections = addOns });
        var quote = preview.GetProperty("addOnQuote");
        Assert.Equal(149m, quote.GetProperty("addOnAmount").GetDecimal());
        Assert.Equal(648m, quote.GetProperty("amountPayable").GetDecimal());
        var saved = await SendAsync(doctor, renewPath + "selection", new
        {
            rowVersion = Row(expired), selection, retainedAllocations = retained, addOnSelections = addOns, addOnQuoteVersion = Version(quote)
        });
        var configuration = Assert.IsAssignableFrom<IConfigurationRoot>(app.Services.GetRequiredService<IConfiguration>());
        configuration["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:MonthlyPrice"] = "159";
        configuration["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:AnnualPrice"] = "1590";
        configuration.Reload();
        using var stale = await PostAsync(admin, adminPath + "/renew",
            new { rowVersion = Row(expired), amountReceived = 648m, addOnQuoteVersion = Version(quote) });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var conflict = (await JsonAsync(stale)).GetProperty("errors")[0];
        Assert.Equal("Subscription.AddOnQuoteChanged", conflict.GetProperty("code").GetString());
        using var revised = JsonDocument.Parse(conflict.GetProperty("details").GetString()!);
        Assert.Equal(658m, revised.RootElement.GetProperty("amountPayable").GetDecimal());
        var revisedPreview = await SendAsync(doctor, renewPath + "preview", new { selection, retainedAllocations = retained, addOnSelections = addOns });
        var revisedVersion = Version(revisedPreview.GetProperty("addOnQuote"));
        Assert.Equal(revisedVersion, Version(revised.RootElement));
        await SendAsync(doctor, renewPath + "selection", new
        {
            rowVersion = Row(expired), changeRowVersion = Row(saved.GetProperty("changeRequests")[0]), selection,
            retainedAllocations = retained, addOnSelections = addOns, addOnQuoteVersion = revisedVersion
        });
        var renewal = new { rowVersion = Row(expired), amountReceived = 658m, addOnQuoteVersion = revisedVersion };
        var first = await SendAsync(admin, adminPath + "/renew", renewal, "explicit-late-renewal");
        var replay = await SendAsync(admin, adminPath + "/renew", renewal, "explicit-late-renewal");
        Assert.Equal(first.GetProperty("subscription").GetProperty("id").GetGuid(), replay.GetProperty("subscription").GetProperty("id").GetGuid());
        Assert.Equal(app.Clock.UtcNow, first.GetProperty("subscription").GetProperty("startsAtUtc").GetDateTime());
        Assert.Equal(app.Clock.UtcNow.AddMonths(1), first.GetProperty("subscription").GetProperty("endsAtUtc").GetDateTime());
        Assert.True(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        Assert.False(await EntitledAsync(app, app.PracticeId, "ADVANCED_SEGMENTS_PRIORITY_QUOTA"));
        await app.WithDbAsync(async db => Assert.Single(await db.SubscriptionPayments.Where(p => p.PaymentType == SubscriptionPaymentType.Renewal).ToArrayAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Paid_transfer_preserves_source_until_confirmation_and_carries_only_applied_value(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var source = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(10);
        var target = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "addon-transfer-target");
        var path = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, path)).GetProperty("allocation");
        var selection = new
        {
            targetContractId = target.GetProperty("subscriptionContractId").GetGuid(), continuedReceptionIds = Array.Empty<Guid>(),
            retainedAddOnCodes = new[] { Finance }, allocationVersion = Row(allocation)
        };
        var quoted = await SendAsync(doctor, path + "/transfer-quote", selection);
        var price = quoted.GetProperty("quote").GetProperty("amountPayable").GetDecimal();
        Assert.Equal(48m, price);
        var submitted = await SendAsync(doctor, path + "/transfer-requests", new { selection, quoteVersion = Version(quoted) });
        Assert.Equal(JsonValueKind.Null, submitted.GetProperty("confirmedOnUtc").ValueKind);
        var requestId = submitted.GetProperty("id").GetGuid();
        var confirmPath = $"{Admin}/practice-transfer-requests/{requestId}/approve";
        using var underpaid = await PostAsync(admin, confirmPath, new { rowVersion = Row(submitted), quoteVersion = Version(quoted), amountReceived = price - 1 });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, underpaid.StatusCode);
        Assert.Equal(allocation.GetProperty("id").GetGuid(), (await GetAsync(doctor, path)).GetProperty("allocation").GetProperty("id").GetGuid());
        await SendAsync(admin, confirmPath, new { rowVersion = Row(submitted), quoteVersion = Version(quoted), amountReceived = price });
        await app.WithDbAsync(async db =>
        {
            var replacement = await db.PracticeAddOnPeriods.SingleAsync(p => p.SubscriptionId == target.GetProperty("id").GetGuid());
            var original = await db.PracticeAddOnPeriods.SingleAsync(p => p.SubscriptionId == source.GetProperty("id").GetGuid());
            Assert.Equal(149m, replacement.EffectivePaidAmount);
            Assert.Equal(101m, replacement.AppliedCreditAmount);
            Assert.Equal(app.Clock.UtcNow, original.SupersededAtUtc);
            var credit = await db.PracticeAddOnCredits.SingleAsync(c => c.Id == original.Id);
            Assert.Equal(replacement.Id, credit.ReplacementId);
            Assert.Equal(price, replacement.CashPaidAmount);
        });
        var targetPeriodId = target.GetProperty("id").GetGuid();
        var targetAdminPath = $"{Admin}/subscriptions/{targetPeriodId}";
        var targetDetails = await GetAsync(admin, targetAdminPath);
        var preview = await GetAsync(doctor, $"{Doctor}/subscriptions/{selection.targetContractId}/upgrade-preview?targetPlan=PROFESSIONAL");
        var upgrade = await SendAsync(doctor, $"{Doctor}/subscriptions/{selection.targetContractId}/change-requests",
            new { rowVersion = Row(targetDetails), changeType = "Upgrade", targetPlanCode = "PROFESSIONAL", addOnQuoteVersion = Version(preview) });
        var upgradeRequest = upgrade.GetProperty("changeRequests")[0];
        var upgradePath = $"{targetAdminPath}/change-requests/{upgradeRequest.GetProperty("id").GetGuid()}";
        var upgradeQuote = await GetAsync(admin, upgradePath + "/upgrade-quote");
        Assert.Equal(149m, upgradeQuote.GetProperty("appliedCredit").GetDecimal());
        await SendAsync(admin, upgradePath + "/approve", new
        {
            rowVersion = Row(targetDetails), changeRowVersion = Row(upgradeRequest), addOnQuoteVersion = Version(upgradeQuote), amountReceived = 351m
        });
        await app.WithDbAsync(async db =>
        {
            var replacement = await db.PracticeAddOnPeriods.SingleAsync(p => p.SubscriptionId == targetPeriodId);
            var credit = await db.PracticeAddOnCredits.SingleAsync(c => c.Id == replacement.Id);
            Assert.Equal(149m, credit.AppliedAmount);
            Assert.Equal(2, await db.PracticeAddOnCredits.CountAsync());
        });
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Expired_transfer_is_replaced_once_and_cancelled_without_moving_or_charging()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var otherDoctor = await app.ClientAsync("other-doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(10);
        var target = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "replace-transfer-target");
        var allocationPath = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, allocationPath)).GetProperty("allocation");
        var selection = new
        {
            targetContractId = target.GetProperty("subscriptionContractId").GetGuid(), continuedReceptionIds = Array.Empty<Guid>(),
            retainedAddOnCodes = new[] { Finance }, allocationVersion = Row(allocation)
        };
        var quote = await SendAsync(doctor, allocationPath + "/transfer-quote", selection);
        var submitPath = allocationPath + "/transfer-requests";
        var submittedBody = new { selection, quoteVersion = Version(quote) };
        var submissions = await Task.WhenAll(PostAsync(doctor, submitPath, submittedBody), PostAsync(doctor, submitPath, submittedBody));
        using var winner = Assert.Single(submissions, r => r.StatusCode == HttpStatusCode.OK);
        using var loser = Assert.Single(submissions, r => r.StatusCode == HttpStatusCode.Conflict);
        var original = await JsonAsync(winner);
        var originalId = original.GetProperty("id").GetGuid();
        const string queue = Admin + "/practice-transfer-requests";
        const string historyPath = Doctor + "/practice-transfer-requests";
        Assert.Equal(originalId, Assert.Single((await GetAsync(admin, queue)).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());

        app.Clock.UtcNow = quote.GetProperty("expiresAtUtc").GetDateTime();
        Assert.Equal(0, (await GetAsync(admin, queue)).GetProperty("total").GetInt32());
        Assert.Equal("Stale", Assert.Single((await GetAsync(doctor, historyPath)).GetProperty("items").EnumerateArray()).GetProperty("status").GetString());
        object Approve(JsonElement request) => new
        {
            rowVersion = Row(request), quoteVersion = Version(request.GetProperty("accepted")),
            amountReceived = request.GetProperty("accepted").GetProperty("quote").GetProperty("amountPayable").GetDecimal()
        };
        using var expired = await PostAsync(admin, $"{queue}/{originalId}/approve", Approve(original));
        Assert.Equal(HttpStatusCode.Conflict, expired.StatusCode);
        Assert.Contains("Subscription.AddOnTransferQuoteExpired", await expired.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        using var wrongOwner = await PostAsync(otherDoctor, $"{historyPath}/{originalId}/cancel", new { rowVersion = Row(original) });
        Assert.Equal(HttpStatusCode.NotFound, wrongOwner.StatusCode);

        var revised = await SendAsync(doctor, allocationPath + "/transfer-quote", selection);
        Assert.NotEqual(Version(quote), Version(revised));
        var replaces = new { requestId = originalId, rowVersion = Row(original) };
        var replacement = new { selection, quoteVersion = Version(revised), replaces };
        var replacements = await Task.WhenAll(PostAsync(doctor, submitPath, replacement), PostAsync(doctor, submitPath, replacement));
        using var replacementWinner = Assert.Single(replacements, r => r.StatusCode == HttpStatusCode.OK);
        using var replacementLoser = Assert.Single(replacements, r => r.StatusCode == HttpStatusCode.Conflict);
        var current = await JsonAsync(replacementWinner);
        var currentId = current.GetProperty("id").GetGuid();
        Assert.NotEqual(originalId, currentId);
        Assert.Equal(currentId, Assert.Single((await GetAsync(admin, queue)).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        using var obsolete = await PostAsync(admin, $"{queue}/{originalId}/approve", Approve(original));
        Assert.Equal(HttpStatusCode.Conflict, obsolete.StatusCode);

        var config = Assert.IsAssignableFrom<IConfigurationRoot>(app.Services.GetRequiredService<IConfiguration>());
        config["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:MonthlyPrice"] = "159";
        config["SubscriptionCatalog:AddOns:FINANCIAL_MANAGEMENT:AnnualPrice"] = "1590";
        config.Reload();
        Assert.Equal(0, (await GetAsync(admin, queue)).GetProperty("total").GetInt32());
        using var repriced = await PostAsync(admin, $"{queue}/{currentId}/approve", Approve(current));
        Assert.Equal(HttpStatusCode.Conflict, repriced.StatusCode);
        Assert.Contains("Subscription.AddOnQuoteChanged", await repriced.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        var cancelPath = $"{historyPath}/{currentId}/cancel";
        var cancelled = await SendAsync(doctor, cancelPath, new { rowVersion = Row(current) }, "cancel-replacement");
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        Assert.Equal(Row(cancelled), Row(await SendAsync(doctor, cancelPath, new { rowVersion = Row(current) }, "cancel-replacement")));
        using var cancelledApproval = await PostAsync(admin, $"{queue}/{currentId}/approve", Approve(current));
        Assert.Equal(HttpStatusCode.Conflict, cancelledApproval.StatusCode);
        Assert.Empty((await GetAsync(admin, queue + "?size=1")).GetProperty("items").EnumerateArray());
        var history = (await GetAsync(doctor, historyPath)).GetProperty("items").EnumerateArray().ToArray();
        Assert.Equal("Superseded", history.Single(r => r.GetProperty("id").GetGuid() == originalId).GetProperty("status").GetString());
        Assert.Equal("Cancelled", history.Single(r => r.GetProperty("id").GetGuid() == currentId).GetProperty("status").GetString());
        Assert.Equal(allocation.GetProperty("id").GetGuid(), (await GetAsync(doctor, allocationPath)).GetProperty("allocation").GetProperty("id").GetGuid());
        await app.WithDbAsync(async db =>
        {
            Assert.False(await db.SubscriptionPayments.AnyAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnTransfer));
            Assert.Empty(await db.PracticeAddOnCredits.ToArrayAsync());
            Assert.Null((await db.PracticeAddOnPeriods.SingleAsync()).SupersededAtUtc);
        });

        var finalQuote = await SendAsync(doctor, allocationPath + "/transfer-quote", selection);
        var final = await SendAsync(doctor, submitPath, new { selection, quoteVersion = Version(finalQuote) });
        var finalPath = $"{queue}/{final.GetProperty("id").GetGuid()}/approve";
        await SendAsync(admin, finalPath, Approve(final), "approve-live-transfer");
        await SendAsync(admin, finalPath, Approve(final), "approve-live-transfer");
        await app.WithDbAsync(async db =>
        {
            Assert.Single(await db.SubscriptionPayments.Where(p => p.PaymentType == SubscriptionPaymentType.AddOnTransfer).ToArrayAsync());
            Assert.Single(await db.PracticeAddOnCredits.ToArrayAsync());
            Assert.Single(await db.PracticeSubscriptionAllocations.Where(a => a.DoctorPracticeId == app.PracticeId && a.ReleasedAtUtc == null).ToArrayAsync());
        });
    }

    [Fact]
    public async Task Rejected_and_cancelled_add_on_requests_remain_unpaid_and_grant_no_coverage()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var codes = new[] { Finance };
        var route = AddOns(app.PracticeId);
        using var included = await PostAsync(doctor, route + "/quote", new { codes });
        Assert.Equal(HttpStatusCode.Conflict, included.StatusCode);
        await StarterAsync(app, doctor, admin);
        var quote = await SendAsync(doctor, route + "/quote", new { codes });
        var toCancel = await SendAsync(doctor, route + "/requests", new { codes, quoteVersion = Version(quote) });
        var cancelled = await SendAsync(doctor, $"{Doctor}/add-on-requests/{toCancel.GetProperty("id").GetGuid()}/cancel", new { rowVersion = Row(toCancel) });
        Assert.Equal("Cancelled", cancelled.GetProperty("status").GetString());
        var toReject = await SendAsync(doctor, route + "/requests", new { codes, quoteVersion = Version(quote) });
        var id = toReject.GetProperty("id").GetGuid();
        var rejected = await SendAsync(admin, $"{Admin}/add-on-requests/{id}/reject", new { rowVersion = Row(toReject), reason = "Cash not received" });
        Assert.Equal("Rejected", rejected.GetProperty("status").GetString());
        using var denied = await PostAsync(admin, $"{Admin}/add-on-requests/{id}/approve",
            new { rowVersion = Row(rejected), quoteVersion = Version(quote), amountReceived = 149m });
        Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);
        Assert.False(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        await app.WithDbAsync(async db => Assert.False(await db.SubscriptionPayments.AnyAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnPurchase)));
    }

    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Confirmation_racing_the_expiry_worker_cannot_create_a_payment_at_the_exclusive_end()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        var periodId = period.GetProperty("id").GetGuid();
        var codes = new[] { Finance };
        var route = AddOns(app.PracticeId);
        var quote = await SendAsync(doctor, route + "/quote", new { codes });
        var request = await SendAsync(doctor, route + "/requests", new { codes, quoteVersion = Version(quote) });
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();

        var approve = PostAsync(admin, $"{Admin}/add-on-requests/{request.GetProperty("id").GetGuid()}/approve", new
        {
            rowVersion = Row(request), quoteVersion = Version(quote), amountReceived = quote.GetProperty("quote").GetProperty("amountPayable").GetDecimal()
        });
        await Task.WhenAll(approve, SubscriptionApiTests.Process(app, periodId));
        using var response = await approve;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("Subscription.AddOnScopeChanged", (await JsonAsync(response)).GetProperty("errors")[0].GetProperty("code").GetString());
        await SubscriptionApiTests.Process(app, periodId);
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(SubscriptionStatus.Expired, (await db.DoctorSubscriptions.SingleAsync(p => p.Id == periodId)).Status);
            Assert.Equal(PracticeAddOnRequestStatus.PendingPayment, (await db.PracticeAddOnRequests.SingleAsync()).Status);
            Assert.Equal(0, await db.PracticeAddOnPeriods.CountAsync());
            Assert.Equal(0, await db.SubscriptionPayments.CountAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnPurchase));
        });
    }

    [Fact]
    public async Task Doctor_confirms_zero_cash_booking_only_transfer_and_source_add_on_ends()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var pending = await SendAsync(doctor, $"{Doctor}/subscriptions/selection",
            new { productCode = "ONLINE_BOOKING_ONLY", planCode = "BOOKING_ONLY", billingCycle = "Monthly", selectedPracticeCount = 1 });
        var booking = pending.GetProperty("subscription");
        await SendAsync(admin, $"{Admin}/subscriptions/{booking.GetProperty("id").GetGuid()}/activate", new { rowVersion = Row(pending), amountReceived = 50m });
        var route = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, route)).GetProperty("allocation");
        var selection = new
        {
            targetContractId = booking.GetProperty("subscriptionContractId").GetGuid(), continuedReceptionIds = Array.Empty<Guid>(),
            retainedAddOnCodes = new[] { Finance }, allocationVersion = Row(allocation)
        };
        var quote = await SendAsync(doctor, route + "/transfer-quote", selection);
        Assert.Equal(0m, quote.GetProperty("quote").GetProperty("amountPayable").GetDecimal());
        var result = await SendAsync(doctor, route + "/transfer-requests", new { selection, quoteVersion = Version(quote) });
        Assert.Equal(app.Clock.UtcNow, result.GetProperty("confirmedOnUtc").GetDateTime());
        Assert.True(await EntitledAsync(app, app.PracticeId, "ONLINE_BOOKING"));
        Assert.False(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.PracticeAddOnPeriods.CountAsync());
            Assert.Equal(0m, (await db.PracticeAddOnCredits.SingleAsync()).AppliedAmount);
            Assert.False(await db.SubscriptionPayments.AnyAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnTransfer));
        });
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Competing_manual_confirmations_produce_one_grant_and_one_payment()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        var codes = new[] { Finance };
        var quote = await SendAsync(doctor, AddOns(app.PracticeId) + "/quote", new { codes });
        var request = await SendAsync(doctor, AddOns(app.PracticeId) + "/requests", new { codes, quoteVersion = Version(quote) });
        var path = $"{Admin}/add-on-requests/{request.GetProperty("id").GetGuid()}/approve";
        var body = new { rowVersion = Row(request), quoteVersion = Version(quote), amountReceived = 149m };
        var responses = await Task.WhenAll(PostAsync(admin, path, body, "addon-parallel-one"), PostAsync(admin, path, body, "addon-parallel-two"));
        try
        {
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.OK);
            Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Conflict);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(1, await db.PracticeAddOnPeriods.CountAsync());
            Assert.Equal(1, await db.SubscriptionPayments.CountAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnPurchase));
            var original = await db.PracticeSubscriptionAllocations.SingleAsync(a => a.DoctorPracticeId == app.PracticeId && a.ReleasedAtUtc != null);
            var basePeriod = await db.DoctorSubscriptions.SingleAsync(p => p.SubscriptionContractId == original.SubscriptionContractId);
            var addOn = await db.PracticeAddOnPeriods.SingleAsync();
            var overlap = await Assert.ThrowsAsync<SqlException>(() => db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO dbo.PracticeAddOnPeriods (Id, SubscriptionId, AllocationId, Code, BillingCycle, Currency, CatalogVersion,
                    FullPeriodPrice, CashPaidAmount, AppliedCreditAmount, PurchasedDays, StartsAtUtc, EndsAtUtc, CreatedOnUtc)
                VALUES ({Guid.NewGuid()}, {basePeriod.Id}, {original.Id}, {addOn.Code}, {(int)basePeriod.BillingCycle!.Value}, {basePeriod.Currency},
                    {basePeriod.CatalogVersion}, {1490m}, {0m}, {0m}, {365}, {addOn.StartsAtUtc}, {basePeriod.EndsAtUtc}, {addOn.StartsAtUtc});
                """, TestContext.Current.CancellationToken));
            Assert.Equal(51064, overlap.Number);
        });
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Failed_payment_line_save_rolls_back_all_modules_cash_and_request_completion()
    {
        var failure = new PaymentLineWriteFailure();
        await using var app = await Phase13ApiFixture.CreateAsync(true, failure);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        var codes = new[] { Finance, Scheduling };
        var quote = await SendAsync(doctor, AddOns(app.PracticeId) + "/quote", new { codes });
        var pending = await SendAsync(doctor, AddOns(app.PracticeId) + "/requests", new { codes, quoteVersion = Version(quote) });
        var id = pending.GetProperty("id").GetGuid();
        var route = $"{Admin}/add-on-requests/{id}/approve";
        var body = new { rowVersion = Row(pending), quoteVersion = Version(quote), amountReceived = 278m };
        failure.Arm();
        using var failed = await PostAsync(admin, route, body, "addon-persistence-retry");
        Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(PracticeAddOnRequestStatus.PendingPayment, (await db.PracticeAddOnRequests.SingleAsync(r => r.Id == id)).Status);
            Assert.False(await db.PracticeAddOnPeriods.AnyAsync());
            Assert.False(await db.SubscriptionPayments.AnyAsync(p => p.PaymentType == SubscriptionPaymentType.AddOnPurchase));
            Assert.False(await db.SubscriptionMutationReceipts.AnyAsync(r => r.IdempotencyKey == "addon-persistence-retry"));
        });
        await SendAsync(admin, route, body, "addon-persistence-retry");
        await app.WithDbAsync(async db => Assert.Equal(2, await db.PracticeAddOnPeriods.CountAsync()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Proven_expense_stays_payable_after_add_on_expiry_and_new_expenses_are_denied(bool sql)
    {
        await using var app = await Phase13ApiFixture.CreateAsync(sql);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var created = await SendAsync(doctor, $"{Doctor}/expenses", new
        {
            amount = 100m, businessDate = app.Today, dueBusinessDate = app.Today, category = "Utilities", descriptionAr = "فاتورة",
            allocations = new[] { new { practiceId = app.PracticeId, percentage = 100m } }, reason = "Invoice", paidNow = false
        });
        var obligation = created.GetProperty("id").GetGuid();
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();
        var route = $"{Doctor}/expenses/obligations/{obligation}";
        var historical = await GetAsync(doctor, route);
        Assert.Equal(100m, historical.GetProperty("amount").GetDecimal());
        var settled = await SendAsync(doctor, route + "/settle", new { amount = 100m, paidBusinessDate = app.Today, paymentMethod = "Cash", rowVersion = Row(historical) });
        var paid = await GetAsync(doctor, route);
        await SendAsync(doctor, $"{Doctor}/expense-settlements/{settled.GetProperty("id").GetGuid()}/reverse",
            new { businessDate = app.Today, reason = "Correct the cash receipt", rowVersion = Row(paid) });
        var reversed = await GetAsync(doctor, route);
        await SendAsync(doctor, route + "/settle", new { amount = 100m, paidBusinessDate = app.Today, paymentMethod = "Cash", rowVersion = Row(reversed) });
        using var denied = await PostAsync(doctor, $"{Doctor}/expenses", new
        {
            amount = 1m, businessDate = app.Today, dueBusinessDate = app.Today, category = "Other", descriptionAr = "فاتورة",
            allocations = new[] { new { practiceId = app.PracticeId, percentage = 100m } }, reason = "Uncovered", paidNow = false
        });
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        await app.WithDbAsync(async db =>
        {
            var proof = await db.Set<OperatingCommitmentCoverage>().SingleAsync();
            Assert.Equal(app.PracticeId, proof.PracticeId);
            Assert.NotNull(proof.AddOnPeriodId);
        });
    }

    [Fact]
    public async Task Comparison_requires_two_report_enabled_practices_and_recommendation_prices_remaining_modules()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var planA = await StarterAsync(app, doctor, admin);
        var planB = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "compare-second-contract");
        var b = (await SendAsync(doctor, $"{Doctor}/practices", new
        {
            nameAr = "العيادة الثانية", governorateId = 1, cityId = 1, areaId = 1, detailedAddress = "Address",
            latitude = 30m, longitude = 31m, subscriptionContractId = planB.GetProperty("subscriptionContractId").GetGuid()
        })).GetProperty("id").GetGuid();
        await PurchaseAsync(doctor, admin, app.PracticeId, [Reports, Comparison]);
        await PurchaseAsync(doctor, admin, b, [Reports]);
        using var before = await doctor.GetAsync($"{Doctor}/reports/practice-comparison", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        var path = $"{Doctor}/subscriptions/{planA.GetProperty("subscriptionContractId").GetGuid()}/upgrade-recommendations";
        var recommendations = await SendAsync(doctor, path, new[] { new { practiceId = app.PracticeId, codes = new[] { Finance, Scheduling, "RECEPTION_HANDOVER" } } });
        var professional = Assert.Single(recommendations.EnumerateArray(), row => row.GetProperty("targetPlan").GetString() == "PROFESSIONAL");
        Assert.Equal(1224m, professional.GetProperty("currentFullPeriodCost").GetDecimal());
        Assert.Equal(1198m, professional.GetProperty("targetFullPeriodCost").GetDecimal());
        Assert.True(professional.GetProperty("recommended").GetBoolean());
        await PurchaseAsync(doctor, admin, b, [Comparison]);
        var report = await GetAsync(doctor, $"{Doctor}/reports/practice-comparison");
        Assert.Equal(new[] { app.PracticeId, b }.Order(), report.GetProperty("scope").GetProperty("practiceIds").EnumerateArray().Select(id => id.GetGuid()).Order());
        var catalog = await GetAsync(doctor, $"{Doctor}/reports/catalog");
        var entry = Assert.Single(catalog.EnumerateArray(), d => d.GetProperty("reportCode").GetString() == "practice-comparison");
        Assert.DoesNotContain(entry.GetProperty("allowedFilters").EnumerateArray(), f => f.GetString() == "practiceId");
    }

    [Fact]
    public async Task Recurring_occurrences_can_catch_up_with_original_coverage_and_skip_uncovered_dates_after_restoration()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        var periodId = period.GetProperty("id").GetGuid();
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        await SendAsync(doctor, $"{Doctor}/recurring-expense-plans", new
        {
            amount = 500m, dueDay = 20, effectiveFrom = app.Today.AddDays(1), category = "Utilities", cadence = "Monthly",
            amountPolicy = "Variable", descriptionAr = "فاتورة", allocations = new[] { new { practiceId = app.PracticeId, percentage = 100m } }
        });
        var adminPath = $"{Admin}/subscriptions/{periodId}";
        var source = await GetAsync(admin, adminPath);
        await SendAsync(admin, adminPath + "/renew", new { rowVersion = Row(source), amountReceived = 499m });
        app.Clock.UtcNow = new DateTime(2026, 11, 5, 9, 0, 0, DateTimeKind.Utc);
        Assert.False(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        await using (var first = app.Services.CreateAsyncScope())
            Assert.Equal(2, await first.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>().GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken));
        var historical = (await GetAsync(doctor, $"{Doctor}/expenses/obligations")).GetProperty("items")[0];
        await SendAsync(doctor, $"{Doctor}/expenses/obligations/{historical.GetProperty("id").GetGuid()}/confirm-actual",
            new { amount = 510m, reason = "Verified supplier invoice", rowVersion = Row(historical) });
        app.Clock.UtcNow = new DateTime(2026, 12, 2, 9, 0, 0, DateTimeKind.Utc);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        await using var second = app.Services.CreateAsyncScope();
        Assert.Equal(0, await second.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>().GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken));
        await app.WithDbAsync(async db =>
        {
            Assert.Equal(2, await db.OperatingObligations.CountAsync());
            Assert.Equal(3, await db.Set<OperatingCommitmentCoverage>().CountAsync(p => p.AddOnPeriodId != null));
        });
    }

    [Fact, Trait("Category", "SQLServerConcurrency")]
    public async Task Generation_racing_a_practice_release_preserves_the_eligible_occurrence_proof()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        app.Clock.UtcNow = new DateTime(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        var path = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, path)).GetProperty("allocation");
        await SendAsync(doctor, $"{Doctor}/recurring-expense-plans", new
        {
            amount = 500m, dueDay = 20, effectiveFrom = app.Today.AddDays(1), category = "Utilities", cadence = "Monthly",
            amountPolicy = "Fixed", descriptionAr = "فاتورة", allocations = new[] { new { practiceId = app.PracticeId, percentage = 100m } }
        });
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(2);
        await using var scope = app.Services.CreateAsyncScope();
        var generator = scope.ServiceProvider.GetRequiredService<IOperatingObligationGenerator>();
        var generate = generator.GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken);
        var release = PostAsync(doctor, path + "/release", new { rowVersion = Row(allocation) });
        await Task.WhenAll(generate, release);
        using var result = await release;
        Assert.True(result.IsSuccessStatusCode, await result.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Equal(1, await generate);
        Assert.False(await EntitledAsync(app, app.PracticeId, "OPERATING_EXPENSES"));
        Assert.Equal(0, await generator.GenerateAsync(app.DoctorId, TestContext.Current.CancellationToken));
        await app.WithDbAsync(async db =>
        {
            Assert.Single(await db.OperatingObligations.ToArrayAsync());
            var proof = await db.Set<OperatingCommitmentCoverage>().SingleAsync();
            Assert.Equal(allocation.GetProperty("id").GetGuid(), proof.AllocationId);
            Assert.Equal(period.GetProperty("id").GetGuid(), proof.SubscriptionId);
            Assert.NotNull(proof.AddOnPeriodId);
            Assert.True(proof.EffectiveAtUtc < app.Clock.UtcNow);
        });
    }

    [Fact]
    public async Task Scheduling_expiry_reverts_new_bookings_to_neutral_priority_and_preserves_existing_snapshots()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        using var patient = await app.ClientAsync("patient");
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Scheduling]);
        var segmentsPath = $"{Doctor}/practices/{app.PracticeId}/segments";
        var initial = Assert.Single((await GetAsync(doctor, segmentsPath)).EnumerateArray());
        var segmentPath = $"{segmentsPath}/{app.SegmentId}";
        var ct = TestContext.Current.CancellationToken;
        using var configured = await doctor.PutAsJsonAsync(segmentPath,
            new { nameAr = "الشريحة", nameEn = "Segment", priority = 17, isActive = true, rowVersion = Row(initial) }, ct);
        Assert.True(configured.IsSuccessStatusCode, await configured.Content.ReadAsStringAsync(ct));
        var saved = await JsonAsync(configured);
        var first = await SendAsync(patient, "/api/v1/reservations", SubscriptionReservationCapabilityTests.Booking(app));
        var basePath = $"{Admin}/subscriptions/{period.GetProperty("id").GetGuid()}";
        var subscription = await GetAsync(admin, basePath);
        await SendAsync(admin, basePath + "/renew", new { rowVersion = Row(subscription), amountReceived = 499m });
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();
        using var basicEdit = await doctor.PutAsJsonAsync(segmentPath,
            new { nameAr = "تعديل الاسم", nameEn = "Updated segment", isActive = true, rowVersion = Row(saved) }, ct);
        Assert.True(basicEdit.IsSuccessStatusCode, await basicEdit.Content.ReadAsStringAsync(ct));
        Assert.Equal(17, (await JsonAsync(basicEdit)).GetProperty("priority").GetInt32());
        var second = await SendAsync(patient, "/api/v1/reservations", SubscriptionReservationCapabilityTests.Booking(app));
        await app.WithDbAsync(async db =>
        {
            var oldBooking = await db.Reservations.SingleAsync(r => r.Id == first.GetProperty("reservationId").GetGuid(), ct);
            var newBooking = await db.Reservations.SingleAsync(r => r.Id == second.GetProperty("reservationId").GetGuid(), ct);
            Assert.Equal(17, oldBooking.SegmentPrioritySnapshot);
            Assert.Equal(0, newBooking.SegmentPrioritySnapshot);
        });
    }

    [Fact]
    public async Task Expired_handover_add_on_keeps_history_and_disables_record_actions()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, ["RECEPTION_HANDOVER"]);
        var path = $"{Doctor}/practices/{app.PracticeId}/handovers";
        var handover = await SendAsync(doctor, path, new { summary = "Pending administrative follow-up" });
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();
        var detail = $"{path}/{handover.GetProperty("id").GetGuid()}";
        var historical = await GetAsync(doctor, detail);
        Assert.All(historical.GetProperty("availableActions").EnumerateArray(), a => Assert.False(a.GetProperty("allowed").GetBoolean()));
        var history = await GetAsync(doctor, detail + "/history");
        Assert.Single(history.GetProperty("items").EnumerateArray());
        using var blocked = await PostAsync(doctor, detail + "/close", new { rowVersion = Row(historical), outcome = "Completed follow-up" });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
    }

    [Fact]
    public async Task Insights_stay_practice_scoped_under_one_contract_and_expire_to_historical_reads()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var periodId = await SubscriptionTestData.ReplaceAsync(app, "PROFESSIONAL");
        var period = (await GetAsync(admin, $"{Admin}/subscriptions/{periodId}")).GetProperty("subscription");
        var second = await SendAsync(doctor, $"{Doctor}/practices", new
        {
            nameAr = "العيادة الثانية", governorateId = 1, cityId = 1, areaId = 1, detailedAddress = "Address", latitude = 30m, longitude = 31m,
            subscriptionContractId = period.GetProperty("subscriptionContractId").GetGuid()
        });
        var b = second.GetProperty("id").GetGuid();
        await PurchaseAsync(doctor, admin, app.PracticeId, [Insights]);
        Assert.True(await EntitledAsync(app, app.PracticeId, "ADVANCED_RULE_BASED_INSIGHTS"));
        Assert.False(await EntitledAsync(app, b, "ADVANCED_RULE_BASED_INSIGHTS"));
        using var secondScope = await doctor.GetAsync($"{Doctor}/insights?practiceId={b}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, secondScope.StatusCode);
        var insightId = Guid.NewGuid();
        await app.WithDbAsync(async db =>
        {
            var detail = new DoctorInsightResponse(insightId, app.PracticeId, "WaitToFirstCall", "الانتظار", "Wait time",
                "ارتفاع الانتظار", "Wait time increased", new(app.Today.AddDays(-7), app.Today.AddDays(-1)),
                new(app.Today.AddDays(-14), app.Today.AddDays(-8)), 15m, 5m, 300m, 20m, 100m, 20m, 20, app.Clock.UtcNow,
                "بيانات تشغيلية", "Operational evidence", ReportDataStatus.Complete, "راجع سير العمل", "Review the workflow",
                DoctorInsightState.Acknowledged, true, null, []);
            var tracked = new DoctorInsightFollowUp(insightId, app.DoctorId, app.PracticeId, detail.MetricCode,
                JsonSerializer.Serialize(detail, JsonSerializerOptions.Web), app.DoctorUserId, app.Clock.UtcNow);
            Assert.True(tracked.Transition(DoctorInsightState.Acknowledged, "Reviewed the evidence", app.DoctorUserId, app.Clock.UtcNow).IsSuccess);
            db.Add(tracked);
            await db.SaveChangesAsync();
        });
        app.Clock.UtcNow = period.GetProperty("endsAtUtc").GetDateTime();
        Assert.False(await EntitledAsync(app, app.PracticeId, "ADVANCED_RULE_BASED_INSIGHTS"));
        var historical = await GetAsync(doctor, $"{Doctor}/insights/{insightId}");
        Assert.All(historical.GetProperty("availableActions").EnumerateArray(), a => Assert.False(a.GetProperty("allowed").GetBoolean()));
        var list = await GetAsync(doctor, $"{Doctor}/insights");
        Assert.Equal(insightId, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("insightId").GetGuid());
        using var blocked = await PostAsync(doctor, $"{Doctor}/insights/{insightId}/resolve",
            new { rowVersion = Row(historical), reason = "Reviewed" });
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
    }

    [Fact]
    public async Task Finance_report_uses_only_financially_entitled_practices_among_the_reporting_practices()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var original = await GetAsync(doctor, Allocation(app.PracticeId));
        var premiumContract = original.GetProperty("allocation").GetProperty("subscriptionContractId").GetGuid();
        await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance, Reports]);
        var second = await SendAsync(doctor, $"{Doctor}/practices", new
        {
            nameAr = "العيادة الثانية", governorateId = 1, cityId = 1, areaId = 1, detailedAddress = "Address",
            latitude = 30m, longitude = 31m, subscriptionContractId = premiumContract
        });
        var secondId = second.GetProperty("id").GetGuid();
        object Expense(decimal amount, params Guid[] practices) => new
        {
            amount, businessDate = app.Today, dueBusinessDate = app.Today, category = "Utilities", descriptionAr = "فاتورة",
            allocations = practices.Select(id => new { practiceId = id, percentage = 100m / practices.Length }).ToArray(), reason = "Invoice", paidNow = false
        };
        await SendAsync(doctor, $"{Doctor}/expenses", Expense(100m, app.PracticeId));
        await SendAsync(doctor, $"{Doctor}/expenses", Expense(350m, secondId));
        var target = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "report-finance-mixed");
        var allocation = (await GetAsync(doctor, Allocation(secondId))).GetProperty("allocation");
        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(10);
        await SendAsync(doctor, Allocation(secondId) + "/move", new
        {
            targetSubscriptionContractId = target.GetProperty("subscriptionContractId").GetGuid(), continuedReceptionIds = Array.Empty<Guid>(), rowVersion = Row(allocation)
        });
        await PurchaseAsync(doctor, admin, secondId, [Reports]);
        var report = await GetAsync(doctor, $"{Doctor}/reports/operating-finance");
        Assert.Equal(app.PracticeId, Assert.Single(report.GetProperty("scope").GetProperty("practiceIds").EnumerateArray()).GetGuid());
        var outstanding = Assert.Single(report.GetProperty("metrics").EnumerateArray(), m => m.GetProperty("metricCode").GetString() == "AllOutstandingAsOf");
        Assert.Equal(100m, outstanding.GetProperty("value").GetDecimal());
        using var mixed = await PostAsync(doctor, $"{Doctor}/expenses", Expense(200m, app.PracticeId, secondId));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, mixed.StatusCode);
    }

    private static string Allocation(Guid practice) => $"{Doctor}/practices/{practice}/subscription-allocation";
    private static string AddOns(Guid practice) => $"{Doctor}/practices/{practice}/add-ons";
    private static string Version(JsonElement quote) => quote.GetProperty("quoteVersion").GetString()!;
    private static string Row(JsonElement resource) => resource.GetProperty("rowVersion").GetString()!;

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Remediation_migration_preserves_legacy_transfers_and_closes_duplicate_pending_rows()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        await StarterAsync(app, doctor, admin);
        await PurchaseAsync(doctor, admin, app.PracticeId, [Finance]);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(10);
        var target = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "migration-transfer-target");
        var path = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, path)).GetProperty("allocation");
        var selection = new
        {
            targetContractId = target.GetProperty("subscriptionContractId").GetGuid(), continuedReceptionIds = Array.Empty<Guid>(),
            retainedAddOnCodes = new[] { Finance }, allocationVersion = Row(allocation)
        };
        var quote = await SendAsync(doctor, path + "/transfer-quote", selection);
        var original = await SendAsync(doctor, path + "/transfer-requests", new { selection, quoteVersion = Version(quote) });
        var originalId = original.GetProperty("id").GetGuid();
        var duplicateId = Guid.NewGuid();
        var confirmedId = Guid.NewGuid();
        var ct = TestContext.Current.CancellationToken;
        await app.WithDbAsync(async db =>
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261129165321_PracticeLevelSubscriptionAddOns", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO [PracticeAddOnTransfers] ([Id], [DoctorId], [PracticeId], [SourceAllocationId], [TargetPeriodId],
                    [AcceptedQuoteJson], [RequestedBy], [CreatedOnUtc], [ConfirmedBy], [ConfirmedOnUtc], [ResultAllocationId])
                SELECT {duplicateId}, [DoctorId], [PracticeId], [SourceAllocationId], [TargetPeriodId], [AcceptedQuoteJson], [RequestedBy],
                    DATEADD(second, -1, [CreatedOnUtc]), NULL, NULL, NULL FROM [PracticeAddOnTransfers] WHERE [Id] = {originalId}
                UNION ALL
                SELECT {confirmedId}, [DoctorId], [PracticeId], [SourceAllocationId], [TargetPeriodId], [AcceptedQuoteJson], [RequestedBy],
                    DATEADD(second, -2, [CreatedOnUtc]), [RequestedBy], [CreatedOnUtc], [SourceAllocationId]
                    FROM [PracticeAddOnTransfers] WHERE [Id] = {originalId};
                """, ct);
            await migrator.MigrateAsync(cancellationToken: ct);
            await migrator.MigrateAsync(cancellationToken: ct);
            var rows = await db.PracticeAddOnTransfers.AsNoTracking().ToDictionaryAsync(r => r.Id, ct);
            Assert.Equal(3, rows.Count);
            Assert.Equal(PracticeAddOnTransferStatus.PendingPayment, rows[originalId].Status);
            Assert.Equal(PracticeAddOnTransferStatus.Confirmed, rows[confirmedId].Status);
            Assert.Equal(PracticeAddOnTransferStatus.Superseded, rows[duplicateId].Status);
            Assert.NotNull(rows[duplicateId].ClosedOnUtc);
            Assert.Null(rows[originalId].QuoteExpiresAtUtc);
            Assert.All(rows.Values, r => Assert.Equal(rows[originalId].AcceptedQuoteJson, r.AcceptedQuoteJson));
        });
        var pending = Assert.Single((await GetAsync(admin, $"{Admin}/practice-transfer-requests")).GetProperty("items").EnumerateArray());
        Assert.Equal(originalId, pending.GetProperty("id").GetGuid());
        Assert.Equal(Version(quote), Version(pending.GetProperty("accepted")));
        await SendAsync(admin, $"{Admin}/practice-transfer-requests/{originalId}/approve", new
        {
            rowVersion = Row(pending), quoteVersion = Version(quote), amountReceived = quote.GetProperty("quote").GetProperty("amountPayable").GetDecimal()
        });
    }

    [Fact]
    [Trait("Category", "SQLServerConcurrency")]
    public async Task Additive_migration_preserves_existing_period_allocations_and_cash_receipts()
    {
        await using var app = await Phase13ApiFixture.CreateAsync(true);
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var period = await StarterAsync(app, doctor, admin);
        var periodId = period.GetProperty("id").GetGuid();
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(2);
        var adminPeriod = $"{Admin}/subscriptions/{periodId}";
        var details = await GetAsync(admin, adminPeriod);
        var change = await SendAsync(doctor, $"{Doctor}/subscriptions/{period.GetProperty("subscriptionContractId").GetGuid()}/change-requests",
            new { rowVersion = Row(details), changeType = "Upgrade", targetPlanCode = "PROFESSIONAL" });
        var request = change.GetProperty("changeRequests")[0];
        await SendAsync(admin, $"{adminPeriod}/change-requests/{request.GetProperty("id").GetGuid()}/approve",
            new { rowVersion = Row(details), changeRowVersion = Row(request), amountReceived = 500m });
        var ct = TestContext.Current.CancellationToken;
        await app.WithDbAsync(async db =>
        {
            var before = await db.SubscriptionPayments.AsNoTracking().SingleAsync(p => p.SubscriptionId == periodId && p.PaymentType == SubscriptionPaymentType.Initial, ct);
            var allocation = await db.PracticeSubscriptionAllocations.AsNoTracking()
                .SingleAsync(a => a.DoctorPracticeId == app.PracticeId && a.ReleasedAtUtc == null, ct);
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("20261108111713_HistoricalValidationReceipts", ct);
            await migrator.MigrateAsync(cancellationToken: ct);
            await migrator.MigrateAsync(cancellationToken: ct);
            Assert.Equal(999m, (await db.DoctorSubscriptions.AsNoTracking().SingleAsync(p => p.Id == periodId, ct)).PriceAmount);
            Assert.Equal(before.Amount, (await db.SubscriptionPayments.AsNoTracking().SingleAsync(p => p.Id == before.Id, ct)).Amount);
            Assert.Equal(allocation.Id, (await db.PracticeSubscriptionAllocations.AsNoTracking()
                .SingleAsync(a => a.DoctorPracticeId == app.PracticeId && a.ReleasedAtUtc == null, ct)).Id);
            Assert.Empty(await db.PracticeAddOnPeriods.AsNoTracking().ToArrayAsync(ct));
            Assert.Empty(await db.PracticeAddOnCredits.AsNoTracking().ToArrayAsync(ct));
            var migrated = await db.SubscriptionFeatureSnapshots.AsNoTracking()
                .SingleAsync(s => s.SubscriptionId == periodId && s.FeatureCodeSnapshot == "OPERATING_EXPENSES", ct);
            Assert.Equal(app.Clock.UtcNow, migrated.EffectiveFromUtc);
        });
    }

    private static async Task<JsonElement> StarterAsync(Phase13ApiFixture app, HttpClient doctor, HttpClient admin)
    {
        var period = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "addon-source");
        var route = Allocation(app.PracticeId);
        var allocation = (await GetAsync(doctor, route)).GetProperty("allocation");
        await SendAsync(doctor, route + "/move", new
        {
            targetSubscriptionContractId = period.GetProperty("subscriptionContractId").GetGuid(),
            continuedReceptionIds = Array.Empty<Guid>(), rowVersion = Row(allocation)
        });
        return period;
    }

    private static async Task PurchaseAsync(HttpClient doctor, HttpClient admin, Guid practice, string[] codes)
    {
        var quote = await SendAsync(doctor, AddOns(practice) + "/quote", new { codes });
        var request = await SendAsync(doctor, AddOns(practice) + "/requests", new { codes, quoteVersion = Version(quote) });
        await SendAsync(admin, $"{Admin}/add-on-requests/{request.GetProperty("id").GetGuid()}/approve", new
        {
            rowVersion = Row(request), quoteVersion = Version(quote), amountReceived = quote.GetProperty("quote").GetProperty("amountPayable").GetDecimal()
        });
    }

    private static async Task<bool> EntitledAsync(Phase13ApiFixture app, Guid practice, string feature)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ISubscriptionEntitlementService>();
        return (await service.EvaluateForPracticeAsync(app.DoctorId, practice, feature, FeatureAccessLevel.Full, TestContext.Current.CancellationToken)).IsSuccess;
    }

    private static async Task<JsonElement> SendAsync(HttpClient client, string route, object body, string? key = null)
    {
        using var response = await PostAsync(client, route, body, key ?? Guid.NewGuid().ToString());
        Assert.True(response.IsSuccessStatusCode, $"{route} returned {response.StatusCode}: {await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken)}");
        return await JsonAsync(response);
    }

    private sealed class PaymentLineWriteFailure : DbCommandInterceptor
    {
        private int _armed;
        public void Arm() => Interlocked.Exchange(ref _armed, 1);

        public override async ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            DbDataReader result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("INSERT INTO [SubscriptionPaymentLines]", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _armed, 0) == 1)
            {
                await result.DisposeAsync();
                throw new InvalidOperationException("Injected commercial payment-line write failure.");
            }
            return result;
        }
    }
}
