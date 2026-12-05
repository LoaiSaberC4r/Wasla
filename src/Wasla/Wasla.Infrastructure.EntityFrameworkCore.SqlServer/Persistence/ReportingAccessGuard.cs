using BuildingBlock.Application.Abstraction.Security;
using BuildingBlock.Application.Time;
using BuildingBlock.Domain.Results;
using Microsoft.EntityFrameworkCore;
using Wasla.Application.Features.Reporting;
using Wasla.Application.Persistence;
using Wasla.Domain.Common;
using Wasla.Domain.Security;
using Wasla.Application.Features.Subscriptions;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class ReportingAccessGuard(WaslaDbContext db, ICurrentUser currentUser,
    IWaslaDataStore store, ISubscriptionPermissionGuard subscriptions, IDateTimeProvider clock, IRequestAccessSnapshot snapshots) : IReportingAccessGuard
{
    public Task<Result<ReportScope>> AuthorizeAsync(ReportActor actor, string permission,
        Guid? practiceId, Guid? doctorId, CancellationToken cancellationToken, SubscriptionResource? resource = null) =>
        AuthorizeCoreAsync(actor, permission, practiceId, doctorId, resource, reuseSnapshot: false, capture: null, cancellationToken);

    public Task<Result<ReportScope>> AuthorizeReceptionReadAsync(string permission, Guid? practiceId, CancellationToken ct) =>
        AuthorizeCoreAsync(ReportActor.Reception, permission, practiceId, null, null, reuseSnapshot: true, capture: null, ct);

    private async Task<Result<ReportScope>> AuthorizeCoreAsync(ReportActor actor, string permission,
        Guid? practiceId, Guid? doctorId, SubscriptionResource? resource, bool reuseSnapshot,
        Action<UserAccessSnapshot, IReadOnlyDictionary<string, SubscriptionPermissionDecision>>? capture, CancellationToken cancellationToken)
    {
        if (!currentUser.IsAuthenticated || currentUser.UserId is not { } userId)
            return Result<ReportScope>.Fail(ReportingErrors.Denied);
        var access = reuseSnapshot ? await snapshots.ReadAsync(userId, cancellationToken) :
            await store.GetAccessSnapshotAsync(userId, cancellationToken);
        if (access is null || !access.User.IsActive || access.User.IsFirstLogin || !access.Permissions.Contains(permission, StringComparer.Ordinal))
            return Result<ReportScope>.Fail(ReportingErrors.Denied);
        Guid? ownDoctor = null;
        Guid? patient = null;
        Guid[] practices;
        switch (actor)
        {
            case ReportActor.Doctor:
                if (access.User.UserType != UserType.Doctor || access.DoctorId is not { } doctor || access.DoctorStatus != DoctorApprovalStatus.Approved ||
                    !access.Roles.Contains(SystemRoleNames.Doctor) || doctorId is { } selectedDoctor && selectedDoctor != doctor)
                    return Result<ReportScope>.Fail(ReportingErrors.Denied);
                ownDoctor = doctor;
                practices = await db.DoctorPractices.AsNoTracking().Where(p => p.DoctorId == doctor &&
                    (practiceId == null || p.Id == practiceId)).Select(p => p.Id).ToArrayAsync(cancellationToken);
                break;
            case ReportActor.Reception:
                if (access.User.UserType != UserType.Reception || access.ReceptionId is not { } reception || !access.Roles.Contains(SystemRoleNames.Reception) || doctorId != null)
                    return Result<ReportScope>.Fail(ReportingErrors.Denied);
                practices = await ReceptionPracticeIdsAsync(reception, permission, practiceId, cancellationToken);
                break;
            case ReportActor.SuperAdmin:
                if (access.User.UserType != UserType.SuperAdmin || access.SuperAdminId == null || !access.Roles.Contains(SystemRoleNames.SuperAdmin))
                    return Result<ReportScope>.Fail(ReportingErrors.Denied);
                ownDoctor = doctorId;
                practices = await db.DoctorPractices.AsNoTracking().Where(p =>
                    (doctorId == null || p.DoctorId == doctorId) && (practiceId == null || p.Id == practiceId))
                    .Select(p => p.Id).ToArrayAsync(cancellationToken);
                if (practiceId != null && practices.Length == 1)
                    ownDoctor = await db.DoctorPractices.AsNoTracking().Where(p => p.Id == practiceId).Select(p => p.DoctorId).SingleAsync(cancellationToken);
                break;
            case ReportActor.Patient:
                if (access.User.UserType != UserType.Patient || access.PatientId is not { } patientId || !access.Roles.Contains(SystemRoleNames.Patient) || practiceId != null || doctorId != null)
                    return Result<ReportScope>.Fail(ReportingErrors.Denied);
                patient = patientId;
                practices = [];
                break;
            default:
                return Result<ReportScope>.Fail(ReportingErrors.Denied);
        }
        if (practiceId != null && practices.Length == 0) return Result<ReportScope>.Fail(ReportingErrors.NotFound);
        if (actor is not (ReportActor.Doctor or ReportActor.Reception))
            return Result<ReportScope>.Ok(new(actor, userId, ownDoctor, patient, practices, access.Permissions, RolePermissions: access.Permissions.ToArray()));

        var evaluated = await subscriptions.EvaluateManyAsync(access, access.Permissions.ToArray(), cancellationToken,
            practiceId.HasValue ? new(SubscriptionResourceKind.Practice, practiceId.Value) : null);
        capture?.Invoke(access, evaluated);
        var requested = resource is null ? evaluated[permission] :
            (await subscriptions.EvaluateManyAsync(access, [permission], cancellationToken, resource))[permission];
        return CommercialScope(actor, userId, ownDoctor, patient, practices, access.Permissions, permission, evaluated, requested);
    }

    public async Task<Result<ReceptionAttentionAccess>> AuthorizeReceptionAttentionAsync(Guid? practiceId, CancellationToken ct)
    {
        UserAccessSnapshot? access = null;
        IReadOnlyDictionary<string, SubscriptionPermissionDecision>? decisions = null;
        var dashboard = await AuthorizeCoreAsync(ReportActor.Reception, Phase18PermissionNames.ReceptionDashboard, practiceId, null, null,
            reuseSnapshot: true, capture: (snapshot, evaluated) => { access = snapshot; decisions = evaluated; }, ct);
        if (dashboard.IsFailure) return Result<ReceptionAttentionAccess>.Fail(dashboard.Errors);

        const string handoverPermission = Phase18PermissionNames.HandoverView;
        ReportScope? handovers = null;
        if (access?.ReceptionId is { } reception && decisions is not null && decisions.GetValueOrDefault(handoverPermission) is { Allowed: true } handover)
        {
            // Both collection decisions use the same actor and resource. Practice delegations
            // differ by permission and are retrieved independently before applying that decision.
            var assigned = await ReceptionPracticeIdsAsync(reception, handoverPermission, practiceId, ct);
            if (practiceId is null || assigned.Length > 0)
                handovers = CommercialScope(ReportActor.Reception, access.User.Id, null, null, assigned, access.Permissions,
                    handoverPermission, decisions, handover).Value;
        }

        var practices = await AuthorizeReceptionPracticesAsync(Phase18PermissionNames.ReceptionDashboard, dashboard.Value, ct);
        return practices.IsFailure ? Result<ReceptionAttentionAccess>.Fail(practices.Errors) :
            Result<ReceptionAttentionAccess>.Ok(new(dashboard.Value, practices.Value, handovers));
    }

    public async Task<Result<IReadOnlyDictionary<Guid, ReportScope>>> AuthorizeReceptionPracticesAsync(
        string permission, ReportScope collection, CancellationToken ct)
    {
        var scopes = new Dictionary<Guid, ReportScope>();
        if (collection.PracticeIds.Count == 0) return Result<IReadOnlyDictionary<Guid, ReportScope>>.Ok(scopes);
        if (!currentUser.IsAuthenticated || currentUser.UserId != collection.ActorId ||
            await snapshots.ReadAsync(collection.ActorId, ct) is not { User.IsActive: true, User.IsFirstLogin: false, ReceptionId: { } receptionId } access ||
            access.User.UserType != UserType.Reception || !access.Roles.Contains(SystemRoleNames.Reception) ||
            !access.Permissions.Contains(permission, StringComparer.Ordinal))
            return Result<IReadOnlyDictionary<Guid, ReportScope>>.Fail(ReportingErrors.Denied);

        var assigned = (await ReceptionPracticeIdsAsync(receptionId, permission, null, ct)).ToHashSet();
        var evaluated = await subscriptions.EvaluateReceptionPracticesAsync(access, collection.PracticeIds, access.Permissions, ct);
        foreach (var id in collection.PracticeIds)
        {
            if (!assigned.Contains(id)) return Result<IReadOnlyDictionary<Guid, ReportScope>>.Fail(ReportingErrors.NotFound);
            var decisions = evaluated[id];
            var scope = CommercialScope(ReportActor.Reception, access.User.Id, null, null, [id], access.Permissions, permission,
                decisions, decisions[permission]);
            if (scope.IsFailure) return Result<IReadOnlyDictionary<Guid, ReportScope>>.Fail(scope.Errors);
            scopes.Add(id, scope.Value);
        }
        return Result<IReadOnlyDictionary<Guid, ReportScope>>.Ok(scopes);
    }

    private async Task<Guid[]> ReceptionPracticeIdsAsync(Guid reception, string permission, Guid? practiceId, CancellationToken cancellationToken)
    {
        var permissionId = SystemPermissionIds.For(permission);
        var now = clock.UtcNow;
        return await (from assignment in db.ReceptionPracticeAssignments.AsNoTracking()
            join delegated in db.ReceptionPracticeAssignmentPermissions.AsNoTracking() on assignment.Id equals delegated.AssignmentId
            join r in db.Receptions.AsNoTracking() on assignment.ReceptionId equals r.Id
            join p in db.DoctorPractices.AsNoTracking() on assignment.DoctorPracticeId equals p.Id
            join owner in db.Doctors.AsNoTracking() on p.DoctorId equals owner.Id
            join ownerAccount in db.ApplicationUsers.AsNoTracking() on owner.ApplicationUserId equals ownerAccount.Id
            where assignment.ReceptionId == reception && assignment.IsActive &&
                delegated.PermissionId == permissionId && p.DoctorId == r.OwnerDoctorId && p.IsActive &&
                owner.ApprovalStatus == DoctorApprovalStatus.Approved && ownerAccount.IsActive &&
                (practiceId == null || p.Id == practiceId) &&
                !(from allocation in db.PracticeSubscriptionAllocations
                  join period in db.DoctorSubscriptions on allocation.SubscriptionContractId equals period.SubscriptionContractId
                  join selection in db.SubscriptionAllocationSelections on period.Id equals selection.SubscriptionId
                  where allocation.DoctorPracticeId == p.Id && allocation.ReleasedAtUtc == null && period.StartsAtUtc <= now &&
                      selection.AppliedOnUtc == null && !db.SubscriptionRetainedReceptions.Any(retained =>
                  retained.SubscriptionId == period.Id && retained.DoctorPracticeId == p.Id && retained.ReceptionId == r.Id)
                  select selection.Id).Any()
            select p.Id).Distinct().ToArrayAsync(cancellationToken);
    }

    private static Result<ReportScope> CommercialScope(ReportActor actor, Guid userId, Guid? ownDoctor, Guid? patient,
        Guid[] practices, IReadOnlyList<string> rolePermissions, string permission,
        IReadOnlyDictionary<string, SubscriptionPermissionDecision> evaluated, SubscriptionPermissionDecision requested)
    {
        if (!requested.Allowed) return Result<ReportScope>.Fail(ReportingErrors.Denied);
        var readScope = requested.ReadScope;
        if (readScope is { CurrentEntitlement: false })
        {
            var historical = CommercialFeatures.RequiredAccess(permission) == Wasla.Domain.Subscriptions.FeatureAccessLevel.ReadOnly &&
                CommercialFeatures.FeatureForPermission(permission) is "RECEPTION_HANDOVER" or "ADVANCED_RULE_BASED_INSIGHTS" or "OPERATING_EXPENSES" or "SALARY_MANAGEMENT"
                || CommercialFeatures.IsArchivePermission(permission);
            practices = practices.Where(p => readScope.CurrentPracticeIds?.Contains(p) == true || historical && readScope.Windows.Any(w => w.PracticeId == p)).ToArray();
        }
        var readScopes = evaluated.Where(p => p.Value.ReadScope?.HasAccess == true)
            .GroupBy(p => CommercialFeatures.FeatureForPermission(p.Key)!, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value.ReadScope!, StringComparer.Ordinal);
        var effectivePermissions = evaluated.Where(p => p.Value.Allowed).Select(p => p.Key).Append(permission).Distinct(StringComparer.Ordinal).ToArray();
        return Result<ReportScope>.Ok(new(actor, userId, ownDoctor, patient, practices, effectivePermissions, readScope, readScopes, rolePermissions.ToArray()));
    }
}
