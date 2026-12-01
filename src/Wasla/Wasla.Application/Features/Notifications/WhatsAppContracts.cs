namespace Wasla.Application.Features.Notifications;

public sealed record WhatsAppMessage(string PhoneNumber, string Text);

public enum WhatsAppSubmissionStatus { Accepted, TransientRejection, PermanentRejection, Unknown, Suppressed }

public sealed record WhatsAppSubmission(WhatsAppSubmissionStatus Status, string? FailureCode = null, string? ProviderMessageId = null);

public interface IWhatsAppSender
{
    Task<WhatsAppSubmission> SendAsync(WhatsAppMessage message, WhatsAppOptions options, CancellationToken cancellationToken);
}

public interface IWhatsAppTemplateRenderer
{
    string Render(string templateCode, int version, string language, string reference, DateTime appointmentLocal);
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
    public WhatsAppPilotOptions Pilot { get; set; } = new();
    public WhatsAppOutboxOptions Outbox { get; set; } = new();
}

public sealed class WhatsAppPilotOptions
{
    public bool Enabled { get; set; }
    public DateTime? ActivatedAtUtc { get; set; }
    public WhatsAppPilotEntry[] Allowlist { get; set; } = [];
}

public sealed class WhatsAppPilotEntry
{
    public Guid ApplicationUserId { get; set; }
    public Guid PatientId { get; set; }
    public string PhoneNumber { get; set; } = "";
    public bool OwnershipVerified { get; set; }
    public bool ConsentGranted { get; set; }
    public Guid? PhoneRevision { get; set; }
}

public sealed class WhatsAppOutboxOptions
{
    public bool Enabled { get; set; } = true;
    public int PollingIntervalSeconds { get; set; } = 15;
    public int BatchSize { get; set; } = 10;
    public int ClaimLeaseSeconds { get; set; } = 120;
    public int MaxAttempts { get; set; } = 5;
    public int InitialRetryDelaySeconds { get; set; } = 60;
    public int MaxRetryDelaySeconds { get; set; } = 3600;
}
