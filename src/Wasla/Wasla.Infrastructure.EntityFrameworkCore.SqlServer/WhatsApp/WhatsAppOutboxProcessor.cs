using Microsoft.Extensions.DependencyInjection;
using System.Data;
using System.Diagnostics;
using BuildingBlock.Application.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;

public sealed partial class WhatsAppOutboxProcessor(WaslaDbContext db, WhatsAppDeliveryGuard guard, WhatsAppConfiguration configuration,
    IWhatsAppSender sender, IDateTimeProvider clock, ILogger<WhatsAppOutboxProcessor> logger, IWhatsAppReadinessProbe readinessProbe,
    IServiceScopeFactory? scopeFactory = null)
{
    public async Task<int> ProcessBatchAsync(CancellationToken ct = default)
    {
        var options = configuration.Active(clock.UtcNow);
        if (options is null || !guard.NotificationsEnabled) return 0;
        var now = clock.UtcNow;
        var ids = await Available(now).OrderBy(m => m.NextAttemptAtUtc).ThenBy(m => m.Id)
            .Select(m => m.Id).Take(options.Outbox.BatchSize).ToArrayAsync(ct);
        var workers = Math.Min(options.Outbox.MaximumConcurrentDeliveries, ids.Length);
        if (workers > 1 && scopeFactory is not null)
        {
            var counts = await Task.WhenAll(Enumerable.Range(0, workers).Select(async index =>
            {
                await using var scope = scopeFactory.CreateAsyncScope();
                var processor = scope.ServiceProvider.GetRequiredService<WhatsAppOutboxProcessor>();
                return await processor.ProcessCandidatesAsync(ids.Where((_, position) => position % workers == index), options, ct);
            }));
            return counts.Sum();
        }
        return await ProcessCandidatesAsync(ids, options, ct);
    }

    private async Task<int> ProcessCandidatesAsync(IEnumerable<Guid> ids, WhatsAppOptions options, CancellationToken ct)
    {
        var handled = 0;
        foreach (var id in ids)
        {
            ct.ThrowIfCancellationRequested();
            if (!guard.NotificationsEnabled || configuration.Active(clock.UtcNow) != options) break;
            try
            {
                if (await ProcessAsync(id, options, ct)) handled++;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // The persisted submission marker determines recovery if a database commit or worker fails.
                db.ChangeTracker.Clear();
                WorkFailed(logger, id);
            }
        }
        return handled;
    }

    private IQueryable<WhatsAppOutboxMessage> Available(DateTime now) => db.WhatsAppOutboxMessages.Where(m =>
        (m.Status == WhatsAppOutboxStatus.Pending || m.Status == WhatsAppOutboxStatus.Deferred) && m.NextAttemptAtUtc <= now ||
        m.Status == WhatsAppOutboxStatus.Processing && m.LeaseUntilUtc <= now);

    private IQueryable<WhatsAppOutboxMessage> Owned(Guid id, Guid token) => db.WhatsAppOutboxMessages.Where(m =>
        m.Id == id && m.Status == WhatsAppOutboxStatus.Processing && m.ProcessingToken == token);

    private async Task<bool> ProcessAsync(Guid id, WhatsAppOptions options, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var available = Available(now).Where(m => m.Id == id);
        var metadata = await (from m in available.AsNoTracking()
                              join d in db.NotificationDeliveries.AsNoTracking() on m.NotificationDeliveryId equals d.Id
                              join e in db.NotificationEvents.AsNoTracking() on d.NotificationEventId equals e.Id
                              select new { Message = m, Source = e }).SingleOrDefaultAsync(ct);
        if (metadata is null) return false;
        var message = metadata.Message;
        var source = metadata.Source;
        var elapsed = Stopwatch.StartNew();
        if (message.SubmissionStartedAtUtc.HasValue || message.AttemptCount >= options.Outbox.MaxAttempts)
        {
            var status = message.SubmissionStartedAtUtc.HasValue ? WhatsAppOutboxStatus.Unknown : WhatsAppOutboxStatus.Failed;
            var code = status == WhatsAppOutboxStatus.Unknown ? "WhatsApp.SubmissionInterrupted" : "WhatsApp.AttemptsExhausted";
            var changed = await CompleteAsync(available.Where(m => m.RowVersion == message.RowVersion), message, status, code, null, null, now, ct);
            if (changed) Report(message, source, status, code, elapsed.ElapsedMilliseconds);
            return changed;
        }

        var token = Guid.NewGuid();
        var lease = now.AddSeconds(options.Outbox.ClaimLeaseSeconds);
        var claimed = await available.Where(m => m.SubmissionStartedAtUtc == null && m.AttemptCount < options.Outbox.MaxAttempts)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, WhatsAppOutboxStatus.Processing)
                .SetProperty(m => m.ProcessingToken, token).SetProperty(m => m.LeaseUntilUtc, lease), ct);
        if (claimed != 1) return false;

        var owned = Owned(id, token);
        var intent = await (from d in db.NotificationDeliveries.AsNoTracking()
                            join i in db.NotificationIntents.AsNoTracking() on d.NotificationIntentId equals i.Id
                            where d.Id == message.NotificationDeliveryId select i).SingleAsync(ct);
        if (intent.ExpiresAtUtc < clock.UtcNow)
            return await CompleteAsync(owned, message, WhatsAppOutboxStatus.Suppressed, "WhatsApp.SourceExpired", null, null, clock.UtcNow, ct);

        var readinessElapsed = Stopwatch.StartNew();
        var readiness = await readinessProbe.CheckAsync(options, ct);
        var readinessCode = readiness.State.ToString();
        if (logger.IsEnabled(LogLevel.Information))
            ProviderOperation(logger, message.NotificationDeliveryId, message.LogicalDeliveryKey, "WAHA", "Readiness",
                readiness.HttpStatusCode, readinessCode, message.AttemptCount, readinessElapsed.ElapsedMilliseconds, null);
        if (readiness.State != WhatsAppReadinessState.Working)
        {
            now = clock.UtcNow;
            var count = message.ReadinessDeferralCount + 1;
            var nextCheck = now.AddSeconds(Math.Min(options.Readiness.MaxRetryDelaySeconds,
                options.Readiness.InitialRetryDelaySeconds * Math.Pow(2, count - 1)));
            var reason = $"WhatsApp.Readiness.{readinessCode}";
            if (count >= options.Readiness.MaxDeferrals || intent.ExpiresAtUtc <= now)
                return await CompleteAsync(owned, message, WhatsAppOutboxStatus.Suppressed, reason, null, null, now, ct);
            if (intent.ExpiresAtUtc is { } expiry && nextCheck > expiry) nextCheck = expiry;
            return await owned.Where(m => m.LeaseUntilUtc > now && m.SubmissionStartedAtUtc == null)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, WhatsAppOutboxStatus.Deferred)
                    .SetProperty(m => m.ReadinessDeferralCount, count).SetProperty(m => m.FailureCode, reason)
                    .SetProperty(m => m.NextAttemptAtUtc, nextCheck).SetProperty(m => m.ProcessingToken, (Guid?)null)
                    .SetProperty(m => m.LeaseUntilUtc, (DateTime?)null), ct) == 1;
        }

        Task<WhatsAppSubmission> submission;
        var sendElapsed = new Stopwatch();
        // Take the patient identity lock before the source lock, in the same order as identity writers.
        // Keep both through request initiation, with no transaction spanning HTTP.
        await using (source.PatientId.HasValue
            ? await NotificationSourceLock.SessionAsync(db, PatientIdentityStore.LockResource, ct)
            : null)
        await using (await NotificationSourceLock.SessionAsync(db, NotificationSourceLock.Resource(source), ct))
        {
            var admission = await AdmitAsync(owned, source, options, ct);
            if (admission.Message is null) return false;
            message = admission.Message;
            if (admission.Denial is { } denial)
            {
                Report(message, source, WhatsAppOutboxStatus.Suppressed, denial, elapsed.ElapsedMilliseconds);
                return true;
            }
            sendElapsed.Start();
            submission = guard.NotificationsEnabled && configuration.Active(clock.UtcNow) == options
                ? sender.SendAsync(new(message.PhoneNumber!, message.MessageText!), options, ct)
                : Task.FromResult(new WhatsAppSubmission(WhatsAppSubmissionStatus.Suppressed, "WhatsApp.DisabledOrConfigurationChanged"));
        }

        WhatsAppSubmission outcome;
        try { outcome = await submission; }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            outcome = new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.SubmissionInterrupted");
        }

        var finalStatus = outcome.Status switch
        {
            WhatsAppSubmissionStatus.Accepted => WhatsAppOutboxStatus.ProviderAccepted,
            WhatsAppSubmissionStatus.TransientRejection when message.AttemptCount < options.Outbox.MaxAttempts => WhatsAppOutboxStatus.Pending,
            WhatsAppSubmissionStatus.TransientRejection or WhatsAppSubmissionStatus.PermanentRejection => WhatsAppOutboxStatus.Failed,
            WhatsAppSubmissionStatus.Suppressed => WhatsAppOutboxStatus.Suppressed,
            _ => WhatsAppOutboxStatus.Unknown
        };
        now = clock.UtcNow;
        var next = finalStatus == WhatsAppOutboxStatus.Pending
            ? now.AddSeconds(Math.Min(options.Outbox.MaxRetryDelaySeconds, options.Outbox.InitialRetryDelaySeconds * Math.Pow(2, message.AttemptCount - 1)))
            : (DateTime?)null;
        var outcomeCode = outcome.FailureCode ?? outcome.Status.ToString();
        if (logger.IsEnabled(LogLevel.Information))
            ProviderOperation(logger, message.NotificationDeliveryId, message.LogicalDeliveryKey, "WAHA", "Send",
                outcome.HttpStatusCode, outcomeCode, message.AttemptCount, sendElapsed.ElapsedMilliseconds, outcome.ProviderMessageId);
        if (await CompleteAsync(owned, message, finalStatus, outcome.FailureCode, outcome.ProviderMessageId, next, now, ct))
            Report(message, source, finalStatus, outcome.FailureCode, elapsed.ElapsedMilliseconds);
        return true;
    }

    private async Task<(WhatsAppOutboxMessage? Message, string? Denial)> AdmitAsync(IQueryable<WhatsAppOutboxMessage> owned,
        NotificationEvent source, WhatsAppOptions options, CancellationToken ct)
    {
        // Hold consistent reads of mutable account and authority rows through the durable boundary.
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var message = await owned.AsNoTracking().SingleOrDefaultAsync(ct);
        if (message is null || message.LeaseUntilUtc <= clock.UtcNow) return (null, null);

        var delivery = await db.NotificationDeliveries.AsNoTracking().SingleAsync(d => d.Id == message.NotificationDeliveryId, ct);
        var denial = await guard.DenialAsync(delivery, source, message, options, ct);
        var now = clock.UtcNow;
        if (denial is not null || message.PhoneNumber is null || message.MessageText is null)
        {
            denial ??= "WhatsApp.PayloadMissing";
            await CompleteAsync(owned, message, WhatsAppOutboxStatus.Suppressed, denial, null, null, now, ct);
            await transaction.CommitAsync(ct);
            return (message, denial);
        }

        var started = await owned.Where(m => m.LeaseUntilUtc > now && m.SubmissionStartedAtUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.SubmissionStartedAtUtc, now)
                .SetProperty(m => m.LastAttemptAtUtc, now).SetProperty(m => m.AttemptCount, m => m.AttemptCount + 1)
                .SetProperty(m => m.ReadinessDeferralCount, 0)
                .SetProperty(m => m.LeaseUntilUtc, now.AddSeconds(options.Outbox.ClaimLeaseSeconds)), ct);
        if (started != 1) return (null, null);
        message = await owned.AsNoTracking().SingleAsync(ct);
        await transaction.CommitAsync(ct);
        return (message, null);
    }

    private async Task<bool> CompleteAsync(IQueryable<WhatsAppOutboxMessage> query, WhatsAppOutboxMessage message, WhatsAppOutboxStatus status,
        string? code, string? providerId, DateTime? next, DateTime now, CancellationToken ct)
    {
        var erasePayload = status is WhatsAppOutboxStatus.Suppressed or WhatsAppOutboxStatus.Unknown or WhatsAppOutboxStatus.ProviderAccepted;
        var auditId = next is null ? message.RetryAuditId : null;
        await using var transaction = auditId.HasValue && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct) : null;
        var changed = await query.ExecuteUpdateAsync(s => s.SetProperty(m => m.Status, status)
            .SetProperty(m => m.ProcessingToken, (Guid?)null).SetProperty(m => m.LeaseUntilUtc, (DateTime?)null)
            .SetProperty(m => m.SubmissionStartedAtUtc, m => next == null ? m.SubmissionStartedAtUtc : null)
            .SetProperty(m => m.FailureCode, code).SetProperty(m => m.ProviderMessageId, providerId)
            .SetProperty(m => m.NextAttemptAtUtc, next).SetProperty(m => m.CompletedAtUtc, next == null ? now : null)
            .SetProperty(m => m.PhoneNumber, m => erasePayload ? null : m.PhoneNumber)
            .SetProperty(m => m.PhoneRevision, m => erasePayload ? null : m.PhoneRevision)
            .SetProperty(m => m.MessageText, m => erasePayload ? null : m.MessageText), ct) == 1;
        if (changed && auditId is { } acceptedId)
        {
            var accepted = await db.NotificationAudits.AsNoTracking().SingleAsync(a => a.Id == acceptedId, ct);
            db.NotificationAudits.Add(new(Guid.NewGuid(), accepted.ActorApplicationUserId, message.NotificationDeliveryId,
                $"DeliveryRetry{status}", code ?? status.ToString(), acceptedId.ToString("N"), now));
            await db.SaveChangesAsync(ct);
        }
        if (transaction is not null) await transaction.CommitAsync(ct);
        return changed;
    }

    private void Report(WhatsAppOutboxMessage message, NotificationEvent source, WhatsAppOutboxStatus status, string? code, long elapsedMs)
    {
        var label = status.ToString();
        NotificationTelemetry.Record(logger, "notification.whatsapp.outcome", source.EventType, NotificationChannel.WhatsApp, label, code ?? "None");
        NotificationTelemetry.DispatchLag(clock.UtcNow - message.CreatedAtUtc);
        Outcome(logger, message.NotificationDeliveryId, source.EventType, label, message.AttemptCount, code ?? "None", elapsedMs);
    }

    [LoggerMessage(EventId = 4710, Level = LogLevel.Information,
        Message = "WhatsApp delivery {DeliveryId} for {EventType} is {Status}, attempt {AttemptCount}, code {FailureCode}, elapsed {ElapsedMs} ms.")]
    private static partial void Outcome(ILogger logger, Guid deliveryId, string eventType, string status, int attemptCount, string failureCode, long elapsedMs);

    [LoggerMessage(EventId = 4711, Level = LogLevel.Warning, Message = "WhatsApp outbox work {OutboxId} failed. Its persisted state controls recovery.")]
    private static partial void WorkFailed(ILogger logger, Guid outboxId);

    [LoggerMessage(EventId = 4713, Level = LogLevel.Information,
        Message = "{Provider} {Operation} for {DeliveryId} ({LogicalKey}), attempt {Attempt}, HTTP {HttpStatus}, outcome {OutcomeCode}, elapsed {ElapsedMs} ms, provider message {ProviderMessageId}.")]
    private static partial void ProviderOperation(ILogger logger, Guid deliveryId, string logicalKey, string provider,
        string operation, int? httpStatus, string outcomeCode, int attempt, long elapsedMs, string? providerMessageId);
}
