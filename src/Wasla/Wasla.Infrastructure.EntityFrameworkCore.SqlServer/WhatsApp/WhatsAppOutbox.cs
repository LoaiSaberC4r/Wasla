using Wasla.Application.Features.Notifications;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;

public enum WhatsAppOutboxStatus { Pending = 1, Processing, ProviderAccepted, Failed, Suppressed, Unknown, Deferred }

public sealed class WhatsAppOutboxMessage
{
    private WhatsAppOutboxMessage() { }

    internal WhatsAppOutboxMessage(NotificationDelivery delivery, string phone, Guid? phoneRevision, string text, DateTime now)
    {
        Id = Guid.NewGuid();
        NotificationDeliveryId = delivery.Id;
        LogicalDeliveryKey = delivery.LogicalDeliveryKey;
        PhoneNumber = phone;
        PhoneRevision = phoneRevision;
        MessageText = text;
        TemplateCode = delivery.TemplateCode;
        TemplateVersion = delivery.TemplateVersion;
        CreatedAtUtc = now;
        NextAttemptAtUtc = now;
    }

    public Guid Id { get; private set; }
    public Guid NotificationDeliveryId { get; private set; }
    public string LogicalDeliveryKey { get; private set; } = "";
    public string? PhoneNumber { get; private set; }
    public Guid? PhoneRevision { get; private set; }
    public string? MessageText { get; private set; }
    public string TemplateCode { get; private set; } = "";
    public int TemplateVersion { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public WhatsAppOutboxStatus Status { get; private set; } = WhatsAppOutboxStatus.Pending;
    public int AttemptCount { get; private set; }
    public int ReadinessDeferralCount { get; private set; }
    public Guid? RetryAuditId { get; private set; }
    public DateTime? LastAttemptAtUtc { get; private set; }
    public DateTime? NextAttemptAtUtc { get; private set; }
    public Guid? ProcessingToken { get; private set; }
    public DateTime? LeaseUntilUtc { get; private set; }
    public DateTime? SubmissionStartedAtUtc { get; private set; }
    public string? ProviderMessageId { get; private set; }
    public string? FailureCode { get; private set; }
    public DateTime? CompletedAtUtc { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
}

public sealed class WhatsAppOutbox(WaslaDbContext db, IWhatsAppTemplateRenderer renderer)
{
    internal void Queue(NotificationDelivery delivery, string phone, Guid? revision, string language,
        WhatsAppTemplateData data, DateTime now)
    {
        var text = renderer.Render(WhatsAppTemplateCatalog.ForEvent(delivery.TemplateCode), delivery.TemplateVersion, language, data);
        db.WhatsAppOutboxMessages.Add(new(delivery, phone, revision, text, now));
    }
}
