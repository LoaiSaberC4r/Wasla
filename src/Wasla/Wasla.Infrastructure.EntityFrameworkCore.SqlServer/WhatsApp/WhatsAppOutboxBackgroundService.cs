using BuildingBlock.Application.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;

internal sealed partial class WhatsAppOutboxBackgroundService(IServiceScopeFactory scopes, WhatsAppConfiguration configuration,
    IDateTimeProvider clock, ILogger<WhatsAppOutboxBackgroundService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var delay = 15;
                try
                {
                    var options = configuration.Active(clock.UtcNow);
                    if (options is not null)
                    {
                        delay = options.Outbox.PollingIntervalSeconds;
                        await using var scope = scopes.CreateAsyncScope();
                        await scope.ServiceProvider.GetRequiredService<WhatsAppOutboxProcessor>().ProcessBatchAsync(stoppingToken);
                    }
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { CycleFailed(logger, ex.GetType().Name); delay = 30; }
                await Task.Delay(TimeSpan.FromSeconds(delay), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    [LoggerMessage(EventId = 4712, Level = LogLevel.Warning, Message = "WhatsApp outbox cycle failed ({FailureType}). Its persisted state controls recovery.")]
    private static partial void CycleFailed(ILogger logger, string failureType);
}
