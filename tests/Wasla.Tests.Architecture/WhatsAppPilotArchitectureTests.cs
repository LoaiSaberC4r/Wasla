using System.Reflection;
using Wasla.Api.Controllers;
using Wasla.Application.Features.Notifications;
using Wasla.Domain.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Notifications;
using Wasla.Infrastructure.EntityFrameworkCore.SqlServer.WhatsApp;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Tests.Architecture;

public sealed class WhatsAppPilotArchitectureTests
{
    [Fact]
    public void Provider_and_submission_dependencies_stay_outside_domain_application_dispatch_and_http_routes()
    {
        var domain = typeof(NotificationEvent).Assembly;
        var application = typeof(IWhatsAppSender).Assembly;
        var provider = typeof(WahaWhatsAppSender).Assembly;
        foreach (var assembly in new[] { domain, application })
        {
            Assert.DoesNotContain(assembly.GetReferencedAssemblies(), reference => reference.Name == provider.GetName().Name);
            Assert.DoesNotContain(assembly.GetTypes(), type => type.Name.Contains("Waha", StringComparison.OrdinalIgnoreCase));
        }
        Assert.DoesNotContain(typeof(NotificationDispatchProcessor).GetConstructors().SelectMany(ctor => ctor.GetParameters()),
            parameter => parameter.ParameterType == typeof(IWhatsAppSender));
        Assert.DoesNotContain(application.GetTypes()
            .Where(type => type.Namespace?.StartsWith("Wasla.Application.Features.Reservations", StringComparison.Ordinal) == true)
            .SelectMany(type => type.GetConstructors()).SelectMany(ctor => ctor.GetParameters()),
            parameter => parameter.ParameterType == typeof(IWhatsAppSender));
        Assert.Contains(typeof(WhatsAppOutboxProcessor).GetConstructors().SelectMany(ctor => ctor.GetParameters()),
            parameter => parameter.ParameterType == typeof(IWhatsAppSender));

        var actions = typeof(NotificationsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Concat(typeof(AdminNotificationsController).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly));
        Assert.DoesNotContain(actions, method => method.Name.Contains("Send", StringComparison.OrdinalIgnoreCase) ||
            method.GetParameters().Any(parameter => parameter.ParameterType == typeof(WhatsAppMessage)));
        var fields = typeof(DeliveryResponse).GetProperties().Select(property => property.Name);
        Assert.DoesNotContain(fields, name => name.Contains("Phone", StringComparison.OrdinalIgnoreCase) ||
            name.Contains("Body", StringComparison.OrdinalIgnoreCase) || name.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
    }
}
