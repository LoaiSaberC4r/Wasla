using BuildingBlock.Application.Abstraction.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using Wasla.Application.Features.Subscriptions;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.Security;

namespace Wasla.Api.Security;

[AttributeUsage(AttributeTargets.Method)]
public sealed class OperatingFinanceContinuityAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = true, Inherited = true)]
public sealed class PermissionAttribute : AuthorizeAttribute
{
    public const string PolicyPrefix = "Permission:";

    public PermissionAttribute(string permission)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(permission);
        Policy = PolicyPrefix + permission;
    }
}

public sealed record PermissionRequirement(string Permission) : IAuthorizationRequirement;

internal sealed class PermissionPolicyProvider(IOptions<AuthorizationOptions> options)
    : DefaultAuthorizationPolicyProvider(options)
{
    public override async Task<AuthorizationPolicy?> GetPolicyAsync(string policyName)
    {
        if (!policyName.StartsWith(PermissionAttribute.PolicyPrefix, StringComparison.Ordinal))
        {
            return await base.GetPolicyAsync(policyName);
        }

        var permission = policyName[PermissionAttribute.PolicyPrefix.Length..];
        return new AuthorizationPolicyBuilder()
            .RequireAuthenticatedUser()
            .AddRequirements(new PermissionRequirement(permission))
            .Build();
    }
}

internal sealed class PermissionAuthorizationHandler(
    ICurrentUser currentUser,
    IRequestAccessSnapshot accessSnapshots,
    ISubscriptionPermissionGuard subscriptionGuard,
    Wasla.Application.Features.Notifications.INotificationAuthorizationAudit notificationAudit)
    : IAuthorizationHandler
{
    public async Task HandleAsync(AuthorizationHandlerContext context)
    {
        var requirements = context.Requirements.OfType<PermissionRequirement>().ToArray();
        if (requirements.Length == 0 || !currentUser.IsAuthenticated || currentUser.UserId is not { } userId)
        {
            return;
        }

        var requestAborted = context.Resource switch
        {
            HttpContext http => http.RequestAborted,
            Microsoft.AspNetCore.Mvc.Filters.AuthorizationFilterContext filter => filter.HttpContext.RequestAborted,
            _ => CancellationToken.None
        };
        requestAborted.ThrowIfCancellationRequested();
        var snapshot = await accessSnapshots.ReadAsync(userId, requestAborted);
        if (snapshot is null || !snapshot.User.IsActive || snapshot.User.IsFirstLogin)
        {
            if (requirements.Any(requirement => requirement.Permission == PermissionNames.NotificationsDeliveriesRetry))
                await notificationAudit.RetryDeniedAsync(userId, CancellationToken.None);
            return;
        }

        IEnumerable<string> effective = snapshot.Permissions;
        if (snapshot.User.UserType == UserType.Doctor &&
            snapshot.DoctorStatus == DoctorApprovalStatus.Pending)
        {
            effective = effective.Where(PermissionNames.PendingDoctorOnboarding.Contains);
        }
        else if (snapshot.User.UserType == UserType.Doctor &&
                 snapshot.DoctorStatus != DoctorApprovalStatus.Approved)
        {
            effective = effective.Where(permission => string.Equals(permission, PermissionNames.DoctorOnboardingViewOwn, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(permission, Wasla.Domain.Subscriptions.SubscriptionPermissionNames.ViewOwn, StringComparison.OrdinalIgnoreCase));
        }

        if (snapshot.IsRootSuperAdmin)
        {
            effective = effective.Concat(PermissionNames.RootOnly);
        }

        var permissions = effective.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var accepted = new List<PermissionRequirement>(requirements.Length);
        foreach (var requirement in requirements)
        {
            var retry = requirement.Permission == PermissionNames.NotificationsDeliveriesRetry;
            if (!permissions.Contains(requirement.Permission) ||
                retry && (snapshot.User.UserType != UserType.SuperAdmin || snapshot.SuperAdminId is null))
            {
                if (retry) await notificationAudit.RetryDeniedAsync(userId, CancellationToken.None);
                continue;
            }
            accepted.Add(requirement);
        }

        // The handover read service handles the scoped decision and its 404 response.
        var continuityResource = ContinuityResource(context);
        foreach (var group in accepted.GroupBy(requirement => requirement.Permission == Phase18PermissionNames.HandoverView
                     ? new SubscriptionResource(SubscriptionResourceKind.AuthorizationPreflight, Guid.Empty) : continuityResource))
        {
            var decisions = await subscriptionGuard.EvaluateManyAsync(snapshot, group.Select(r => r.Permission).ToArray(),
                requestAborted, group.Key);
            requestAborted.ThrowIfCancellationRequested();
            foreach (var requirement in group)
                if (decisions[requirement.Permission].Allowed)
                    context.Succeed(requirement);
        }
    }

    private static Wasla.Application.Features.Subscriptions.SubscriptionResource? ContinuityResource(AuthorizationHandlerContext context)
    {
        if (context.Resource is not HttpContext http) return null;
        if (http.GetEndpoint()?.Metadata.GetMetadata<OperatingFinanceContinuityAttribute>() is not null &&
            Guid.TryParse(http.Request.RouteValues["id"]?.ToString(), out var financialId))
            return new(Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.FinancialCommitmentPreflight, financialId);
        foreach (var (key, kind) in new[]
        {
            ("reservationId", Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.Reservation),
            ("ticketId", Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.Ticket),
            ("encounterId", Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.Encounter),
            ("prescriptionId", Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.Prescription),
            ("practiceId", Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.Practice)
        })
            if (http.Request.RouteValues.TryGetValue(key, out var value) && Guid.TryParse(value?.ToString(), out var id)) return new(kind, id);
        return new(Wasla.Application.Features.Subscriptions.SubscriptionResourceKind.AuthorizationPreflight, Guid.Empty);
    }
}

