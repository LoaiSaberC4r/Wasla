using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Domain.Operations;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed partial class ReportingQueryService
{
    private async Task<IReadOnlyList<ReportMetric>> HandoverMetricsAsync(IReadOnlyList<Guid> current, ReportingWindow w, CancellationToken ct)
    {
        string[] codes = ["OpenHandovers", "HandoversCreated", "HandoverAcknowledgements", "HandoversClosed"];
        if (current.Count == 0)
            return codes.Select(code => calculator.Missing(code, ReportDataStatus.NotAvailable, "Report.HandoverDelegationRequiredForWholeScope")).ToArray();
        var history = await (from h in db.Set<ReceptionHandoverHistory>().AsNoTracking()
            join handover in db.Set<ReceptionHandover>().AsNoTracking() on h.HandoverId equals handover.Id
            where current.Contains(handover.DoctorPracticeId) && h.RecordedAtUtc <= w.AsOfUtc
            select new { h.HandoverId, h.Operation, h.Status, h.RecordedAtUtc, h.SequenceNumber }).ToArrayAsync(ct);
        var boundaries = ReportingTimeScope.Bounds(w.FromDate, w.ToDate, w.ReportTimeZoneId);
        var events = history.Where(h => h.RecordedAtUtc >= boundaries.FromUtc && h.RecordedAtUtc < boundaries.BeforeUtc).ToArray();
        return [calculator.Count("OpenHandovers", history.GroupBy(h => h.HandoverId).Count(g => g.MaxBy(h => h.SequenceNumber)!.Status != HandoverStatus.Closed)),
            calculator.Count("HandoversCreated", events.Count(h => h.Operation == "Created")),
            calculator.Count("HandoverAcknowledgements", events.Count(h => h.Operation == "Acknowledged")),
            calculator.Count("HandoversClosed", events.Count(h => h.Operation is "Closed" or "DoctorDirectClosure"))];
    }
}
