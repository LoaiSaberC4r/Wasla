using System.Globalization;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Common;

namespace Wasla.Infrastructure.WhatsApp;

public static class WhatsAppPhoneNumber
{
    public static string? Normalize(string? input) => input?.TrimStart(' ').StartsWith('+') == true
        ? PhoneNumberPolicy.Normalize(input, region: null)?.E164 : null;

    public static string? Destination(string? input, bool allowLegacyInternational) =>
        PhoneNumberPolicy.Normalize(input)?.E164 ?? (allowLegacyInternational ? Normalize(input) : null);
}

public sealed partial class WhatsAppConfiguration(IOptionsMonitor<WhatsAppOptions> options, ILogger<WhatsAppConfiguration>? logger = null)
{
    private WhatsAppOptions? lastInvalid;
    internal static void Bind(IConfiguration section, WhatsAppOptions options)
    {
        try
        {
            section.Bind(options);
            // The general configuration binder can materialize an explicit UTC timestamp as local time.
            if (options.Pilot is { } pilot)
            {
                pilot.ActivatedAtUtc = Utc(section["Pilot:ActivatedAtUtc"]);
                pilot.ExpandedActivatedAtUtc = Utc(section["Pilot:ExpandedActivatedAtUtc"]);
            }
        }
        catch (InvalidOperationException) { options.Enabled = false; }
    }

    private static DateTime? Utc(string? value) => DateTime.TryParseExact(value,
        ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) ? utc : null;

    public WhatsAppOptions? Active(DateTime now)
    {
        var current = options.CurrentValue;
        if (!current.Enabled || current.Pilot is { Enabled: false } || current.Outbox is { Enabled: false }) return null;
        if (Valid(current, now)) return current;
        if (logger is not null && !ReferenceEquals(Interlocked.Exchange(ref lastInvalid, current), current)) Invalid(logger);
        return null;
    }

    public static bool Valid(WhatsAppOptions options, DateTime now)
    {
        if (options.Outbox is not { } worker || options.Readiness is not { } readiness || options.Privacy is null ||
            options.Pilot is not { Allowlist: { } allowlist } pilot ||
            !string.Equals(options.Provider, "WAHA", StringComparison.OrdinalIgnoreCase) || Endpoint(options) is null ||
            options.ApiKey is not { Length: >= 1 and <= 512 } || options.ApiKey == "REPLACE_WITH_ACTUAL_WAHA_API_KEY" ||
            options.ApiKey.Any(c => c is < '!' or > '~') ||
            options.Session is not { Length: >= 1 and <= 64 } ||
            options.Session.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            options.TimeoutSeconds is < 1 or > 60 ||
            readiness.TimeoutSeconds is < 1 or > 60 || readiness.MaxDeferrals is < 1 or > 100 ||
            readiness.InitialRetryDelaySeconds is < 1 or > 3600 || readiness.MaxRetryDelaySeconds < readiness.InitialRetryDelaySeconds ||
            readiness.MaxRetryDelaySeconds > 86400 || worker.ClaimLeaseSeconds < readiness.TimeoutSeconds + 15 ||
            worker.PollingIntervalSeconds is < 1 or > 3600 || worker.BatchSize is < 1 or > 100 ||
            worker.ClaimLeaseSeconds is < 30 or > 3600 || worker.ClaimLeaseSeconds < options.TimeoutSeconds + 15 ||
            worker.MaxAttempts is < 1 or > 20 || worker.InitialRetryDelaySeconds is < 1 or > 3600 ||
            worker.MaxRetryDelaySeconds < worker.InitialRetryDelaySeconds || worker.MaxRetryDelaySeconds > 86400 ||
            pilot.ActivatedAtUtc is not { Kind: DateTimeKind.Utc } activated || activated <= DateTime.UnixEpoch || activated > now)
            return false;

        var users = new HashSet<Guid>();
        var patients = new HashSet<Guid>();
        var doctors = new HashSet<Guid>();
        var receptions = new HashSet<Guid>();
        var phones = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in allowlist)
        {
            if (entry is null) return false;
            var phone = WhatsAppPhoneNumber.Destination(entry.PhoneNumber, allowLegacyInternational: entry.PatientId != Guid.Empty);
            Guid[] identities = [entry.PatientId, entry.DoctorId, entry.ReceptionId];
            if (entry.ApplicationUserId == Guid.Empty || identities.Count(id => id != Guid.Empty) != 1 || entry.PhoneRevision == Guid.Empty ||
                phone is null || !users.Add(entry.ApplicationUserId) || !phones.Add(phone) ||
                entry.PatientId != Guid.Empty && !patients.Add(entry.PatientId) ||
                entry.DoctorId != Guid.Empty && !doctors.Add(entry.DoctorId) ||
                entry.ReceptionId != Guid.Empty && !receptions.Add(entry.ReceptionId))
                return false;
        }
        return true;
    }

    internal static Uri? Endpoint(WhatsAppOptions options) =>
        Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 ? new Uri(uri, "/api/sendText") : null;

    public static bool SupportsAuthenticationTransport(WhatsAppOptions options) =>
        string.Equals(options.Provider, "WAHA", StringComparison.OrdinalIgnoreCase) && Endpoint(options) is not null &&
        options.ApiKey is { Length: >= 1 and <= 512 } && options.ApiKey != "REPLACE_WITH_ACTUAL_WAHA_API_KEY" &&
        options.ApiKey.All(c => c is >= '!' and <= '~') && options.Session is { Length: >= 1 and <= 64 } &&
        options.Session.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_') && options.TimeoutSeconds is >= 1 and <= 60 &&
        options.Readiness is { TimeoutSeconds: >= 1 and <= 60 };

    [LoggerMessage(EventId = 4714, Level = LogLevel.Warning, Message = "WhatsApp configuration is invalid or outside its activation window. Delivery is disabled.")]
    private static partial void Invalid(ILogger logger);
}
