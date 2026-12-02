using System.Net;
using System.Reflection;
using System.Text.Json;
using BuildingBlock.Application.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Wasla.Application.Email;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Common;
using Wasla.Domain.Security;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Tests.Unit;

public sealed class WhatsAppFullIntegrationTests
{
    [Theory]
    [InlineData("01012345678", "01012345678", "+201012345678")]
    [InlineData("+201012345678", "01012345678", "+201012345678")]
    [InlineData("00201012345678", "01012345678", "+201012345678")]
    [InlineData("(010) 1234-5678", "01012345678", "+201012345678")]
    [InlineData("01112345678", "01112345678", "+201112345678")]
    [InlineData("01212345678", "01212345678", "+201212345678")]
    [InlineData("01512345678", "01512345678", "+201512345678")]
    public void Normalizes_approved_Egyptian_mobile_representations(string input, string national, string e164)
    {
        Assert.Equal(new NormalizedPhone(national, e164), PhoneNumberPolicy.Normalize(input));
        Assert.True(PhoneNumberPolicy.Equivalent(input, e164));
        Assert.Equal(e164, WhatsAppPhoneNumber.Destination(input, allowLegacyInternational: false));
    }

    [Theory]
    [InlineData("0101234567")]
    [InlineData("010123456789")]
    [InlineData("01412345678")]
    [InlineData("1012345678")]
    [InlineData("+2001012345678")]
    [InlineData("+12025550100")]
    [InlineData("01012345678 ext 3")]
    [InlineData("201012345678@c.us")]
    [InlineData("(010 12345678")]
    [InlineData("0223456789")]
    public void Rejects_non_mobile_unsupported_and_ambiguous_input(string input) => Assert.Null(PhoneNumberPolicy.Normalize(input));

    [Fact]
    public void Keeps_landlines_where_allowed_and_preserves_revision_across_formatting_only_updates()
    {
        Assert.NotNull(PhoneNumberPolicy.Normalize("0223456789", allowLandline: true));
        Assert.Null(PhoneNumberPolicy.Normalize("01012345678", region: null));
        var user = ApplicationUser.Create(Guid.NewGuid(), "synthetic", "synthetic@example.test", "+201012345678", "synthetic-hash",
            UserType.Reception, true, DateTime.UnixEpoch).Value;
        Assert.Equal("01012345678", user.PhoneNumber);
        var original = user.PhoneRevision;
        Assert.True(user.UpdateContact(user.Email, "00201012345678").IsSuccess);
        Assert.Equal(original, user.PhoneRevision);
        Assert.True(user.UpdateContact(user.Email, "01112345678").IsSuccess);
        var changed = user.PhoneRevision;
        Assert.NotEqual(original, changed);
        Assert.True(user.UpdateContact(user.Email, "010 1234 5678").IsSuccess);
        Assert.NotEqual(original, user.PhoneRevision);
        Assert.NotEqual(changed, user.PhoneRevision);
        Assert.True(user.UpdateContact(user.Email, "+12025550100").IsFailure);
        Assert.Equal("01012345678", user.PhoneNumber);
    }

    [Fact]
    public void Covers_the_entire_email_catalog_with_safe_typed_Arabic_and_English_rendering()
    {
        var emailKeys = typeof(EmailTemplateKeys).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => (string)field.GetRawConstantValue()!).Order(StringComparer.Ordinal);
        Assert.Equal(emailKeys, WhatsAppTemplateCatalog.Entries.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(3, WhatsAppTemplateCatalog.Entries.Count(entry => entry.Value == WhatsAppTemplatePolicy.Restricted));
        Assert.Single(WhatsAppTemplateCatalog.Entries, entry => entry.Value == WhatsAppTemplatePolicy.ClinicalGate);
        var renderer = new WhatsAppTemplateRenderer();
        foreach (var (code, policy) in WhatsAppTemplateCatalog.Entries)
        {
            WhatsAppTemplateData data = code.Split('.')[0] switch
            {
                "Reservation" => new WhatsAppReservationData("WSL-R-ABC234", DateTime.UnixEpoch),
                "Subscription" => new WhatsAppSubscriptionData("TEST", "اختبار", "Test", DateTime.UnixEpoch),
                _ => new WhatsAppGenericData()
            };
            if (policy == WhatsAppTemplatePolicy.Restricted)
            {
                Assert.Throws<ArgumentException>(() => renderer.Render(code, 1, "en", data));
                continue;
            }
            var english = renderer.Render(code, 1, "en", data);
            var arabic = renderer.Render(code, 1, "ar", data);
            Assert.StartsWith("Wasla\n", english, StringComparison.Ordinal);
            Assert.StartsWith("وصلة\n", arabic, StringComparison.Ordinal);
            Assert.Equal(arabic, renderer.Render(code, 1, "und", data));
            Assert.DoesNotContain("https://", english, StringComparison.Ordinal);
            Assert.True(english.Length <= 500 && arabic.Length <= 500);
            Assert.Throws<ArgumentException>(() => renderer.Render(code, 2, "en", data));
        }
    }

