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
            if (options.Activation is { } activation)
                activation.ActivatedAtUtc = Utc(section["Activation:ActivatedAtUtc"]);
        }
        catch (InvalidOperationException) { options.Enabled = false; }
    }

    private static DateTime? Utc(string? value) => DateTime.TryParseExact(value,
        ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
        DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) ? utc : null;

    public WhatsAppOptions? Active(DateTime now)
    {
        var current = options.CurrentValue;
        if (!current.Enabled || current.Outbox is { Enabled: false }) return null;
        if (Valid(current, now)) return current;
        if (logger is not null && !ReferenceEquals(Interlocked.Exchange(ref lastInvalid, current), current)) Invalid(logger);
        return null;
    }

    public static bool Valid(WhatsAppOptions options, DateTime now)
    {
        return SupportsAuthenticationTransport(options) &&
            options.Outbox is { } worker && options.Readiness is { } readiness && options.Privacy is not null &&
            options.Activation?.ActivatedAtUtc is { Kind: DateTimeKind.Utc } activated &&
            activated > DateTime.UnixEpoch && activated <= now &&
            readiness.MaxDeferrals is >= 1 and <= 100 && readiness.InitialRetryDelaySeconds is >= 1 and <= 3600 &&
            readiness.MaxRetryDelaySeconds >= readiness.InitialRetryDelaySeconds && readiness.MaxRetryDelaySeconds <= 86400 &&
            worker.PollingIntervalSeconds is >= 1 and <= 3600 && worker.BatchSize is >= 1 and <= 100 &&
            worker.MaximumConcurrentDeliveries is >= 1 and <= 4 &&
            worker.ClaimLeaseSeconds is >= 30 and <= 3600 && worker.ClaimLeaseSeconds >= readiness.TimeoutSeconds + 15 &&
            worker.ClaimLeaseSeconds >= options.TimeoutSeconds + 15 &&
            worker.MaxAttempts is >= 1 and <= 20 && worker.InitialRetryDelaySeconds is >= 1 and <= 3600 &&
            worker.MaxRetryDelaySeconds >= worker.InitialRetryDelaySeconds && worker.MaxRetryDelaySeconds <= 86400;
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
