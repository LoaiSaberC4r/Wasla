using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Wasla.Application.Features.Notifications;

namespace Wasla.Infrastructure.WhatsApp;

public sealed class WahaWhatsAppSender(HttpClient client) : IWhatsAppSender
{
    public async Task<WhatsAppSubmission> SendAsync(WhatsAppMessage message, WhatsAppOptions options, CancellationToken cancellationToken)
    {
        var endpoint = WhatsAppConfiguration.Endpoint(options);
        if (endpoint is null) return new(WhatsAppSubmissionStatus.Suppressed, "WhatsApp.ConfigurationInvalid");
        var phone = WhatsAppPhoneNumber.Normalize(message.PhoneNumber);
        if (phone is null || phone != message.PhoneNumber) return new(WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.InvalidRecipient");

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new { session = options.Session, chatId = phone[1..] + "@c.us", text = message.Text })
        };
        request.Headers.Add("X-Api-Key", options.ApiKey);
        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            return response.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new(WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.AuthenticationFailed"),
                HttpStatusCode.TooManyRequests => new(WhatsAppSubmissionStatus.TransientRejection, "WhatsApp.RateLimited"),
                HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or
                    HttpStatusCode.RequestEntityTooLarge or HttpStatusCode.UnsupportedMediaType =>
                    new(WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.Rejected"),
                HttpStatusCode.UnprocessableEntity => await UnprocessableAsync(response, options.Session, timeout.Token),
                _ when response.IsSuccessStatusCode => await AcceptanceAsync(response, timeout.Token),
                _ => new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.ProviderOutcomeUnknown")
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        { return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.Timeout"); }
        catch (HttpRequestException)
        { return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.TransportOutcomeUnknown"); }
        catch (IOException)
        { return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.TransportOutcomeUnknown"); }
        catch (JsonException)
        { return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.InvalidProviderResponse"); }
    }

    private static async Task<WhatsAppSubmission> AcceptanceAsync(HttpResponseMessage response, CancellationToken ct)
    {
        var body = await ReadAsync(response, ct);
        using (body)
        {
            if (body.RootElement.ValueKind == JsonValueKind.Object && StringProperty(body.RootElement, "id") is { } id)
            {
                // GOWS serializes its message ID with a routing prefix which can contain a phone number.
                var parts = id.Split('_', 3);
                var messageId = parts.Length == 3 && parts[0] == "true" && parts[1].Contains('@') ? parts[2] : id;
                if (messageId.Length is > 0 and <= 128 && messageId.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
                    return new(WhatsAppSubmissionStatus.Accepted, ProviderMessageId: messageId);
            }
        }
        return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.InvalidProviderResponse");
    }

    private static async Task<WhatsAppSubmission> UnprocessableAsync(HttpResponseMessage response, string session, CancellationToken ct)
    {
        using var body = await ReadAsync(response, ct);
        var value = body.RootElement;
        // WAHA checks session readiness before invoking the engine. Retry this specific rejection only.
        if (value.ValueKind == JsonValueKind.Object && StringProperty(value, "session") == session)
        {
            if (StringProperty(value, "error") == "Session status is not as expected. Try again later or restart the session" &&
                value.TryGetProperty("expected", out var expected) && expected.ValueKind == JsonValueKind.Array &&
                expected.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == "WORKING"))
                return new(WhatsAppSubmissionStatus.TransientRejection, "WhatsApp.SessionUnavailable");
            if (StringProperty(value, "error") == $"Session \"{session}\" does not exist")
                return new(WhatsAppSubmissionStatus.PermanentRejection, "WhatsApp.SessionNotFound");
        }
        return new(WhatsAppSubmissionStatus.Unknown, "WhatsApp.ProviderOutcomeUnknown");
    }

    private static async Task<JsonDocument> ReadAsync(HttpResponseMessage response, CancellationToken ct)
    {
        await response.Content.LoadIntoBufferAsync(64 * 1024, ct);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await JsonDocument.ParseAsync(stream, cancellationToken: ct);
    }

    private static string? StringProperty(JsonElement value, string name) =>
        value.TryGetProperty(name, out var property) && property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
