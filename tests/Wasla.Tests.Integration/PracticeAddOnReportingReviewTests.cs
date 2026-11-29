using System.Net;
using System.Text.RegularExpressions;
using ClosedXML.Excel;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PuppeteerSharp;
using Wasla.Domain.Reporting;
using Wasla.Domain.Tickets;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Reports;
using static Wasla.Tests.Integration.Phase13ApiFixture;

namespace Wasla.Tests.Integration;

public sealed partial class PracticeAddOnApiTests
{
    [Fact]
    public async Task Export_comparisons_keep_operational_and_financial_practice_scopes_for_both_periods()
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var premium = (await GetAsync(doctor, Allocation(app.PracticeId))).GetProperty("allocation").GetProperty("subscriptionContractId").GetGuid();
        var noExport = await CreateReportPracticeAsync(doctor, premium, "No export");
        var noFinance = await CreateReportPracticeAsync(doctor, premium, "No finance");
        var withoutExport = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "comparison-no-export");
        var withoutFinance = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "comparison-no-finance");

        async Task SeedTicketsAsync(params (Guid Practice, int Count)[] practices)
        {
            var date = app.Today;
            var at = app.Clock.UtcNow;
            await app.WithDbAsync(async db =>
            {
                foreach (var (practice, count) in practices)
                {
                    var segment = await db.DoctorPracticeSegments.FirstAsync(s => s.DoctorPracticeId == practice);
                    var visit = await db.DoctorPracticeVisitTypes.FirstAsync(v => v.DoctorPracticeId == practice);
                    for (var i = 1; i <= count; i++)
                    {
                        var ticket = Ticket.CreateWalkIn(new(Guid.NewGuid(), app.DoctorId, practice, app.PatientId, null, date, i,
                            TicketSource.WalkIn, segment.Id, "عادي", "Normal", 0, visit.Id, "NewConsultation", "كشف", "Visit", 300,
                            "Africa/Cairo", at.AddMinutes(-20), at.AddMinutes(-20), CheckInMode.WalkIn, app.DoctorUserId, null));
                        Assert.True(ticket.IsSuccess);
                        Assert.True(ticket.Value.Call(app.DoctorUserId, at.AddMinutes(-15)).IsSuccess);
                        Assert.True(ticket.Value.StartVisit(app.DoctorUserId, at.AddMinutes(-10)).IsSuccess);
                        Assert.True(ticket.Value.Complete(app.DoctorUserId, at.AddMinutes(-5)).IsSuccess);
                        db.Tickets.Add(ticket.Value);
                    }
                }
                await db.SaveChangesAsync();
            });
        }

        async Task SeedPeriodAsync(int includedCount, decimal amount)
        {
            var date = app.Today;
            await SeedTicketsAsync((app.PracticeId, includedCount), (noExport, 6), (noFinance, 1));
            foreach (var (practice, cost) in new[] { (app.PracticeId, amount), (noExport, 800m), (noFinance, 900m) })
                await SendAsync(doctor, $"{Doctor}/expenses", new
                {
                    amount = cost, businessDate = date, dueBusinessDate = date, category = "Utilities", descriptionAr = "فاتورة",
                    allocations = new[] { new { practiceId = practice, percentage = 100 } }, reason = "Invoice", paidNow = true,
                    payment = new { amount = cost, paidBusinessDate = date, paymentMethod = "Cash" }
                });
        }

        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(30);
        await SeedTicketsAsync((noExport, 1));
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(1);
        await SeedPeriodAsync(1, 120m);
        app.Clock.UtcNow = app.Clock.UtcNow.AddDays(1);
        await SeedPeriodAsync(2, 240m);
        app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(30);
        await MoveReportPracticeAsync(doctor, noExport, withoutExport.GetProperty("subscriptionContractId").GetGuid());
        await MoveReportPracticeAsync(doctor, noFinance, withoutFinance.GetProperty("subscriptionContractId").GetGuid());
        await PurchaseAsync(doctor, admin, noFinance, [Reports]);
        var date = app.Today;
        var query = $"fromDate={date:yyyy-MM-dd}&toDate={date:yyyy-MM-dd}&comparePreviousPeriod=true&language=en";
        var preview = await GetAsync(doctor, $"{Doctor}/dashboard/overview?{query}");
        var previewCheckIns = Assert.Single(preview.GetProperty("previousPeriodComparisons").EnumerateArray(), c => c.GetProperty("metricCode").GetString() == "CheckIns");
        Assert.Equal(9m, previewCheckIns.GetProperty("currentValue").GetDecimal());
        Assert.Equal(8m, previewCheckIns.GetProperty("previousValue").GetDecimal());
        var previewNewPatients = Assert.Single(preview.GetProperty("previousPeriodComparisons").EnumerateArray(), c => c.GetProperty("metricCode").GetString() == "NewToDoctorPatients");
        Assert.Equal(0m, previewNewPatients.GetProperty("previousValue").GetDecimal());

        var renderer = new RecordingReportPdf();
        await using var host = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChromiumPdfRenderer>();
            if (Environment.GetEnvironmentVariable("WASLA_RUN_BROWSER_TESTS") == "1") services.AddSingleton<ChromiumPdfRenderer>();
            services.AddSingleton<IChromiumPdfRenderer>(provider =>
            {
                renderer.Browser = provider.GetService<ChromiumPdfRenderer>();
                return renderer;
            });
        }));
        using var exportClient = host.CreateClient();
        exportClient.DefaultRequestHeaders.Authorization = doctor.DefaultRequestHeaders.Authorization;
        foreach (var (report, metric, current, previous) in new[]
            { ("overview", "Check-ins", 3m, 2m), ("operating-finance", "Paid operating expenses", 240m, 120m) })
        {
            var path = $"{Doctor}/reports/{report}/export?{query}&format=";
            using var xlsx = await exportClient.GetAsync(path + "xlsx", TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
            using var book = new XLWorkbook(await xlsx.Content.ReadAsStreamAsync(TestContext.Current.CancellationToken));
            var comparison = Assert.Single(book.Worksheet("07 Comparisons").RowsUsed(), row => row.Cell(1).GetString() == metric);
            Assert.Equal(current, comparison.Cell(4).GetValue<decimal>());
            Assert.Equal(previous, comparison.Cell(5).GetValue<decimal>());
            if (report == "overview")
            {
                var finance = Assert.Single(book.Worksheet("07 Comparisons").RowsUsed(), row => row.Cell(1).GetString() == "Paid operating expenses");
                Assert.Equal(240m, finance.Cell(4).GetValue<decimal>());
                Assert.Equal(120m, finance.Cell(5).GetValue<decimal>());
                var cohort = Assert.Single(book.Worksheet("07 Comparisons").RowsUsed(), row => row.Cell(1).GetString() == "New-to-Doctor patients");
                Assert.Equal(0m, cohort.Cell(4).GetValue<decimal>());
                Assert.Equal(1m, cohort.Cell(5).GetValue<decimal>());
            }
            using var pdf = await exportClient.GetAsync(path + "pdf", TestContext.Current.CancellationToken);
            Assert.True(pdf.StatusCode == HttpStatusCode.OK, await pdf.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
            Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
            if (renderer.Browser is not null)
                Assert.True((await pdf.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken)).Length > 1000);
            var comparisons = Regex.Matches(renderer.Html, "<tr data-comparison=\"headline\">[\\s\\S]*?</tr>").Select(row => row.Value);
            Assert.Contains(comparisons, row => row.Contains(metric, StringComparison.Ordinal) && row.Contains($"{current} / {previous}", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(Finance, "overview")]
    [InlineData(Comparison, "practice-comparison")]
    [InlineData(Reports, "practice-comparison")]
    [InlineData("MEDICAL_ENCOUNTER", "overview")]
    [InlineData(null, "overview")]
    public async Task Export_rechecks_each_feature_scope_after_rendering(string? revoked, string report)
    {
        await using var app = await Phase13ApiFixture.CreateAsync();
        using var doctor = await app.ClientAsync("doctor");
        using var admin = await app.ClientAsync("root");
        var premium = (await GetAsync(doctor, Allocation(app.PracticeId))).GetProperty("allocation").GetProperty("subscriptionContractId").GetGuid();
        var unaffected = await CreateReportPracticeAsync(doctor, premium, "Second covered practice");
        var starter = await CommercialV12ApiTests.SelectAndActivateAsync(doctor, admin, "STARTER", "recheck-practice");
        var affected = await CreateReportPracticeAsync(doctor, starter.GetProperty("subscriptionContractId").GetGuid(), "Changing practice");
        await PurchaseAsync(doctor, admin, affected, [Finance, Reports, Comparison]);
        var renderer = new RecordingReportPdf(async () =>
        {
            if (revoked is null)
            {
                app.Clock.UtcNow = starter.GetProperty("endsAtUtc").GetDateTime();
                return;
            }
            app.Clock.UtcNow = app.Clock.UtcNow.AddMinutes(1);
            await app.WithDbAsync(async db =>
            {
                var ct = TestContext.Current.CancellationToken;
                if (revoked == "MEDICAL_ENCOUNTER")
                {
                    var periodId = starter.GetProperty("id").GetGuid();
                    (await db.SubscriptionFeatureSnapshots.SingleAsync(f => f.SubscriptionId == periodId && f.FeatureCodeSnapshot == revoked, ct)).End(app.Clock.UtcNow);
                }
                else (await db.PracticeAddOnPeriods.SingleAsync(p => p.Code == revoked, ct)).Supersede(app.Clock.UtcNow);
                await db.SaveChangesAsync();
            });
        });
        await using var host = app.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<IChromiumPdfRenderer>();
            services.AddSingleton<IChromiumPdfRenderer>(renderer);
        }));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = doctor.DefaultRequestHeaders.Authorization;
        var route = $"{Doctor}/reports/{report}/export?format=pdf&language=en&comparePreviousPeriod=true";
        using var blocked = await client.GetAsync(route, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, blocked.StatusCode);
        Assert.Null(blocked.Content.Headers.ContentDisposition);
        Assert.Contains("Changing practice", renderer.Html);
        var remainingScope = report == "overview" ? $"&practiceId={unaffected}" : "";
        using var fresh = await doctor.GetAsync($"{Doctor}/reports/{report}/export?format=xlsx{remainingScope}", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, fresh.StatusCode);
        await app.WithDbAsync(async db =>
        {
            var audit = await db.Set<ReportExportAudit>().SingleAsync(a => a.Format == "pdf");
            Assert.Equal("DeniedBeforeRelease", audit.Outcome);
            Assert.Equal("Report.AuthorizationChanged", audit.FailureCode);
            Assert.Null(audit.ByteCount);
        });
    }

    private static async Task<Guid> CreateReportPracticeAsync(HttpClient doctor, Guid contract, string name) =>
        (await SendAsync(doctor, $"{Doctor}/practices", new
        {
            nameAr = "عيادة التقارير", nameEn = name, governorateId = 1, cityId = 1, areaId = 1, detailedAddress = "Address",
            latitude = 30m, longitude = 31m, subscriptionContractId = contract
        })).GetProperty("id").GetGuid();

    private static async Task MoveReportPracticeAsync(HttpClient doctor, Guid practice, Guid contract)
    {
        var path = Allocation(practice);
        var allocation = (await GetAsync(doctor, path)).GetProperty("allocation");
        await SendAsync(doctor, path + "/move", new
        {
            targetSubscriptionContractId = contract, continuedReceptionIds = Array.Empty<Guid>(), rowVersion = Row(allocation)
        });
    }

    private sealed class RecordingReportPdf(Func<Task>? whileRendering = null) : IChromiumPdfRenderer
    {
        public ChromiumPdfRenderer? Browser { get; set; }
        public bool BrowserDownloaded => true;
        public string Html { get; private set; } = "";

        public async Task<PdfRenderResult> RenderAsync(Func<CancellationToken, Task<string>> html, PdfOptions pdf, CancellationToken ct)
        {
            Html = await html(ct);
            if (whileRendering is not null) await whileRendering();
            if (Browser is not null) return await Browser.RenderAsync(_ => Task.FromResult(Html), pdf, ct);
            return new("%PDF-1.7\n"u8.ToArray(), null);
        }
    }
}
