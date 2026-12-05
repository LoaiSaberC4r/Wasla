using System.Data;
using BuildingBlock.Domain.Results;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Application.Features.Subscriptions;
using Wasla.Domain.Reservations;
using Wasla.Domain.Security;
using Wasla.Domain.Tickets;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed partial class ReportingQueryService(WaslaDbContext db, IReportingAccessGuard guard,
    IReportingTimeScope time, IKpiDefinitionRegistry registry,
    Wasla.Application.Features.Subscriptions.ISubscriptionEntitlementService subscriptionEntitlements) : IReportingQueryService, IInsightEvidenceReader
{
    private readonly OperationalKpiCalculator calculator = new(registry);
    // Owned by one drilldown call only; never retained on the scoped service or shared across requests.
    private sealed class DrilldownSources(string? metric = null)
    {
        public string? Metric { get; } = metric;
        public OperationalSources Operational { get; set; } = new([], []);
        public FinancialSources? Financial { get; set; }
        public ReportScope? Scope { get; set; }
        public ReportingWindow? Window { get; set; }
        public Func<ReportRecord[]>? Page { get; set; }
        public long DetailCount { get; set; }
    }
    private sealed record ReportDataScope(ReportScope Scope, ReportFeatureScopes Features);
    public Task<Result<ReportModel>> GetAsync(ReportActor actor, string code, ReportFilter filter, CancellationToken ct)
        => BuildAsync(actor, code, filter, false, null, null, ct);
    public Task<Result<ReportModel>> BuildExportAsync(ReportActor actor, string code, ReportFilter filter, string format, CancellationToken ct)
        => BuildAsync(actor, code, filter, true, format, null, ct);
    public Task<Result<ReportModel>> GetPracticeWindowAsync(Guid practiceId, DateOnly fromDate, DateOnly toDate, CancellationToken cancellationToken)
        => BuildAsync(ReportActor.Doctor, "queue", new(fromDate, toDate, PracticeId: practiceId), false, null, Phase18PermissionNames.InsightsView, cancellationToken);

    private async Task<Result<ReportModel>> BuildAsync(ReportActor actor, string code, ReportFilter filter,
        bool export, string? format, string? accessPermission, CancellationToken ct, DrilldownSources? drilldownSources = null)
    {
        var prepared = await PrepareReportAsync(actor, code, filter, export, format, accessPermission, ct, drilldownSources);
        return prepared.IsFailure ? Result<ReportModel>.Fail(prepared.Errors) : Result<ReportModel>.Ok(prepared.Value());
    }

    private async Task<Result<Func<ReportModel>>> PrepareReportAsync(ReportActor actor, string code, ReportFilter filter,
        bool export, string? format, string? accessPermission, CancellationToken ct, DrilldownSources? drilldownSources = null,
        ReportDataScope? dataScope = null)
    {
        var definition = ReportDefinitionCatalog.Definitions.SingleOrDefault(d => d.Code == code && d.Actors.Contains(actor));
        if (definition is null) return Result<Func<ReportModel>>.Fail(ReportingErrors.NotFound);
        if (!definition.Financial && (filter.ExpenseCategory != null || filter.ReceptionId != null || filter.PlanId != null))
            return Result<Func<ReportModel>>.Fail(ReportingErrors.InvalidFilter);
        if (definition.Financial && (filter.SegmentId != null || filter.VisitTypeId != null || filter.BookingSource != null || filter.ReservationStatus != null || filter.TicketStatus != null))
            return Result<Func<ReportModel>>.Fail(ReportingErrors.InvalidFilter);
        if (export && format is not ("pdf" or "xlsx")) return Result<Func<ReportModel>>.Fail(ReportingErrors.InvalidFilter);
        if (dataScope is null)
        {
            var authorized = await ResolveDataScopeAsync(actor, code, definition.Financial, filter, export, accessPermission, ct);
            if (authorized.IsFailure) return Result<Func<ReportModel>>.Fail(authorized.Errors);
            dataScope = authorized.Value;
        }
        var scope = dataScope.Scope;
        var resolved = time.Resolve(filter);
        if (resolved.IsFailure)
        {
            if (export && filter.FromDate is { } from)
            {
                var bounded = time.Resolve(filter with { FromDate = null });
                if (bounded.IsSuccess && bounded.Value.ToDate.DayNumber - from.DayNumber >= 366)
                    return Result<Func<ReportModel>>.Fail(ExportTooLarge());
            }
            return Result<Func<ReportModel>>.Fail(resolved.Errors);
        }
        var window = resolved.Value;
        await using var transaction = db.Database.IsSqlServer() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        if (!await ValidDimensionFiltersAsync(scope, filter, ct)) return Result<Func<ReportModel>>.Fail(ReportingErrors.NotFound);
        var exportLimit = export ? format == "pdf" ? new ExportLimits().PdfMaximumRows : new ExportLimits().ExcelMaximumRows : (int?)null;
        var operational = drilldownSources is null && !definition.Financial && actor != ReportActor.SuperAdmin && code != "activity";
        var selectedMetric = drilldownSources?.Metric;
        var checkInPage = selectedMetric == "CheckIns" && !definition.Financial && actor is ReportActor.Doctor or ReportActor.Reception &&
            filter.TicketStatus is null && filter.SortBy is "Date" or "Amount" && db.Database.IsSqlServer();
        var needsOperational = !checkInPage && !definition.Financial && (selectedMetric is null ||
            actor != ReportActor.SuperAdmin && !FinancialDrilldownMetrics.Contains(selectedMetric));
        var canCountTicketsInSql = operational && code is ("queue" or "patients") && !filter.TicketStatus.HasValue;
        if (exportLimit is { } earlyLimit && canCountTicketsInSql &&
            await ReportDetailTickets(scope, filter, window).Skip(earlyLimit).AnyAsync(ct))
            return Result<Func<ReportModel>>.Fail(ExportTooLarge());
        var source = needsOperational ? await OperationalSourcesAsync(scope, filter, window, includeBreakdownReasons: drilldownSources is null, ct,
            includeReservations: NeedsReservationFacts(selectedMetric), includeTickets: selectedMetric is null || !ReservationOnlyDrilldowns.Contains(selectedMetric))
            : new OperationalSources([], []);
        // Exact historical eligibility is available now, before policy lookups, enrichment, or report composition.
        if (exportLimit is { } limit && operational && OperationalDetailCount(code, source, window) > limit)
            return Result<Func<ReportModel>>.Fail(ExportTooLarge());
        var needsCapacity = needsOperational && (selectedMetric is null || CapacityDrilldownMetrics.Contains(selectedMetric));
        var policySnapshots = needsCapacity ? await CapacitySnapshotsAsync(scope, window, ct) : [];
        var patientMetrics = IncludesDoctorPatientMetrics(actor, code) && (selectedMetric is null ||
            selectedMetric is "UniqueDoctorPatients" or "NewToDoctorPatients" or "ReturningDoctorPatients" or "PatientRetention90d" or "ClinicalWorkflowCompleted")
            ? await PatientMetricsAsync(scope, source.Tickets, window, dataScope.Features.ClinicalPracticeIds, export, ct) : [];
        var platformMetrics = actor == ReportActor.SuperAdmin ? await PlatformMetricsAsync(scope, code, window, ct) : [];
        var handoverMetrics = selectedMetric is null && IncludesHandovers(actor, code)
            ? await HandoverMetricsAsync(dataScope.Features.HandoverPracticeIds, window, ct) : [];
        var receptionUsers = actor == ReportActor.Reception && (selectedMetric is null || selectedMetric == "ReceptionActivity")
            ? (await db.Receptions.AsNoTracking().Where(r => db.DoctorPractices.Any(p => p.DoctorId == r.OwnerDoctorId && scope.PracticeIds.Contains(p.Id)))
                .Select(r => r.ApplicationUserId).ToArrayAsync(ct)).ToHashSet()
            : [];

        FinancialSources? financial = null;
        if (dataScope.Features.FinancialPracticeIds is { } financialPractices &&
            (selectedMetric is null || FinancialDrilldownMetrics.Contains(selectedMetric)))
        {
            var financialScope = scope with { PracticeIds = financialPractices };
            financial = await FinancialSourcesAsync(financialScope, definition.Financial ? code : "operating-finance", window, ct, filter, selectedMetric);
            if (definition.Financial && exportLimit is { } maxRecords &&
                financial.Obligations.Count(row => OperationalKpiCalculator.InWindow(row.DueDate, window)) +
                    financial.Movements.Count + financial.Collections.Count > maxRecords)
                return Result<Func<ReportModel>>.Fail(ExportTooLarge());
        }
        if (drilldownSources != null)
        {
            drilldownSources.Operational = source;
            drilldownSources.Financial = financial;
            drilldownSources.Scope = scope;
            drilldownSources.Window = window;
            if (checkInPage)
            {
                var tickets = ReportDetailTickets(scope, filter, window);
                drilldownSources.DetailCount = await tickets.LongCountAsync(ct);
                var page = await TicketFactsAsync(ReportTicketPage(tickets, filter), window, null, includeEvents: false, ct);
                var access = await OperationalDetailAccessAsync(scope, false, page.Length > 0, ct);
                drilldownSources.Page = await CaptureArchiveLinksAsync(page.Select(t => access.Ticket(t) with { SourceRecordId = t.Id, MetricValue = 1 }), scope, ct);
            }
        }
        IReadOnlyList<ReportRecord> records;
        int recordCount;
        if (operational)
        {
            (records, recordCount) = await OperationalDetailsAsync(scope, code, source, filter, window, exportLimit, ct);
        }
        else
        {
            records = drilldownSources != null ? [] : definition.Financial ? FinancialRecords(financial!, scope, window) : code == "activity"
                ? await OperationalDrilldownAsync(scope, "ReceptionActivity", source, filter, window, ct)
                : await PlatformRecordsAsync(scope, code, window, ct);
            recordCount = records.Count;
        }
        if (exportLimit.HasValue && recordCount > exportLimit.Value)
            return Result<Func<ReportModel>>.Fail(ExportTooLarge());
        var buildBreakdowns = drilldownSources != null ? null : await LoadBreakdownsAsync(scope, source, window,
            filter.Grouping, financial, dataScope.Features.FinancialPracticeIds, definition.Financial, code, policySnapshots, filter, export, ct);
        var platformBreakdowns = actor == ReportActor.SuperAdmin && drilldownSources is null
            ? await PlatformBreakdownsAsync(scope, code, window, ct) : [];
        var sorted = operational ? records : OrderRecords(records, filter);
        var visible = await CaptureArchiveLinksAsync(operational || export ? sorted : sorted.Skip((filter.PageNumber - 1) * filter.PageSize).Take(filter.PageSize), scope, ct);

        Func<ReportModel>? finishPreviousReport = null;
        if (filter.ComparePreviousPeriod)
        {
            var length = window.ToDate.DayNumber - window.FromDate.DayNumber + 1;
            if (window.FromDate.DayNumber <= length) return Result<Func<ReportModel>>.Fail(ReportingErrors.InvalidFilter);
            var previousFilter = filter with { FromDate = window.FromDate.AddDays(-length), ToDate = window.FromDate.AddDays(-1),
                AsOfUtc = window.AsOfUtc, ReportTimeZoneId = window.ReportTimeZoneId, ComparePreviousPeriod = false };
            // Comparisons consume metrics only; do not project/enrich an unused previous-period detail page.
            var previous = await PrepareReportAsync(actor, code, previousFilter, export, format, accessPermission, ct, new DrilldownSources(), dataScope);
            if (previous.IsFailure) return Result<Func<ReportModel>>.Fail(previous.Errors);
            finishPreviousReport = previous.Value;
        }
        if (transaction != null) await transaction.CommitAsync(ct);

        return Result<Func<ReportModel>>.Ok(Finish);

        ReportModel Finish()
        {
            ct.ThrowIfCancellationRequested();
            var metrics = needsOperational ? calculator.Calculate(source.Reservations, source.Tickets, window, selectedMetric).ToList() : [];
            if (checkInPage) metrics.Add(calculator.CheckIns(drilldownSources!.DetailCount));
            if (needsCapacity)
            {
                var capacity = CapacityMetrics(policySnapshots, scope, source, window, filter).ToDictionary(metric => metric.MetricCode);
                metrics = metrics.Select(metric => capacity.GetValueOrDefault(metric.MetricCode) ?? metric).ToList();
            }
            var warnings = new List<string>();
            if (source.ExcludedSourceCount > 0) warnings.Add("Report.SourceHistoryIncomplete");
            if (filter.ExpenseCategory != null || filter.ReceptionId != null || filter.PlanId != null)
                warnings.Add("Report.ExpenseFiltersApplyOutgoingCosts");
            metrics.AddRange(patientMetrics);
            metrics.AddRange(platformMetrics);
            metrics.AddRange(handoverMetrics);
            if (actor == ReportActor.Reception && (selectedMetric is null || selectedMetric == "ReceptionActivity"))
            {
                var count = source.Reservations.Sum(r => r.Events.Count(e => e.ActorId is { } actorId && receptionUsers.Contains(actorId) &&
                    OperationalKpiCalculator.InWindow(OperationalKpiCalculator.LocalDate(e.RecordedAtUtc, r.TimeZoneId), window))) +
                    source.Tickets.Sum(t => t.Events.Count(e => e.ActorId is { } actorId && receptionUsers.Contains(actorId) &&
                    OperationalKpiCalculator.InWindow(OperationalKpiCalculator.LocalDate(e.RecordedAtUtc, t.TimeZoneId), window)));
                metrics.Add(calculator.Count("ReceptionActivity", count));
            }
            if (export && IncludesOptionalFinance(actor, code) && dataScope.Features.FinancialPracticeIds is null)
                warnings.Add("Report.FinancialColumnsExcludedForExport");
            if (financial is not null)
                metrics.AddRange(FinancialMetrics(financial, window, definition.Financial ? code : "operating-finance"));
            if (selectedMetric is not null)
                metrics.RemoveAll(metric => metric.MetricCode != selectedMetric);
            var previousReport = finishPreviousReport?.Invoke();
            var series = drilldownSources != null ? [] : definition.Financial
                ? FinancialSeries(financial!, window, code, filter.Grouping) : BuildSeries(source, filter.Grouping, window);
            var breakdowns = buildBreakdowns?.Invoke() ?? [];
            if (actor == ReportActor.SuperAdmin && drilldownSources is null)
            {
                // A small operational slice suppresses the slice family to prevent subtraction attacks.
                var smallSlice = source.Reservations.GroupBy(r => (r.PracticeId, r.ScheduledBusinessDate))
                    .Any(g => g.Select(r => r.PatientId).Distinct().Count() < 5) || source.Tickets.GroupBy(t => (t.PracticeId, t.BusinessDate))
                    .Any(g => g.Select(t => t.PatientId).Distinct().Count() < 5);
                if (smallSlice) { series = []; breakdowns = []; warnings.Add("Report.SmallGroupAndComplementarySuppression"); }
                breakdowns = breakdowns.Concat(platformBreakdowns).ToArray();
            }
            var uniquePatients = actor != ReportActor.SuperAdmin ? 0 : source.Tickets.Select(t => t.PatientId).Concat(source.Reservations.Select(r => r.PatientId)).Distinct().Count();
            var patientCohortSizes = actor != ReportActor.SuperAdmin ? [] : new[] { uniquePatients,
                source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.CreatedBusinessDate, window)).Select(r => r.PatientId).Distinct().Count(),
                source.Reservations.Where(r => OperationalKpiCalculator.InWindow(r.ScheduledBusinessDate, window) && r.ScheduledStartUtc <= window.AsOfUtc).Select(r => r.PatientId).Distinct().Count(),
                source.Tickets.Where(t => OperationalKpiCalculator.InWindow(t.BusinessDate, window)).Select(t => t.PatientId).Distinct().Count() };
            var privacySuppressed = actor == ReportActor.SuperAdmin && (patientCohortSizes.Any(size => size is > 0 and < 5) ||
                metrics.Any(m => IsPatientActivity(m.MetricCode) && (m.WarningCode == "Report.SmallGroupSuppressed" ||
                    m.EligibleSampleCount is > 0 and < 5 || m.Unit == "count" && m.Value is > 0 and < 5 ||
                    m.Unit == "percent" && m.Numerator is > 0 and < 5)));
            if (privacySuppressed)
            {
                warnings.Add("Report.SmallGroupAndComplementarySuppression");
                metrics = metrics.Select(m => IsPatientActivity(m.MetricCode) ? m with { Value = null, Numerator = null, Denominator = null,
                    EligibleSampleCount = 0, ExcludedSampleCount = 0, DataStatus = ReportDataStatus.NotAvailable, WarningCode = "Report.SmallGroupSuppressed" } : m).ToList();
                series = []; breakdowns = [];
            }
            if (source.Reservations.Select(r => r.TimeZoneId).Concat(source.Tickets.Select(t => t.TimeZoneId)).Distinct().Skip(1).Any()) warnings.Add("Report.MixedPracticeTimeZones");
            warnings.AddRange(metrics.Where(m => m.WarningCode != null).Select(m => m.WarningCode!).Distinct());
            var normalized = filter with { FromDate = window.FromDate, ToDate = window.ToDate, AsOfUtc = window.AsOfUtc, ReportTimeZoneId = window.ReportTimeZoneId };
            var quality = source.ExcludedSourceCount > 0 || metrics.Any(m => m.DataStatus != ReportDataStatus.Complete) ? ReportDataStatus.Partial : ReportDataStatus.Complete;
            metrics = metrics.Select(m =>
            {
                var allowed = definition.Drilldown && SupportsDrilldown(scope, m.MetricCode) && m.Value != null;
                return m with { AvailableActions = [new("Drilldown", allowed,
                    allowed ? DrilldownRoute(actor, code, m.MetricCode, normalized) : null,
                    allowed ? null : "Report.NoPermittedIndividualDetail")] };
            }).ToList();
            List<ReportComparison> comparisons = [];
            if (previousReport is not null)
            {
                foreach (var current in metrics)
                {
                    var earlier = previousReport.Metrics.SingleOrDefault(m => m.MetricCode == current.MetricCode);
                    var comparable = current.Value != null && earlier?.Value != null;
                    comparisons.Add(new(current.MetricCode, previousReport.Window.FromDate, previousReport.Window.ToDate,
                        current.Value, earlier?.Value, comparable ? current.Value - earlier!.Value : null,
                        comparable && earlier!.Value != 0 ? (current.Value - earlier.Value) / Math.Abs(earlier.Value!.Value) * 100 : null,
                        comparable ? current.DataStatus == ReportDataStatus.Complete && earlier!.DataStatus == ReportDataStatus.Complete ? ReportDataStatus.Complete : ReportDataStatus.Partial : ReportDataStatus.NotAvailable,
                        !comparable ? "Report.PreviousPeriodNotComparable" : earlier!.Value == 0 ? "Report.PreviousPeriodZeroBaseline" : null));
                }
            }
            return new ReportModel(code, definition.TitleAr, definition.TitleEn, definition.TitleEn, normalized, scope,
                window, window.GeneratedAtUtc, quality, metrics, series, breakdowns,
                [new("Drilldown", definition.Drilldown), new("ExportPdf", scope.Permissions.Contains(ReportDefinitionCatalog.ExportPermission(actor, definition.Financial))),
                 new("ExportExcel", scope.Permissions.Contains(ReportDefinitionCatalog.ExportPermission(actor, definition.Financial)))],
                warnings.Distinct().ToArray(), privacySuppressed ? 0 : source.Reservations.Count + source.Tickets.Count,
                privacySuppressed ? 0 : source.ExcludedSourceCount, visible(), recordCount, comparisons, export ? dataScope.Features : null);
        }
    }

    private async Task<Result<ReportDataScope>> ResolveDataScopeAsync(ReportActor actor, string code, bool financial,
        ReportFilter filter, bool export, string? accessPermission, CancellationToken ct)
    {
        var requiredView = accessPermission ?? (code == "overview" ? ReportDefinitionCatalog.DashboardPermission(actor) : ReportDefinitionCatalog.ViewPermission(actor));
        Result<ReportScope>? exportAccess = null;
        if (export)
        {
            exportAccess = await guard.AuthorizeAsync(actor, ReportDefinitionCatalog.ExportPermission(actor, financial), filter.PracticeId, filter.DoctorId, ct);
            if (exportAccess.IsFailure) return Result<ReportDataScope>.Fail(exportAccess.Errors);
        }
        var view = await guard.AuthorizeAsync(actor, requiredView, filter.PracticeId, filter.DoctorId, ct);
        if (view.IsFailure) return Result<ReportDataScope>.Fail(view.Errors);
        var scope = view.Value;
        if (exportAccess is not null)
            scope = scope with { PracticeIds = CurrentPracticeIds(scope).Intersect(CurrentPracticeIds(exportAccess.Value)).ToArray() };
        if (actor == ReportActor.Doctor && code == "practice-comparison" && scope.DoctorId is { } doctor)
        {
            var comparison = await subscriptionEntitlements.CurrentPracticeIdsAsync(doctor, PracticeAddOnCatalog.Comparison, Wasla.Domain.Subscriptions.FeatureAccessLevel.Full, ct);
            var compared = scope.PracticeIds.Intersect(comparison).ToArray();
            if (compared.Length < 2) return Result<ReportDataScope>.Fail(ReportingErrors.Denied);
            scope = scope with { PracticeIds = compared };
        }
        if (export && actor is ReportActor.Doctor or ReportActor.Reception && scope.PracticeIds.Count == 0)
            return Result<ReportDataScope>.Fail(ReportingErrors.Denied);
        if (code == "security-metadata" && !scope.Permissions.Contains(Phase18PermissionNames.SecurityMetadataView))
            return Result<ReportDataScope>.Fail(ReportingErrors.Denied);

        IReadOnlyList<Guid>? finance = null;
        if (financial)
        {
            scope = FinancialScope(scope, code);
            if (!FinancialPermissions(scope, code) || scope.PracticeIds.Count == 0) return Result<ReportDataScope>.Fail(ReportingErrors.Denied);
            finance = scope.PracticeIds;
        }
        else if (IncludesOptionalFinance(actor, code) && FinancialPermissions(scope, "operating-finance"))
        {
            var practices = FinancialScope(scope, "operating-finance").PracticeIds;
            if (!export) finance = practices;
            else if (scope.Permissions.Contains(Phase18PermissionNames.DoctorExportFinancial))
            {
                var financialExport = await guard.AuthorizeAsync(actor, Phase18PermissionNames.DoctorExportFinancial, filter.PracticeId, filter.DoctorId, ct);
                if (financialExport.IsSuccess)
                {
                    var authorized = practices.Intersect(CurrentPracticeIds(financialExport.Value)).ToArray();
                    if (authorized.Length > 0) finance = authorized;
                }
            }
        }

        IReadOnlyList<Guid> handovers = [];
        if (IncludesHandovers(actor, code))
        {
            var permission = actor == ReportActor.Doctor ? Phase18PermissionNames.DoctorHandoversView : Phase18PermissionNames.HandoverView;
            var handover = await guard.AuthorizeAsync(actor, permission, filter.PracticeId, null, ct);
            if (handover.IsSuccess) handovers = scope.PracticeIds.Intersect(CurrentPracticeIds(handover.Value)).ToArray();
        }
        IReadOnlyList<Guid> clinical = [];
        if (IncludesDoctorPatientMetrics(actor, code) && scope.Permissions.Contains(PermissionNames.MedicalEncountersViewOwn))
        {
            var feature = CommercialFeatures.FeatureForPermission(PermissionNames.MedicalEncountersViewOwn)!;
            clinical = export && scope.CommercialReadScopes is { } commercial
                ? scope.PracticeIds.Intersect(commercial.GetValueOrDefault(feature)?.CurrentPracticeIds ?? []).ToArray()
                : scope.PracticeIds;
        }
        return Result<ReportDataScope>.Ok(new(scope, new(finance, handovers, clinical)));
    }

    public async Task<bool> CanReleaseExportAsync(ReportModel report, CancellationToken ct)
    {
        if (report.ExportFeatureScopes is not { } used) return false;
        var actor = report.Scope.Actor;
        var code = report.ReportCode;
        var definition = ReportDefinitionCatalog.Definitions.Single(d => d.Code == code);
        var refreshed = await ResolveDataScopeAsync(actor, code, definition.Financial, report.AppliedFilters, true, null, ct);
        if (refreshed.IsFailure) return false;
        var current = refreshed.Value;
        return report.Scope.ActorId == current.Scope.ActorId && report.Scope.DoctorId == current.Scope.DoctorId &&
            report.Scope.PracticeIds.All(current.Scope.PracticeIds.Contains) &&
            report.Scope.Permissions.Order().SequenceEqual(current.Scope.Permissions.Order()) &&
            (used.FinancialPracticeIds ?? []).All((current.Features.FinancialPracticeIds ?? []).Contains) &&
            used.HandoverPracticeIds.All(current.Features.HandoverPracticeIds.Contains) &&
            used.ClinicalPracticeIds.All(current.Features.ClinicalPracticeIds.Contains);
    }

    private static bool IncludesDoctorPatientMetrics(ReportActor actor, string code) => actor == ReportActor.Doctor && code is "overview" or "patients" or "practice-comparison";
    private static bool IncludesOptionalFinance(ReportActor actor, string code) => actor == ReportActor.Doctor && code is "overview" or "practice-comparison";
    private static bool IncludesHandovers(ReportActor actor, string code) => actor == ReportActor.Reception || actor == ReportActor.Doctor && code == "overview";
    private static IEnumerable<Guid> CurrentPracticeIds(ReportScope scope) => scope.CommercialReadScope?.CurrentPracticeIds is { } current
        ? scope.PracticeIds.Intersect(current) : scope.PracticeIds;
    private static string DrilldownRoute(ReportActor actor, string code, string metricCode, ReportFilter filter)
    {
        var fields = typeof(ReportFilter).GetProperties().Where(p => p.Name is not ("PageNumber" or "ComparePreviousPeriod"))
            .Select(p => (p.Name, Value: p.GetValue(filter))).Where(p => p.Value != null)
            .Select(p => char.ToLowerInvariant(p.Name[0]) + p.Name[1..] + "=" + Uri.EscapeDataString(p.Value switch
            {
                DateOnly date => date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                DateTime date => date.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
                IFormattable value => value.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                _ => p.Value!.ToString()!
            }));
        return $"/api/v1/{(actor == ReportActor.Doctor ? "doctors/me" : actor == ReportActor.Reception ? "reception" : "admin")}/reports/{code}/drilldown?metricCode={Uri.EscapeDataString(metricCode)}&" + string.Join('&', fields);
    }
    public async Task<Result<IReadOnlyList<ReportCatalogEntry>>> CatalogAsync(ReportActor actor, CancellationToken ct)
    {
        var scope = await guard.AuthorizeAsync(actor, ReportDefinitionCatalog.ViewPermission(actor), null, null, ct);
        if (scope.IsFailure) return Result<IReadOnlyList<ReportCatalogEntry>>.Fail(scope.Errors);
        var operationalExport = await guard.AuthorizeAsync(actor, ReportDefinitionCatalog.ExportPermission(actor, false), null, null, ct);
        var financialExport = actor == ReportActor.Doctor ? await guard.AuthorizeAsync(actor, Phase18PermissionNames.DoctorExportFinancial, null, null, ct) : operationalExport;
        var dashboard = await guard.AuthorizeAsync(actor, ReportDefinitionCatalog.DashboardPermission(actor), null, null, ct);
        List<ReportCatalogEntry> entries = [];
        var comparable = actor == ReportActor.Doctor && scope.Value.DoctorId is { } doctorId
            ? await subscriptionEntitlements.CurrentPracticeIdsAsync(doctorId, PracticeAddOnCatalog.Comparison, Wasla.Domain.Subscriptions.FeatureAccessLevel.Full, ct) : [];
        foreach (var d in ReportDefinitionCatalog.Definitions.Where(d => d.Actors.Contains(actor) && (!d.Financial || FinancialPermissions(scope.Value, d.Code)) &&
            (d.Code != "security-metadata" || scope.Value.Permissions.Contains(Phase18PermissionNames.SecurityMetadataView))))
        {
            var preview = d.Code == "overview" ? dashboard : scope;
            if (preview.IsFailure) continue;
            var exportScope = d.Financial ? financialExport : operationalExport;
            var practices = d.Financial ? FinancialScope(preview.Value, d.Code).PracticeIds : preview.Value.PracticeIds;
            var comparison = d.Code == "practice-comparison";
            if (comparison)
            {
                practices = practices.Intersect(comparable).ToArray();
                if (practices.Count < 2) continue;
            }
            if (d.Financial && practices.Count == 0) continue;
            var canExport = exportScope.IsSuccess && (actor == ReportActor.SuperAdmin ||
                practices.Intersect(exportScope.Value.PracticeIds).Count() >= (comparison ? 2 : 1));
            var routeBase = $"/api/v1/{(actor == ReportActor.Doctor ? "doctors/me" : actor == ReportActor.Reception ? "reception" : "admin")}";
            string[] allowedFilters = d.Financial
                ? ["fromDate", "toDate", "practiceId", "expenseCategory", "receptionId", "planId", "asOfUtc", "reportTimeZoneId", "grouping", "comparePreviousPeriod"]
                : ["fromDate", "toDate", "practiceId", "segmentId", "visitTypeId", "bookingSource", "reservationStatus", "ticketStatus", "asOfUtc", "reportTimeZoneId", "grouping", "comparePreviousPeriod"];
            if (comparison) allowedFilters = allowedFilters.Where(filter => filter != "practiceId").ToArray();
            entries.Add(new(d.Code, d.TitleAr, d.TitleEn, d.TitleEn, allowedFilters,
                d.Financial ? [ReportGrouping.Day, ReportGrouping.Week, ReportGrouping.Month, ReportGrouping.Practice] : Enum.GetValues<ReportGrouping>(),
                actor == ReportActor.SuperAdmin ? "Authorized platform aggregates" : actor == ReportActor.Doctor ? "Owned Practices" : "Actively assigned and delegated Practices",
                true, d.Drilldown, canExport, canExport, new(),
                [d.Code == "overview" ? ReportDefinitionCatalog.DashboardPermission(actor) : ReportDefinitionCatalog.ViewPermission(actor),
                    .. d.Financial ? RequiredFinancialPermissions(d.Code) : Array.Empty<string>(),
                    .. d.Code == "security-metadata" ? new[] { Phase18PermissionNames.SecurityMetadataView } : Array.Empty<string>()], ReportDataStatus.Partial,
                [ReportDefinitionCatalog.ExportPermission(actor, d.Financial)],
                PreviewRoute: routeBase + (d.Code == "overview" ? "/dashboard/overview" : "/reports/" + d.Code),
                DrilldownRoute: d.Drilldown ? routeBase + "/reports/" + d.Code + "/drilldown" : null,
                ExportRoute: canExport ? routeBase + "/reports/" + d.Code + "/export" : null));
        }
        return Result<IReadOnlyList<ReportCatalogEntry>>.Ok(entries);
    }
    public async Task<Result<ReportFilterOptions>> FilterOptionsAsync(ReportActor actor, CancellationToken ct, ReportOptionsFilter? filter = null)
    {
        var f = filter ?? new();
        if (f.PageNumber is < 1 or > 1_000_000 || f.PageSize is < 1 or > 100 || f.Search?.Length > 100) return Result<ReportFilterOptions>.Fail(ReportingErrors.InvalidFilter);
        var definition = f.ReportCode is null ? null : ReportDefinitionCatalog.Definitions.SingleOrDefault(d => d.Code == f.ReportCode && d.Actors.Contains(actor));
        if (f.ReportCode is not null && definition is null) return Result<ReportFilterOptions>.Fail(ReportingErrors.NotFound);
        var permission = definition?.Code is null or "overview" ? ReportDefinitionCatalog.DashboardPermission(actor) : ReportDefinitionCatalog.ViewPermission(actor);
        var scope = await guard.AuthorizeAsync(actor, permission, f.PracticeId, null, ct);
        if (scope.IsFailure && definition is null) scope = await guard.AuthorizeAsync(actor, ReportDefinitionCatalog.ViewPermission(actor), f.PracticeId, null, ct);
        if (scope.IsFailure) return Result<ReportFilterOptions>.Fail(scope.Errors);
        var ids = definition?.Financial == true ? FinancialScope(scope.Value, definition.Code).PracticeIds : scope.Value.PracticeIds;
        if (definition?.Code == "practice-comparison" && scope.Value.DoctorId is { } doctor)
        {
            var comparisons = await subscriptionEntitlements.CurrentPracticeIdsAsync(doctor, PracticeAddOnCatalog.Comparison, Wasla.Domain.Subscriptions.FeatureAccessLevel.Full, ct);
            ids = ids.Intersect(comparisons).ToArray();
            if (ids.Count < 2) return Result<ReportFilterOptions>.Fail(ReportingErrors.Denied);
        }
        if (definition?.Financial == true && (!FinancialPermissions(scope.Value, definition.Code) || ids.Count == 0))
            return Result<ReportFilterOptions>.Fail(ReportingErrors.Denied);
        var pq = db.DoctorPractices.AsNoTracking().Where(p => ids.Contains(p.Id) && (f.Search == null || p.NameAr.Contains(f.Search) || p.NameEn != null && p.NameEn.Contains(f.Search)));
        var sq = db.DoctorPracticeSegments.AsNoTracking().Where(s => ids.Contains(s.DoctorPracticeId) && (f.Search == null || s.NameAr.Contains(f.Search) || s.NameEn != null && s.NameEn.Contains(f.Search)));
        var vq = db.DoctorPracticeVisitTypes.AsNoTracking().Where(t => ids.Contains(t.DoctorPracticeId) && (f.Search == null || t.NameAr.Contains(f.Search) || t.NameEn != null && t.NameEn.Contains(f.Search)));
        var offset = (f.PageNumber - 1) * f.PageSize;
        var pages = new ReportOptionsPagination(f.PageNumber, f.PageSize, await pq.LongCountAsync(ct), await sq.LongCountAsync(ct), await vq.LongCountAsync(ct));
        var practices = await pq.OrderBy(p => p.NameAr).ThenBy(p => p.Id).Skip(offset).Take(f.PageSize).Select(p => new ReportOption(p.Id.ToString(), p.NameAr, p.NameEn, p.Id)).ToArrayAsync(ct);
        var segments = await sq.OrderBy(s => s.NameAr).ThenBy(s => s.Id).Skip(offset).Take(f.PageSize).Select(s => new ReportOption(s.Id.ToString(), s.NameAr, s.NameEn, s.Id)).ToArrayAsync(ct);
        var types = await vq.OrderBy(t => t.NameAr).ThenBy(t => t.Id).Skip(offset).Take(f.PageSize).Select(t => new ReportOption(t.Type.ToString(), t.NameAr, t.NameEn, t.Id)).ToArrayAsync(ct);
        var resolved = time.Resolve(new());
        return Result<ReportFilterOptions>.Ok(new(practices, segments, types,
            [new("Patient", "المريض", "Patient"), new("FamilyMember", "أحد أفراد الأسرة", "Family member"), new("Reception", "الاستقبال", "Reception")],
            [new("Active", "نشط", "Active"), new("Cancelled", "ملغى", "Cancelled"), new("NoShow", "لم يحضر", "No-show"), new("Expired", "منتهي", "Expired"), new("ConvertedToTicket", "تحول لتذكرة", "Converted to ticket")],
            [new("Waiting", "انتظار", "Waiting"), new("Called", "تم النداء", "Called"), new("InProgress", "الخدمة جارية", "In progress"), new("NoShow", "لم يحضر", "No-show"), new("Completed", "مكتمل تشغيليًا", "Operationally completed"), new("Cancelled", "ملغى", "Cancelled")],
            Enum.GetValues<ReportGrouping>(), resolved.Value.ReportTimeZoneId, new(), pages));
    }
    public async Task<Result<ReportPage<ReportRecord>>> DrilldownAsync(ReportActor actor, string code, string metric,
        ReportFilter filter, CancellationToken ct)
    {
        if (!registry.Definitions.Any(d => d.MetricCode == metric)) return Result<ReportPage<ReportRecord>>.Fail(ReportingErrors.InvalidFilter);
        var definition = ReportDefinitionCatalog.Definitions.SingleOrDefault(d => d.Code == code && d.Actors.Contains(actor));
        if (definition is null || !definition.Drilldown) return Result<ReportPage<ReportRecord>>.Fail(ReportingErrors.NotFound);
        // Capture the metric facts, drilldown evidence and archive links under the same consistent read.
        await using var transaction = db.Database.IsSqlServer() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct) : null;
        var sources = new DrilldownSources(metric);
        var result = await PrepareReportAsync(actor, code, filter with { ComparePreviousPeriod = false }, false, null, null, ct, sources);
        if (result.IsFailure) return Result<ReportPage<ReportRecord>>.Fail(result.Errors);
        var scope = sources.Scope!;
        var window = sources.Window!;
        if (!SupportsDrilldown(scope, metric))
            return Result<ReportPage<ReportRecord>>.Fail(ReportingErrors.InvalidFilter);
        if (FinancialDrilldownMetrics.Contains(metric) && sources.Financial is null)
            return Result<ReportPage<ReportRecord>>.Fail(ReportingErrors.InvalidFilter);
        var visible = sources.Page;
        var detailCount = sources.DetailCount;
        if (visible is null)
        {
            var rows = FinancialDrilldownMetrics.Contains(metric) ? FinancialDrilldown(sources.Financial!, scope, window, metric)
                : actor == ReportActor.SuperAdmin ? await PlatformDrilldownAsync(scope, code, window, metric, ct)
                : await OperationalDrilldownAsync(scope, metric, sources.Operational, filter, window, ct);
            detailCount = rows.LongLength;
            visible = await CaptureArchiveLinksAsync(OrderRecords(rows, filter).Skip((filter.PageNumber - 1) * filter.PageSize).Take(filter.PageSize), scope, ct);
        }
        if (transaction != null) await transaction.CommitAsync(ct);
        var selected = result.Value().Metrics.SingleOrDefault(m => m.MetricCode == metric);
        if (selected?.Value is null) return Result<ReportPage<ReportRecord>>.Fail(ReportingErrors.InvalidFilter);
        return Result<ReportPage<ReportRecord>>.Ok(new(visible(),
            detailCount, filter.PageNumber, filter.PageSize, selected.DataStatus, selected.WarningCode == null ? [] : [selected.WarningCode]));
    }
    private async Task<bool> ValidDimensionFiltersAsync(ReportScope scope, ReportFilter f, CancellationToken ct)
        => (f.SegmentId == null || await db.DoctorPracticeSegments.AnyAsync(s => s.Id == f.SegmentId && scope.PracticeIds.Contains(s.DoctorPracticeId), ct)) &&
           (f.VisitTypeId == null || await db.DoctorPracticeVisitTypes.AnyAsync(t => t.Id == f.VisitTypeId && scope.PracticeIds.Contains(t.DoctorPracticeId), ct)) &&
           (f.ReceptionId == null || scope.Actor == ReportActor.Doctor && await db.Receptions.AnyAsync(r => r.Id == f.ReceptionId && r.OwnerDoctorId == scope.DoctorId &&
                db.ReceptionPracticeAssignments.Any(a => a.ReceptionId == r.Id && a.IsActive && scope.PracticeIds.Contains(a.DoctorPracticeId)), ct)) &&
           (f.PlanId == null || scope.Actor == ReportActor.Doctor && await db.OperatingFinancialPlans.AnyAsync(p => p.Id == f.PlanId && p.DoctorId == scope.DoctorId &&
                p.Revisions.Any(r => r.RevisionNumber == p.CurrentRevisionNumber && r.Allocations.Any(a => scope.PracticeIds.Contains(a.PracticeId))), ct));
    private static string[] RequiredFinancialPermissions(string code) => code == "salary" ? [Phase18PermissionNames.SalaryObligationsView]
        : code is "expenses" or "recurring-expenses" ? [Phase18PermissionNames.ExpensesView]
        : [Phase18PermissionNames.ExpensesView, Phase18PermissionNames.SalaryObligationsView, PermissionNames.DoctorRevenueViewOwn];
    private static bool FinancialPermissions(ReportScope s, string code) => RequiredFinancialPermissions(code).All(s.Permissions.Contains);
    private static ReportScope FinancialScope(ReportScope scope, string code)
    {
        if (scope.CommercialReadScopes is null) return scope;
        var authorized = scope.PracticeIds.AsEnumerable();
        foreach (var feature in RequiredFinancialPermissions(code).Select(CommercialFeatures.FeatureForPermission).Distinct())
            if (feature is not null) authorized = authorized.Intersect(scope.CommercialReadScopes.GetValueOrDefault(feature)?.CurrentPracticeIds ?? []);
        return scope with { PracticeIds = authorized.ToArray() };
    }
    private static bool IsPatientActivity(string metric) => OperationalDrilldownMetrics.Contains(metric) || metric is "RegisteredPatients" or "PatientAcquisition" or
        "PlatformActivePatient30d" or "PatientRetention" or "ClinicalWorkflowCompleted" or "BookedUtilization" or "ActualServiceUtilization" or "SegmentQuotaUtilization" or "UnusedCapacityMinutes";
    private static IEnumerable<ReportRecord> OrderRecords(IEnumerable<ReportRecord> rows, ReportFilter f) => (f.SortBy switch
    {
        "Status" => f.SortDirection == "asc" ? rows.OrderBy(r => r.Status).ThenBy(r => r.Id) : rows.OrderByDescending(r => r.Status).ThenBy(r => r.Id),
        "Reference" => f.SortDirection == "asc" ? rows.OrderBy(r => r.Reference).ThenBy(r => r.Id) : rows.OrderByDescending(r => r.Reference).ThenBy(r => r.Id),
        "Amount" => f.SortDirection == "asc" ? rows.OrderBy(r => r.Amount).ThenBy(r => r.Id) : rows.OrderByDescending(r => r.Amount).ThenBy(r => r.Id),
        _ => f.SortDirection == "asc" ? rows.OrderBy(r => r.BusinessDate).ThenBy(r => r.Id) : rows.OrderByDescending(r => r.BusinessDate).ThenBy(r => r.Id)
    }).Select(r => r with { RecordedAtUtc = DateTime.SpecifyKind(r.RecordedAtUtc, DateTimeKind.Utc) });
    internal static Error ExportTooLarge() => Error.Domain("Report.ExportTooLarge", Wasla.Domain.Resources.ErrorMessage.GetString("Phase18ExportTooLarge"),
        "Maximum 366 calendar days; PDF 5000 rows/15 MiB; XLSX 25000 rows/20 MiB. Narrow the filters.");
}
