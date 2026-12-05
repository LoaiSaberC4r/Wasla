using System.Globalization;
using System.Net;
using BuildingBlock.Domain.Results;
using ClosedXML.Excel;
using PuppeteerSharp;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Hosting;
using PuppeteerSharp.Media;
using RazorLight;
using Wasla.Application.Features.Reporting;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Reports;

public sealed class ReportDocumentRenderer : IReportDocumentRenderer
{
    private readonly Phase18Options _options;
    private readonly Lazy<RazorLightEngine> _razor;
    private readonly IChromiumPdfRenderer _pdf;
    private readonly object _healthLock = new();
    private DateTime? _probeAt;
    private bool? _probeSucceeded;
    private string? _failureCode;
    public ReportDocumentRenderer(IOptions<Phase18Options> options, IWebHostEnvironment environment, IChromiumPdfRenderer pdf)
    {
        _options = options.Value;
        _pdf = pdf;
        var templatesPath = Path.Combine(environment.ContentRootPath, "Views", "Templates");
        // Template availability/compilation must not become a prerequisite for Excel or API startup.
        _razor = new(() => new RazorLightEngineBuilder().UseFileSystemProject(templatesPath)
            .SetOperatingAssembly(typeof(ReportDocumentRenderer).Assembly).UseMemoryCachingProvider().Build());
    }
    public ExportRuntimeHealth Health
    {
        get
        {
            lock (_healthLock)
                return new(!_probeSucceeded.HasValue ? "NotMeasured" : _probeSucceeded.Value ? "Ready" : "Unavailable",
                    false, _probeAt, _probeSucceeded, _failureCode, _options.MaximumConcurrentPdfRenders,
                    _options.PdfTimeoutSeconds, BrowserDownloaded: _pdf.BrowserDownloaded);
        }
    }
    public async Task<string> RenderHtmlAsync(ReportPresentation p, CancellationToken ct)
        => await _razor.Value.CompileRenderAsync("Report.cshtml", p).WaitAsync(ct);
    public async Task<Result<byte[]>> RenderPdfAsync(ReportPresentation p, CancellationToken ct)
    {
        var result = await _pdf.RenderAsync(token => RenderHtmlAsync(p, token), new PdfOptions
        {
            Format = PaperFormat.A4, Landscape = p.Landscape, PrintBackground = true, DisplayHeaderFooter = true,
            HeaderTemplate = "<span></span>",
            FooterTemplate = PrintFooter(p),
            MarginOptions = new MarginOptions { Top = "12mm", Bottom = "16mm", Left = "12mm", Right = "12mm" }
        }, ct);
        var oversized = result.Content is { } bytes && bytes.Length > new ExportLimits().PdfMaximumBytes;
        lock (_healthLock)
        {
            _probeAt = DateTime.UtcNow;
            _probeSucceeded = result.FailureCode is null && !oversized;
            _failureCode = oversized ? "Report.ExportTooLarge"
                : result.FailureCode is { } failure ? "Report." + failure : null;
        }
        // Keep report size rejection in ReportExportService so its Rejected audit includes the byte count.
        return result.FailureCode is { } code
            ? Result<byte[]>.Fail(Error.Infra("Report." + code, Wasla.Domain.Resources.ErrorMessage.GetString("Phase18ExportUnavailable")))
            : Result<byte[]>.Ok(result.Content!);
    }
    public async Task ProbeAsync(CancellationToken ct)
    {
        var window = new ReportingWindow(new(2026, 1, 1), new(2026, 1, 1), DateTime.UtcNow, DateTime.UtcNow, "Africa/Cairo");
        var scope = new ReportScope(ReportActor.SuperAdmin, Guid.Empty, null, null, [], []);
        var report = new ReportModel("runtime-probe", "اختبار التصدير", "Export runtime probe", "", new(), scope, window, window.GeneratedAtUtc,
            ReportDataStatus.Complete, [], [], [], [], [], 0, 0, []);
        await RenderPdfAsync(new(report, true, false, "WASLA", "Runtime probe"), ct);
    }
    public byte[] RenderExcel(ReportPresentation p)
    {
        using var stream = RenderExcelStream(p, CancellationToken.None);
        return stream.ToArray();
    }

