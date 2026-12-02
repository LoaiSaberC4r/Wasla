using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wasla.Application.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Email;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

namespace Wasla.Tests.Integration;

internal static class AuthenticationDeliveryTestMailbox
{
    internal static string Text(IServiceProvider services, AuthenticationDeliveryMessage message)
    {
        Assert.NotNull(message.ProtectedPayload);
        var protection = services.GetRequiredService<IDataProtectionProvider>();
        var plain = AuthenticationOutbox.PayloadProtector(protection, message).Unprotect(message.ProtectedPayload);
        return JsonSerializer.Deserialize<EmailNotificationContent>(plain)!.TextBody!;
    }

    internal static async Task<string> TextAsync(IServiceProvider services, Guid requestId, CancellationToken ct)
    {
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<WaslaDbContext>();
        return Text(services, await db.AuthenticationDeliveries.SingleAsync(m => m.SourceId == requestId, ct));
    }
}
