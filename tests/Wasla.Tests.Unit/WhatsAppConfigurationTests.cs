using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Tests.Unit;

public sealed class WhatsAppConfigurationTests
{
    [Theory]
    [InlineData("+1 (202) 555-0100", "+12025550100")]
    [InlineData(" +1 416 555 0101 ", "+14165550101")]
    [InlineData("2025550100", null)]
    [InlineData("0012025550100", null)]
    [InlineData("+1 (202 555-0100", null)]
    [InlineData("+44 (0)7700 900123", null)]
    [InlineData("+12025550100@c.us", null)]
    [InlineData("+12025550100 ext 1", null)]
    [InlineData("+999123456789", null)]
    [InlineData("+1234567890123456", null)]
    [InlineData("+1 1111111111", null)]
    public void Normalizes_only_unambiguous_valid_international_phones(string input, string? expected) =>
        Assert.Equal(expected, WhatsAppPhoneNumber.Normalize(input));

    [Theory]
    [InlineData("Reservation.Created", "confirmed", "تم تأكيد")]
    [InlineData("Reservation.Rescheduled", "rescheduled", "تم تغيير")]
    [InlineData("Reservation.Cancelled", "cancelled", "تم إلغاء")]
    [InlineData("Appointment.ReminderDue", "reminder", "نذكّرك")]
    [InlineData("Reservation.RestoredFromNoShow", "restored", "تمت إعادة")]
    public void Renders_localized_operational_templates(string code, string english, string arabic)
    {
        Assert.True(NotificationPolicy.WhatsAppAllowed(code));
        Assert.False(NotificationPolicy.DefaultEnabled(NotificationCategory.AppointmentReminder, NotificationChannel.WhatsApp));
        Assert.False(NotificationPolicy.Editable(NotificationCategory.AppointmentReminder, NotificationChannel.WhatsApp));
        var renderer = new WhatsAppTemplateRenderer();
        var at = new DateTime(2026, 12, 9, 13, 35, 0, DateTimeKind.Unspecified);
        var en = renderer.Render(code, 1, "en", "WSL-R-ABCDEF", at);
        var ar = renderer.Render(code, 1, "fr", "WSL-R-ABCDEF", at);
        Assert.Contains(english, en, StringComparison.Ordinal);
        Assert.Contains(arabic, ar, StringComparison.Ordinal);
        Assert.Contains("WSL-R-ABCDEF", en, StringComparison.Ordinal);
        Assert.Contains("WSL-R-ABCDEF", ar, StringComparison.Ordinal);
        if (code == "Reservation.Cancelled")
        {
            Assert.DoesNotContain("01:35", en, StringComparison.Ordinal);
            Assert.DoesNotContain("01:35", ar, StringComparison.Ordinal);
        }
        else
        {
            Assert.Contains("9 Dec 2026, 01:35 PM", en, StringComparison.Ordinal);
            Assert.Contains("01:35 مساءً", ar, StringComparison.Ordinal);
        }
        Assert.DoesNotContain("PRIVATE", renderer.Render(code, 1, "en", "PRIVATE\nCOMMENT", at), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Reservation.Expired")]
    [InlineData("Doctor.NewBooking")]
    [InlineData("Prescription.Voided")]
    public void Rejects_unsupported_events_and_template_versions(string code)
    {
        var renderer = new WhatsAppTemplateRenderer();
        Assert.False(NotificationPolicy.WhatsAppAllowed(code));
        Assert.Throws<ArgumentException>(() => renderer.Render(code, 1, "en", "WSL-R-ABCDEF", DateTime.UnixEpoch));
        Assert.Throws<ArgumentException>(() => renderer.Render("Reservation.Created", 2, "en", "WSL-R-ABCDEF", DateTime.UnixEpoch));
    }

    [Fact]
    public void Binds_the_checked_in_appsettings_and_safe_reloads()
    {
        var config = new ConfigurationBuilder().AddJsonFile(AppSettingsPath()).Build();
        using var provider = new ServiceCollection().AddWaslaInfrastructure(config).BuildServiceProvider();
        var monitor = provider.GetRequiredService<IOptionsMonitor<WhatsAppOptions>>();
        var gate = provider.GetRequiredService<WhatsAppConfiguration>();
        var current = monitor.CurrentValue;
        Assert.True(current.Enabled);
        var activatedAtUtc = Assert.IsType<DateTime>(current.Activation.ActivatedAtUtc);
        Assert.Equal(DateTimeKind.Utc, activatedAtUtc.Kind);
        Assert.Equal("WAHA", monitor.CurrentValue.Provider);
        Assert.Equal("https://waha-wasla-waha.staxa.app", monitor.CurrentValue.BaseUrl);
        Assert.True(string.Equals(config["WhatsApp:ApiKey"], monitor.CurrentValue.ApiKey, StringComparison.Ordinal),
            "The configured WAHA credential must bind.");
        Assert.True(WhatsAppConfiguration.SupportsAuthenticationTransport(monitor.CurrentValue),
            "Checked-in transport settings must support the enabled authentication channel.");
        Assert.Equal("default", monitor.CurrentValue.Session);
        Assert.Equal(20, monitor.CurrentValue.TimeoutSeconds);
        Assert.Equal(120, monitor.CurrentValue.Outbox.ClaimLeaseSeconds);
        Assert.Null(gate.Active(activatedAtUtc.AddTicks(-1)));
        Assert.Same(current, gate.Active(activatedAtUtc));
        Assert.Same(current, gate.Active(activatedAtUtc.AddTicks(1)));

        var reloadTime = new DateTime(2026, 12, 2, 0, 0, 0, DateTimeKind.Utc);
        var overrides = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["WhatsApp:Enabled"] = "true", ["WhatsApp:Provider"] = "WAHA",
            ["WhatsApp:ApiKey"] = "synthetic-test-key", ["WhatsApp:BaseUrl"] = "https://waha.example.test",
            ["WhatsApp:Session"] = "default", ["WhatsApp:Activation:ActivatedAtUtc"] = "2026-12-01T00:00:00Z"
        }).Build();
        using var reloadable = new ServiceCollection().AddWaslaInfrastructure(overrides).BuildServiceProvider();
        var reloadableGate = reloadable.GetRequiredService<WhatsAppConfiguration>();
        var initial = Assert.IsType<WhatsAppOptions>(reloadableGate.Active(reloadTime));
        Assert.Equal(DateTimeKind.Utc, initial.Activation.ActivatedAtUtc!.Value.Kind);
        overrides["WhatsApp:Outbox:BatchSize"] = "malformed";
        overrides.Reload();
        Assert.Null(reloadableGate.Active(reloadTime));
        overrides["WhatsApp:Outbox:BatchSize"] = "10";
        overrides.Reload();
        Assert.NotNull(reloadableGate.Active(reloadTime));
        overrides["WhatsApp:Activation:ActivatedAtUtc"] = "2026-12-01T00:00:00";
        overrides.Reload();
        Assert.Null(reloadableGate.Active(reloadTime));
        var reloaded = reloadable.GetRequiredService<IOptionsMonitor<WhatsAppOptions>>().CurrentValue;
        Assert.True(WhatsAppConfiguration.SupportsAuthenticationTransport(reloaded));
    }

