using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Reporting;
using PuppeteerSharp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Reports;

public interface IChromiumBrowserRuntime
{
    bool BrowserDownloaded { get; }
    Task EnsureBrowserDownloadedAsync(CancellationToken ct);
    Task<IBrowser> LaunchAsync(LaunchOptions options);

    async Task<ChromiumRenderScope> OpenRenderScopeAsync(LaunchOptions options)
    {
        var browser = await LaunchAsync(options);
        return new ChromiumRenderScope(() => browser.NewPageAsync(), browser);
    }
}

public sealed class ChromiumRenderScope(Func<Task<IPage>> openPage, IAsyncDisposable lifetime) : IAsyncDisposable
{
    public Task<IPage> OpenPageAsync() => openPage();
    public ValueTask DisposeAsync() => lifetime.DisposeAsync();
}

public sealed class ChromiumBrowserRuntime : IChromiumBrowserRuntime, IAsyncDisposable
{
    private readonly ILogger<ChromiumBrowserRuntime> logger;
    private readonly Func<LaunchOptions, Task<IBrowser>> launch;
    private readonly int launchTimeout;
    private readonly object browserLock = new();
    private Task<IBrowser>? browserProcess;
    private bool disposed;

    public ChromiumBrowserRuntime(ILogger<ChromiumBrowserRuntime> logger, IOptions<Phase18Options>? options = null)
        : this(logger, (options?.Value ?? new Phase18Options()).PdfTimeoutSeconds, settings => Puppeteer.LaunchAsync(settings)) { }

    internal ChromiumBrowserRuntime(ILogger<ChromiumBrowserRuntime> logger, int timeout,
        Func<LaunchOptions, Task<IBrowser>> launch)
    {
        this.logger = logger;
        this.launch = launch;
        launchTimeout = checked(timeout * 1000);
    }
    // One coordinator across all renderers and DI containers in this worker process.
    private static readonly BrowserDownloadCoordinator Downloads = new();
    public bool BrowserDownloaded => Downloads.BrowserDownloaded;
    public Task EnsureBrowserDownloadedAsync(CancellationToken ct) => Downloads.EnsureAsync(DownloadAsync, ct);
    public Task<IBrowser> LaunchAsync(LaunchOptions options) => launch(options);

    public async Task<ChromiumRenderScope> OpenRenderScopeAsync(LaunchOptions options)
    {
        Task<IBrowser> pending;
        options.Timeout = Math.Min(options.Timeout, launchTimeout);
        lock (browserLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (browserProcess is null || browserProcess.IsFaulted || browserProcess.IsCanceled)
                browserProcess = ReplaceBrowserAsync(null, options);
            pending = browserProcess;
        }

        var browser = await pending;
        if (!browser.IsConnected)
        {
            lock (browserLock)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (ReferenceEquals(browserProcess, pending))
                    browserProcess = ReplaceBrowserAsync(browser, options);
                pending = browserProcess!;
            }
            browser = await pending;
        }

        // A new browser context owns cookies, storage, and pages for every individual document.
        var context = await browser.CreateBrowserContextAsync();
        return new ChromiumRenderScope(() => context.NewPageAsync(), context);
    }

    private async Task<IBrowser> ReplaceBrowserAsync(IBrowser? disconnected, LaunchOptions options)
    {
        if (disconnected is not null)
        {
            try { await disconnected.DisposeAsync(); }
            catch (Exception ex) { PdfRuntimeLog.CleanupEnded(logger, ex.GetType().Name); }
        }

        return await LaunchAsync(options);
    }

    public async ValueTask DisposeAsync()
    {
        Task<IBrowser>? pending;
        lock (browserLock)
        {
            if (disposed) return;
            disposed = true;
            pending = browserProcess;
            browserProcess = null;
        }
        if (pending is null) return;
        try { await using var browser = await pending; }
        catch (Exception ex) { PdfRuntimeLog.CleanupEnded(logger, ex.GetType().Name); }
    }

    private async Task DownloadAsync()
    {
        var fetcher = new BrowserFetcher();
        PdfRuntimeLog.Provisioning(logger, fetcher.CacheDir);
        try
        {
            await fetcher.DownloadAsync();
            PdfRuntimeLog.Provisioned(logger);
        }
        catch (Exception ex)
        {
            // Exception messages from browser/HTML tooling can contain document data or local paths.
            PdfRuntimeLog.DownloadFailed(logger, ex.GetType().Name);
            throw;
        }
    }
}

internal sealed class BrowserDownloadCoordinator : IDisposable
{
    private readonly SemaphoreSlim _browserDownloadLock = new(1, 1);
    private volatile bool _browserDownloaded;
    private Task? _download;
    public bool BrowserDownloaded => _browserDownloaded;

    public async Task EnsureAsync(Func<Task> download, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (_browserDownloaded) return;
        Task pending;
        await _browserDownloadLock.WaitAsync(ct);
        try
        {
            if (_browserDownloaded) return;
            if (_download is null || _download.IsFaulted || _download.IsCanceled)
            {
                _download = DownloadAsync(download);
                // A request can stop waiting before the non-cancellable library download finishes.
                _ = _download.ContinueWith(t => { _ = t.Exception; }, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            pending = _download;
        }
        finally { _browserDownloadLock.Release(); }
        await pending.WaitAsync(ct);
    }

    private async Task DownloadAsync(Func<Task> download)
    {
        await download();
        _browserDownloaded = true;
    }

    public void Dispose() => _browserDownloadLock.Dispose();
}