    [Theory]
    [InlineData(200, """{"name":"default","status":"WORKING"}""", WhatsAppReadinessState.Working)]
    [InlineData(200, """{"name":"default","status":"STARTING"}""", WhatsAppReadinessState.Starting)]
    [InlineData(200, """{"name":"default","status":"STOPPED"}""", WhatsAppReadinessState.Stopped)]
    [InlineData(200, """{"name":"default","status":"FAILED"}""", WhatsAppReadinessState.Failed)]
    [InlineData(200, """{"name":"default","status":"SCAN_QR_CODE"}""", WhatsAppReadinessState.ScanQr)]
    [InlineData(200, """{"name":"other","status":"WORKING"}""", WhatsAppReadinessState.Unexpected)]
    [InlineData(200, """{"status":"WORKING"}""", WhatsAppReadinessState.Unexpected)]
    [InlineData(200, "unexpected", WhatsAppReadinessState.Unexpected)]
    [InlineData(401, "PRIVATE_RESPONSE", WhatsAppReadinessState.AuthenticationFailed)]
    [InlineData(503, "PRIVATE_RESPONSE", WhatsAppReadinessState.Unavailable)]
    public async Task Matches_the_WAHA_readiness_contract(int status, string body, WhatsAppReadinessState expected)
    {
        using var client = new HttpClient(new MockReadiness((HttpStatusCode)status, body));
        var provider = new WahaWhatsAppSender(client);
        var result = await provider.CheckAsync(new() { BaseUrl = "https://waha.example.test", ApiKey = "test", Session = "default" },
            TestContext.Current.CancellationToken);
        Assert.Equal(new WhatsAppReadiness(expected, status), result);
    }

    [Fact]
    public async Task WAHA_builds_an_Egyptian_chat_id_and_keeps_the_sanitized_acceptance_id()
    {
        var canonical = WhatsAppPhoneNumber.Destination("01012345678", allowLegacyInternational: false)!;
        using var client = new HttpClient(new Transport(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal("201012345678@c.us", body.RootElement.GetProperty("chatId").GetString());
            return new HttpResponseMessage(HttpStatusCode.Created)
                { Content = new StringContent("""{"id":"true_201012345678@c.us_3EB0A1"}""") };
        }));
        var result = await new WahaWhatsAppSender(client).SendAsync(new(canonical, "Synthetic"),
            new() { BaseUrl = "https://waha.example.test", ApiKey = "test", Session = "default" }, TestContext.Current.CancellationToken);
        Assert.Equal(new WhatsAppSubmission(WhatsAppSubmissionStatus.Accepted, ProviderMessageId: "3EB0A1", HttpStatusCode: 201), result);
    }

    [Fact]
    public async Task Probe_timeout_is_a_readiness_state_with_no_submission()
    {
        using var client = new HttpClient(new Transport(async (request, ct) =>
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var result = await new WahaWhatsAppSender(client).CheckAsync(
            new() { BaseUrl = "https://waha.example.test", ApiKey = "test", Session = "default", Readiness = new() { TimeoutSeconds = 1 } },
            TestContext.Current.CancellationToken);
        Assert.Equal(new WhatsAppReadiness(WhatsAppReadinessState.Timeout), result);
    }

    private sealed class Transport(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handle) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => handle(request, cancellationToken);
    }

    private sealed class MockReadiness(HttpStatusCode status, string body) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("/api/sessions/default", request.RequestUri?.AbsolutePath);
            Assert.Equal("test", Assert.Single(request.Headers.GetValues("X-Api-Key")));
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Startup_dependency_failure_stays_inside_the_WhatsApp_worker()
    {
        var ct = TestContext.Current.CancellationToken;
        var broken = new BrokenOptions();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<IOptionsMonitor<WhatsAppOptions>>(broken);
        builder.Services.AddSingleton<WhatsAppConfiguration>();
        builder.Services.AddSingleton<IDateTimeProvider, RegistrationClock>();
        builder.Services.AddHostedService<WhatsAppOutboxBackgroundService>();
        using var host = builder.Build();
        await host.StartAsync(ct);
        await broken.Evaluated.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
        var lifetime = host.Services.GetRequiredService<IHostApplicationLifetime>();
        var worker = Assert.IsType<WhatsAppOutboxBackgroundService>(Assert.Single(host.Services.GetServices<IHostedService>()));
        Assert.False(lifetime.ApplicationStopping.IsCancellationRequested);
        Assert.False(worker.ExecuteTask!.IsCompleted);
        await host.StopAsync(ct);
    }

    private sealed class BrokenOptions : IOptionsMonitor<WhatsAppOptions>
    {
        public TaskCompletionSource Evaluated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public WhatsAppOptions CurrentValue => Get(null);
        public WhatsAppOptions Get(string? name)
        {
            Evaluated.TrySetResult();
            throw new FileNotFoundException("Synthetic missing provider dependency.");
        }
        public IDisposable? OnChange(Action<WhatsAppOptions, string?> listener) => null;
    }
}
