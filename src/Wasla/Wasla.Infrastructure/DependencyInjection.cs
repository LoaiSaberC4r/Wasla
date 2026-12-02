using BuildingBlock.Infrastructure.Bootstrap;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Notifications;
using Wasla.Application.Media;
using Wasla.Application.Security;
using Wasla.Domain.Common;
using Wasla.Infrastructure.Email;
using Wasla.Infrastructure.Media;
using Wasla.Infrastructure.Security;
using Wasla.Infrastructure.WhatsApp;

namespace Wasla.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddWaslaInfrastructure(
        this IServiceCollection services,
        IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddBuildingBlockCaching();
        services.AddBuildingBlockMailKitEmail(configuration);
        services.AddBuildingBlockPasswordHashing(configuration);
        services.AddBuildingBlockTokenReader(configuration);
        services.AddBuildingBlockMedia(configuration);
        services.AddBuildingBlockFileSystemMediaStorage();

        services.AddOptions<JwtOptions>()
            .Bind(configuration.GetSection(JwtOptions.SectionName))
            .Validate(options =>
                !string.IsNullOrWhiteSpace(options.Issuer) &&
                !string.IsNullOrWhiteSpace(options.Audience) &&
                options.SigningKey.Length >= 32 &&
                options.ExpirationMinutes is > 0 and <= 1440,
                "JWT options are invalid.")
            .ValidateOnStart();
        services.AddOptions<PasswordResetOptions>()
            .Bind(configuration.GetSection(PasswordResetOptions.SectionName))
            .Validate(options =>
                options.OtpLength is >= 4 and <= 9 &&
                options.OtpExpirationMinutes is > 0 and <= 60 &&
                options.MaximumVerificationAttempts is > 0 and <= 20 &&
                options.ResendCooldownSeconds is >= 0 and <= 3600 &&
                options.ResetTokenExpirationMinutes is > 0 and <= 120 &&
                options.HmacSecret.Length >= 32,
                "Password reset options are invalid.")
            .ValidateOnStart();
        services.AddWaslaEmailRendering(configuration);
        var phoneSettings = configuration.GetSection("PhoneNumbers");
        services.AddOptions<PhoneNumberOptions>().Configure(o =>
            {
                o.DefaultRegion = phoneSettings[nameof(o.DefaultRegion)] ?? PhoneNumberPolicy.DefaultRegion;
                o.SupportedRegions = phoneSettings.GetSection(nameof(o.SupportedRegions)).Get<string[]>() ?? [PhoneNumberPolicy.DefaultRegion];
            })
            .Validate(o => o.DefaultRegion == PhoneNumberPolicy.DefaultRegion && o.SupportedRegions is [PhoneNumberPolicy.DefaultRegion],
                "This release supports Egyptian phone registration only.")
            .ValidateOnStart();
        var whatsApp = configuration.GetSection(WhatsAppOptions.SectionName);
        services.AddOptions<WhatsAppOptions>().Configure(options => WhatsAppConfiguration.Bind(whatsApp, options));
        services.AddSingleton<IOptionsChangeTokenSource<WhatsAppOptions>>(
            new ConfigurationChangeTokenSource<WhatsAppOptions>(Options.DefaultName, whatsApp));
        services.AddSingleton<WhatsAppConfiguration>();
        services.AddSingleton<IWhatsAppTemplateRenderer, WhatsAppTemplateRenderer>();
        services.AddHttpClient<IWhatsAppSender, WahaWhatsAppSender>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();
        services.AddHttpClient<IWhatsAppReadinessProbe, WahaWhatsAppSender>()
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .RemoveAllLoggers();

        services.AddSingleton<IAccessTokenService, JwtAccessTokenService>();
        services.AddSingleton<IPasswordResetProtector, PasswordResetProtector>();
        services.AddSingleton<IPrivateMediaReader, PrivateMediaReader>();

        return services;
    }
}

internal sealed class PhoneNumberOptions
{
    public string DefaultRegion { get; set; } = PhoneNumberPolicy.DefaultRegion;
    public string[] SupportedRegions { get; set; } = [PhoneNumberPolicy.DefaultRegion];
}