    public MemoryStream RenderExcelStream(ReportPresentation p, CancellationToken ct)
    {
        var stream = new MemoryStream();
        try
        {
            WriteExcel(p, stream, ct);
            stream.Position = 0;
            return stream;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    private static void WriteExcel(ReportPresentation p, Stream stream, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var book = new XLWorkbook(); book.Properties.Author = p.GeneratedBy; book.Properties.Title = p.IsArabic ? p.Report.TitleAr : p.Report.TitleEn;
        var summary = Sheet(book, "01 Summary", p.IsArabic);
        Text(summary.Cell(1, 1), p.IsArabic ? p.Report.TitleAr : p.Report.TitleEn); summary.Range(1, 1, 1, 10).Merge();
        summary.Cell(1, 1).Style.Font.FontSize = 19; summary.Cell(1, 1).Style.Font.Bold = true; summary.Row(1).Height = 36;
        var metadata = new (string Label, string Value)[] {
            (T(p, "Generated by", "أنشأه"), p.GeneratedBy), (T(p, "Scope", "النطاق"), p.ScopeLabel),
            (T(p, "From date", "من تاريخ"), p.Report.Window.FromDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            (T(p, "To date", "إلى تاريخ"), p.Report.Window.ToDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
            (T(p, "Time zone", "المنطقة الزمنية"), p.Report.Window.ReportTimeZoneId),
            (T(p, "As of UTC", "كما في UTC"), p.Report.Window.AsOfUtc.ToString("O", CultureInfo.InvariantCulture)),
            (T(p, "Generated UTC", "وقت الإنشاء UTC"), p.Report.Window.GeneratedAtUtc.ToString("O", CultureInfo.InvariantCulture)),
            (T(p, "Data status", "حالة البيانات"), ReportPresentationText.Status(p.Report.DataStatus.ToString(), p.IsArabic)),
            (T(p, "Detail rows", "صفوف التفاصيل"), p.Report.DetailRowCount.ToString(CultureInfo.InvariantCulture)) };
        for (var i = 0; i < metadata.Length; ++i) { Text(summary.Cell(i + 3, 1), metadata[i].Label); Text(summary.Cell(i + 3, 2), metadata[i].Value); }
        summary.Cell(5, 2).Value = p.Report.Window.FromDate.ToDateTime(TimeOnly.MinValue); summary.Cell(5, 2).Style.NumberFormat.Format = "yyyy-mm-dd";
        summary.Cell(6, 2).Value = p.Report.Window.ToDate.ToDateTime(TimeOnly.MinValue); summary.Cell(6, 2).Style.NumberFormat.Format = "yyyy-mm-dd";
        summary.Cell(8, 2).Value = p.Report.Window.AsOfUtc; summary.Cell(8, 2).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
        summary.Cell(9, 2).Value = p.Report.Window.GeneratedAtUtc; summary.Cell(9, 2).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
        summary.Column(2).Width = 32;
        MetricTable(summary, p, p.Report.Metrics.Select(m => ("", m)), 14, ct);
        var warnings = Sheet(book, "02 Filters and Quality", p.IsArabic); Header(warnings, 1, [T(p, "Filter / warning", "الفلتر أو التنبيه"), T(p, "Value", "القيمة")]);
        var filterRow = 2;
        foreach (var f in ReportPresentationText.Filters(p)) { Text(warnings.Cell(filterRow, 1), f.Label); Text(warnings.Cell(filterRow++, 2), f.Value); }
        foreach (var warning in p.Report.Warnings) { Text(warnings.Cell(filterRow, 1), T(p, "Data quality warning", "تنبيه جودة البيانات")); Text(warnings.Cell(filterRow++, 2), warning); }
        warnings.Column(1).Width = 36; warnings.Column(2).Width = 70; warnings.Range(1, 1, filterRow - 1, 2).SetAutoFilter();
        var trends = Sheet(book, "03 Trends", p.IsArabic);
        MetricTable(trends, p, p.Report.Series.SelectMany(s => s.Metrics.Select(m => (p.IsArabic ? s.NameAr : s.NameEn ?? s.Key, m))), 1, ct);
        var groups = Sheet(book, "04 Breakdowns", p.IsArabic);
        MetricTable(groups, p, p.Report.Breakdowns.SelectMany(s => s.Metrics.Select(m => (p.IsArabic ? s.NameAr : s.NameEn ?? s.Key, m))), 1, ct);
        var details = Sheet(book, "05 Details", p.IsArabic);
        Header(details, 1, [T(p, "Resource", "المورد"), T(p, "Reference", "المرجع"), T(p, "Business date", "تاريخ العمل"),
            T(p, "Recorded UTC", "وقت التسجيل UTC"), T(p, "Status", "الحالة"), T(p, "Amount EGP", "القيمة جنيه"), T(p, "Practice ID", "معرف العيادة")]);
        var row = 2;
        foreach (var r in p.Report.Records)
        {
            ct.ThrowIfCancellationRequested();
            Text(details.Cell(row, 1), ReportPresentationText.Resource(r.ResourceType, p.IsArabic)); Text(details.Cell(row, 2), r.Reference);
            details.Cell(row, 3).Value = r.BusinessDate.ToDateTime(TimeOnly.MinValue);
            details.Cell(row, 4).Value = r.RecordedAtUtc;
            Text(details.Cell(row, 5), ReportPresentationText.Status(r.Status, p.IsArabic)); if (r.Amount is { } amount) details.Cell(row, 6).Value = amount;
            Text(details.Cell(row, 7), r.PracticeId?.ToString() ?? ""); ++row;
        }
        if (row > 2)
        {
            details.Range(2, 3, row - 1, 3).Style.NumberFormat.Format = "yyyy-mm-dd";
            details.Range(2, 4, row - 1, 4).Style.NumberFormat.Format = "yyyy-mm-dd hh:mm:ss";
            details.Range(2, 6, row - 1, 6).Style.NumberFormat.Format = "#,##0.00;[Red](#,##0.00);-";
        }
        details.Range(1, 1, Math.Max(1, row - 1), 7).SetAutoFilter(); details.Columns(1, 7).Width = 24; details.Column(2).Width = 40; details.Column(7).Width = 40;
        details.Rows(2, Math.Max(2, row - 1)).Height = 28;
        var graphics = Sheet(book, "06 Charts", p.IsArabic);
        var values = ChartMetrics(p.Report);
        if (values.Length > 0)
        {
            Text(graphics.Cell(1, 1), T(p, "Selected percentage KPIs", "مؤشرات النسب المختارة"));
            using var png = new MemoryStream(ReportChartPngRenderer.Render(values.Select(m => m.Value!.Value).ToArray()));
            graphics.AddPicture(png).MoveTo(graphics.Cell(3, 4));
            for (var i = 0; i < values.Length; ++i) { Text(graphics.Cell(i * 2 + 3, 1), p.IsArabic ? values[i].NameAr : values[i].NameEn); graphics.Cell(i * 2 + 3, 2).Value = values[i].Value!.Value / 100; graphics.Cell(i * 2 + 3, 2).Style.NumberFormat.Format = "0.0%"; }
        }
        else Text(graphics.Cell(1, 1), T(p, "No measured percentage data", "لا توجد نسب مقاسة"));
        var comparisons = Sheet(book, "07 Comparisons", p.IsArabic);
        Header(comparisons, 1, [T(p, "Metric", "المؤشر"), T(p, "Previous from", "بداية الفترة السابقة"), T(p, "Previous to", "نهاية الفترة السابقة"),
            T(p, "Current", "الحالي"), T(p, "Previous", "السابق"), T(p, "Absolute change", "التغير المطلق"), T(p, "Relative change", "التغير النسبي"),
            T(p, "Data status", "حالة البيانات"), T(p, "Warning", "التنبيه")]);
        var comparisonRow = 2;
        foreach (var c in p.Report.PreviousPeriodComparisons ?? [])
        {
            ct.ThrowIfCancellationRequested();
            var m = p.Report.Metrics.Single(x => x.MetricCode == c.MetricCode);
            Text(comparisons.Cell(comparisonRow, 1), p.IsArabic ? m.NameAr : m.NameEn);
            comparisons.Cell(comparisonRow, 2).Value = c.PreviousFromDate.ToDateTime(TimeOnly.MinValue);
            comparisons.Cell(comparisonRow, 3).Value = c.PreviousToDate.ToDateTime(TimeOnly.MinValue);
            comparisons.Range(comparisonRow, 2, comparisonRow, 3).Style.NumberFormat.Format = "yyyy-mm-dd";
            if (c.CurrentValue is { } current) comparisons.Cell(comparisonRow, 4).Value = m.Unit == "percent" ? current / 100 : current;
            if (c.PreviousValue is { } previous) comparisons.Cell(comparisonRow, 5).Value = m.Unit == "percent" ? previous / 100 : previous;
            if (c.AbsoluteChange is { } change) comparisons.Cell(comparisonRow, 6).Value = m.Unit == "percent" ? change / 100 : change;
            comparisons.Range(comparisonRow, 4, comparisonRow, 6).Style.NumberFormat.Format = m.Unit == "percent" ? "0.0%" : m.Unit == "EGP" ? "#,##0.00" : "#,##0.##";
            if (c.RelativeChangePercent is { } relative) comparisons.Cell(comparisonRow, 7).Value = relative / 100;
            comparisons.Cell(comparisonRow, 7).Style.NumberFormat.Format = "0.0%";
            Text(comparisons.Cell(comparisonRow, 8), ReportPresentationText.Status(c.DataStatus.ToString(), p.IsArabic));
            Text(comparisons.Cell(comparisonRow++, 9), c.WarningCode ?? "");
        }
        if (comparisonRow > 2) comparisons.Range(1, 1, comparisonRow - 1, 9).SetAutoFilter();
        else Text(comparisons.Cell(2, 1), T(p, "Previous-period comparison was not requested", "لم تُطلب المقارنة بالفترة السابقة"));
        ct.ThrowIfCancellationRequested();
        book.SaveAs(stream);
        ct.ThrowIfCancellationRequested();
    }
    public static ReportMetric[] ChartMetrics(ReportModel report) => report.Metrics.Where(m => m.Unit == "percent" && m.Value != null).Take(6).ToArray();
    public static string ChartDataUrl(ReportModel report) => "data:image/png;base64," + Convert.ToBase64String(ReportChartPngRenderer.Render(ChartMetrics(report).Select(m => m.Value!.Value).ToArray()));
    public static string DecimalText(decimal? value) => value?.ToString("#,##0.##", CultureInfo.InvariantCulture) ?? "-";
    private static string PrintFooter(ReportPresentation p)
        => $"<div dir='{(p.IsArabic ? "rtl" : "ltr")}' style='width:100%;text-align:center;font:10px Tahoma,Arial,sans-serif;color:#526976'>" +
           $"WASLA · {WebUtility.HtmlEncode(p.Report.ReportCode)} · {WebUtility.HtmlEncode(PdfPrintPresentation.Confidentiality(p.Report.Scope.Actor, p.IsArabic))}<br/>" +
           $"<span dir='ltr'>{p.Report.Window.GeneratedAtUtc.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}</span> · " +
           $"{(p.IsArabic ? "صفحة" : "Page")} <span class='pageNumber'></span> / <span class='totalPages'></span></div>";
    private static string T(ReportPresentation p, string en, string ar) => p.IsArabic ? ar : en;
    private static IXLWorksheet Sheet(XLWorkbook b, string name, bool rtl)
    {
        var s = b.Worksheets.Add(name); s.RightToLeft = rtl; s.ShowGridLines = false; s.Style.Font.FontName = "Tahoma"; s.Style.Font.FontSize = 11;
        s.Style.Alignment.Vertical = XLAlignmentVerticalValues.Top; s.Style.Alignment.WrapText = true;
        s.Columns(1, 10).Width = 25; s.Column(1).Width = 38; s.SheetView.FreezeRows(1);
        s.PageSetup.PageOrientation = XLPageOrientation.Landscape; s.PageSetup.FitToPages(1, 0); s.PageSetup.SetRowsToRepeatAtTop(1, 1);
        return s;
    }
    private static void Header(IXLWorksheet s, int row, string[] labels)
    {
        for (var i = 0; i < labels.Length; ++i) Text(s.Cell(row, i + 1), labels[i]);
        var range = s.Range(row, 1, row, labels.Length); range.Style.Fill.BackgroundColor = XLColor.FromHtml("#143C50");
        range.Style.Font.FontColor = XLColor.White; range.Style.Font.Bold = true; s.Row(row).Height = 32;
    }
    private static void MetricTable(IXLWorksheet s, ReportPresentation p, IEnumerable<(string Group, ReportMetric Metric)> metrics, int headerRow, CancellationToken ct)
    {
        Header(s, headerRow, [T(p, "Group / metric", "المجموعة أو المؤشر"), T(p, "Value", "القيمة"), T(p, "Unit", "الوحدة"), T(p, "Numerator", "البسط"),
            T(p, "Denominator", "المقام"), T(p, "Eligible", "المؤهل"), T(p, "Excluded", "المستبعد"), T(p, "Data status", "حالة البيانات"),
            T(p, "Metric code", "رمز المؤشر"), T(p, "Warning", "التنبيه")]);
        var row = headerRow + 1;
        foreach (var (group, m) in metrics)
        {
            ct.ThrowIfCancellationRequested();
            Text(s.Cell(row, 1), (group == "" ? "" : group + " / ") + (p.IsArabic ? m.NameAr : m.NameEn));
            if (m.Value is { } value) s.Cell(row, 2).Value = m.Unit == "percent" ? value / 100 : value;
            s.Cell(row, 2).Style.NumberFormat.Format = m.Unit == "percent" ? "0.0%" : m.Unit == "EGP" ? "#,##0.00;[Red](#,##0.00);-" : "#,##0.##";
            Text(s.Cell(row, 3), ReportPresentationText.Unit(m.Unit, p.IsArabic)); if (m.Numerator is { } n) s.Cell(row, 4).Value = n; if (m.Denominator is { } d) s.Cell(row, 5).Value = d;
            s.Cell(row, 6).Value = m.EligibleSampleCount; s.Cell(row, 7).Value = m.ExcludedSampleCount;
            Text(s.Cell(row, 8), ReportPresentationText.Status(m.DataStatus.ToString(), p.IsArabic)); Text(s.Cell(row, 9), m.MetricCode); Text(s.Cell(row, 10), m.WarningCode ?? "");
            s.Row(row).Height = 36; ++row;
        }
        s.Range(headerRow, 1, Math.Max(headerRow, row - 1), 10).SetAutoFilter();
        s.SheetView.FreezeRows(headerRow); s.PageSetup.SetRowsToRepeatAtTop(headerRow, headerRow);
    }
    private static void Text(IXLCell cell, string value)
    {
        cell.Value = WebUtility.HtmlDecode(value); cell.Style.NumberFormat.Format = "@"; cell.Style.IncludeQuotePrefix = true;
    }
}
