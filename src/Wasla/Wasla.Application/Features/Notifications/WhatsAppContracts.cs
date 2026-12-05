namespace Wasla.Application.Features.Notifications;

public sealed record WhatsAppMessage(string PhoneNumber, string Text);

public enum WhatsAppSubmissionStatus { Accepted, TransientRejection, PermanentRejection, Unknown, Suppressed }

public sealed record WhatsAppSubmission(WhatsAppSubmissionStatus Status, string? FailureCode = null, string? ProviderMessageId = null,
    int? HttpStatusCode = null);

public enum WhatsAppReadinessState { Working, Starting, Stopped, Failed, ScanQr, AuthenticationFailed, Unavailable, Timeout, Unexpected }

public sealed record WhatsAppReadiness(WhatsAppReadinessState State, int? HttpStatusCode = null);

public interface IWhatsAppReadinessProbe
{
    Task<WhatsAppReadiness> CheckAsync(WhatsAppOptions options, CancellationToken cancellationToken);
}

public interface IWhatsAppSender
{
    Task<WhatsAppSubmission> SendAsync(WhatsAppMessage message, WhatsAppOptions options, CancellationToken cancellationToken);
}

public interface IWhatsAppTemplateRenderer
{
    string Render(string templateCode, int version, string language, string reference, DateTime appointmentLocal);
    string Render(string templateCode, int version, string language, WhatsAppTemplateData data);
}

public abstract record WhatsAppTemplateData;
public sealed record WhatsAppGenericData : WhatsAppTemplateData;
public sealed record WhatsAppReservationData(string Reference, DateTime AppointmentLocal) : WhatsAppTemplateData;
public sealed record WhatsAppSubscriptionData(string PlanCode, string? NameAr, string? NameEn, DateTime? EndsAtUtc) : WhatsAppTemplateData;

public interface IWhatsAppSourceCapture
{
    Task SubscriptionAsync(string templateCode, Wasla.Domain.Subscriptions.DoctorSubscription period, Guid userId, string eventKey,
        Guid? reminderId, WhatsAppSubscriptionData presentation, DateTime now, CancellationToken cancellationToken);
    Task ReceptionCreatedAsync(Wasla.Domain.Practices.Reception reception, DateTime now, CancellationToken cancellationToken);
}

public sealed class WhatsAppOptions
{
    public const string SectionName = "WhatsApp";
    public bool Enabled { get; set; }
    public string Provider { get; set; } = "";
    public string BaseUrl { get; set; } = "";
    public string ApiKey { get; set; } = "";
    public string Session { get; set; } = "";
    public int TimeoutSeconds { get; set; } = 20;
    public WhatsAppReadinessOptions Readiness { get; set; } = new();
    public WhatsAppPrivacyOptions Privacy { get; set; } = new();
    public WhatsAppActivationOptions Activation { get; set; } = new();
    public WhatsAppOutboxOptions Outbox { get; set; } = new();
}

public sealed class WhatsAppActivationOptions
{
    public DateTime? ActivatedAtUtc { get; set; }
}

public sealed class WhatsAppReadinessOptions
{
    public int TimeoutSeconds { get; set; } = 10;
    public int InitialRetryDelaySeconds { get; set; } = 30;
    public int MaxRetryDelaySeconds { get; set; } = 300;
    public int MaxDeferrals { get; set; } = 8;
}

public sealed class WhatsAppPrivacyOptions
{
    public bool ClinicalReleaseApproved { get; set; }
}

public sealed class WhatsAppOutboxOptions
{
    public bool Enabled { get; set; } = true;
    public int PollingIntervalSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 10;
    public int MaximumConcurrentDeliveries { get; set; } = 1;
    public int ClaimLeaseSeconds { get; set; } = 120;
    public int MaxAttempts { get; set; } = 5;
    public int InitialRetryDelaySeconds { get; set; } = 60;
    public int MaxRetryDelaySeconds { get; set; } = 3600;
}
