using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using PhoneNumbers;
using Wasla.Application.Features.Notifications;

namespace Wasla.Infrastructure.WhatsApp;

public static class WhatsAppPhoneNumber
{
    private static readonly Regex International = new(@"\A\+[1-9][0-9]*(?:[ .-][0-9]+| ?\([0-9]+\)[0-9]*)*\z", RegexOptions.NonBacktracking);
    private static readonly PhoneNumberUtil PhoneNumbers = PhoneNumberUtil.GetInstance();

    public static string? Normalize(string? input)
    {
        var value = input?.Trim(' ');
        if (value is null || value.Length is < 5 or > 40 || !International.IsMatch(value)) return null;
        var canonical = "+" + string.Concat(value.Where(char.IsAsciiDigit));
        if (canonical.Length > 16) return null;
        try
        {
            var number = PhoneNumbers.Parse(canonical, null);
            return PhoneNumbers.IsValidNumber(number) && PhoneNumbers.Format(number, PhoneNumberFormat.E164) == canonical
                ? canonical : null;
        }
        catch (NumberParseException) { return null; }
    }
}

public sealed class WhatsAppConfiguration(IOptionsMonitor<WhatsAppOptions> options)
{
    internal static void Bind(IConfiguration section, WhatsAppOptions options)
    {
        try
        {
            section.Bind(options);
            // The general configuration binder can materialize an explicit UTC timestamp as local time.
            var value = section["Pilot:ActivatedAtUtc"];
            if (options.Pilot is { } pilot)
                pilot.ActivatedAtUtc = DateTime.TryParseExact(value,
                    ["yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"], CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc) ? utc : null;
        }
        catch (InvalidOperationException) { options.Enabled = false; }
    }

    public WhatsAppOptions? Active(DateTime now)
    {
        var current = options.CurrentValue;
        return current.Enabled && current.Pilot is { Enabled: true } && current.Outbox is { Enabled: true } &&
            Valid(current, now) ? current : null;
    }

    public static bool Valid(WhatsAppOptions options, DateTime now)
    {
        if (options.Outbox is not { } worker || options.Pilot is not { Allowlist: { } allowlist } pilot ||
            !string.Equals(options.Provider, "WAHA", StringComparison.OrdinalIgnoreCase) || Endpoint(options) is null ||
            options.ApiKey is not { Length: >= 1 and <= 512 } || options.ApiKey == "REPLACE_WITH_ACTUAL_WAHA_API_KEY" ||
            options.ApiKey.Any(c => c is < '!' or > '~') ||
            options.Session is not { Length: >= 1 and <= 64 } ||
            options.Session.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_')) ||
            options.TimeoutSeconds is < 1 or > 60 ||
            worker.PollingIntervalSeconds is < 1 or > 3600 || worker.BatchSize is < 1 or > 100 ||
            worker.ClaimLeaseSeconds is < 30 or > 3600 || worker.ClaimLeaseSeconds < options.TimeoutSeconds + 15 ||
            worker.MaxAttempts is < 1 or > 20 || worker.InitialRetryDelaySeconds is < 1 or > 3600 ||
            worker.MaxRetryDelaySeconds < worker.InitialRetryDelaySeconds || worker.MaxRetryDelaySeconds > 86400 ||
            pilot.ActivatedAtUtc is not { Kind: DateTimeKind.Utc } activated || activated <= DateTime.UnixEpoch || activated > now)
            return false;

        var users = new HashSet<Guid>();
        var patients = new HashSet<Guid>();
        var phones = new HashSet<string>(StringComparer.Ordinal);
        foreach (var entry in allowlist)
        {
            if (entry is null) return false;
            var phone = WhatsAppPhoneNumber.Normalize(entry.PhoneNumber);
            if (entry.ApplicationUserId == Guid.Empty || entry.PatientId == Guid.Empty || entry.PhoneRevision == Guid.Empty ||
                phone is null || !users.Add(entry.ApplicationUserId) || !patients.Add(entry.PatientId) || !phones.Add(phone))
                return false;
        }
        return true;
    }

    internal static Uri? Endpoint(WhatsAppOptions options) =>
        Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.HostNameType == UriHostNameType.Dns && uri.UserInfo.Length == 0 && uri.AbsolutePath == "/" &&
        uri.Query.Length == 0 && uri.Fragment.Length == 0 ? new Uri(uri, "/api/sendText") : null;
}