    [Fact]
    public void Rejects_missing_future_or_non_UTC_activation_and_invalid_transport_options()
    {
        var options = ValidOptions();
        var now = options.Activation.ActivatedAtUtc!.Value;
        Assert.True(WhatsAppConfiguration.Valid(options, now));
        options.Activation.ActivatedAtUtc = null;
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options.Activation.ActivatedAtUtc = DateTime.SpecifyKind(now, DateTimeKind.Unspecified);
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options.Activation.ActivatedAtUtc = now;
        Assert.False(WhatsAppConfiguration.Valid(options, now.AddSeconds(-1)));
        options.Provider = "Other";
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options.Provider = "WAHA";
        options.BaseUrl = "http://waha.example.test";
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options.BaseUrl = "https://user:pass@waha.example.test";
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options.BaseUrl = "https://waha.example.test";
        options.Outbox.ClaimLeaseSeconds = options.TimeoutSeconds;
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options = ValidOptions();
        options.ApiKey = null!;
        Assert.False(WhatsAppConfiguration.Valid(options, now));
        options = ValidOptions();
        options.Activation = null!;
        Assert.False(WhatsAppConfiguration.Valid(options, now));
    }

    [Theory]
    [InlineData(201, """{"id":"true_12025550100@c.us_3EB0A1","_data":null}""", WhatsAppSubmissionStatus.Accepted, null)]
    [InlineData(200, """{"ack":3}""", WhatsAppSubmissionStatus.Unknown, "WhatsApp.InvalidProviderResponse")]
    [InlineData(200, """[]""", WhatsAppSubmissionStatus.Unknown, "WhatsApp.InvalidProviderResponse")]
    [InlineData(400, """{"message":"PRIVATE"}""", WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.Rejected")]
    [InlineData(401, "", WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.AuthenticationFailed")]
    [InlineData(429, "", WhatsAppSubmissionStatus.TransientRejection, "WhatsApp.RateLimited")]
    [InlineData(422, """{"session":"default","error":"Session status is not as expected. Try again later or restart the session","status":"STOPPED","expected":["WORKING"]}""", WhatsAppSubmissionStatus.TransientRejection, "WhatsApp.SessionUnavailable")]
    [InlineData(422, """{"session":"default","error":"Session \"default\" does not exist"}""", WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.SessionNotFound")]
    [InlineData(422, """{"session":"default","error":"PRIVATE"}""", WhatsAppSubmissionStatus.Unknown, "WhatsApp.ProviderOutcomeUnknown")]
    [InlineData(503, "", WhatsAppSubmissionStatus.Unknown, "WhatsApp.ProviderOutcomeUnknown")]
    public async Task Classifies_responses_using_a_mock_transport(int status, string body, WhatsAppSubmissionStatus expected, string? code)
    {
        using var client = new HttpClient(new Transport(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://waha.example.test/api/sendText", request.RequestUri!.AbsoluteUri);
            Assert.Equal("synthetic-test-key", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("12025550100@c.us", json.RootElement.GetProperty("chatId").GetString());
            Assert.Equal("default", json.RootElement.GetProperty("session").GetString());
            Assert.Equal("Synthetic message", json.RootElement.GetProperty("text").GetString());
            return new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        }));
        var result = await new WahaWhatsAppSender(client).SendAsync(new("+12025550100", "Synthetic message"), ValidOptions(), TestContext.Current.CancellationToken);
        Assert.Equal(expected, result.Status);
        Assert.Equal(code, result.FailureCode);
        Assert.Equal(expected == WhatsAppSubmissionStatus.Accepted ? "3EB0A1" : null, result.ProviderMessageId);
    }

    [Fact]
    public async Task Timeout_is_ambiguous_and_does_not_retry_the_post()
    {
        var calls = 0;
        using var client = new HttpClient(new Transport(async (_, ct) =>
        {
            calls++;
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            throw new InvalidOperationException();
        }));
        var options = ValidOptions();
        options.TimeoutSeconds = 1;
        var result = await new WahaWhatsAppSender(client).SendAsync(new("+12025550100", "Synthetic message"), options, TestContext.Current.CancellationToken);
        Assert.Equal(new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.Timeout"), result);
        Assert.Equal(1, calls);
    }

    private static WhatsAppOptions ValidOptions() => new()
    {
        Enabled = true, Provider = "WAHA", BaseUrl = "https://waha.example.test", ApiKey = "synthetic-test-key", Session = "default",
        Activation = new() { ActivatedAtUtc = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc) }
    };

    private static string AppSettingsPath()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root!.FullName, "Wasla.sln"))) root = root.Parent;
        return Path.Combine(root.FullName, "src", "Wasla", "Wasla.Api", "appsettings.json");
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => respond(request, cancellationToken);
    }
}
