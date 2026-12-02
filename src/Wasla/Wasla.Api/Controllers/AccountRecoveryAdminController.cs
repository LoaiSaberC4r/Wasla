using Asp.Versioning;
using BuildingBlock.Api;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Api.Security;
using Wasla.Application.Features.PatientOnboarding;
using Wasla.Application.Media;
using Wasla.Domain.Security;

namespace Wasla.Api.Controllers;

[ApiController, ApiVersion("1.0"), Route("api/v{version:apiVersion}/admin/account-recovery")]
[Authorize, ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountRecoveryAdminController(ISender sender) : ControllerBase
{
    [HttpGet, Permission(PermissionNames.AccountRecoveryViewAll)]
    public Task<IActionResult> List(CancellationToken ct, AccountRecoveryStatus? status = null, int pageNumber = 1, int pageSize = 20) =>
        Read(new(RecoveryRead.List, Status: status, PageNumber: pageNumber, PageSize: pageSize), ct);

    [HttpGet("{id:guid}"), Permission(PermissionNames.AccountRecoveryViewDetails)]
    public Task<IActionResult> Details(Guid id, CancellationToken ct) => Read(new(RecoveryRead.Details, id), ct);

    [HttpGet("{id:guid}/history"), Permission(PermissionNames.AccountRecoveryViewHistory)]
    public Task<IActionResult> History(Guid id, CancellationToken ct) => Read(new(RecoveryRead.History, id), ct);

    [HttpGet("{id:guid}/evidence/{evidenceId:guid}"), Permission(PermissionNames.AccountRecoveryViewEvidence)]
    public async Task<IActionResult> Evidence(Guid id, Guid evidenceId, CancellationToken ct)
    {
        var result = await sender.Send(new AccountRecoveryQuery(RecoveryRead.Evidence, id, EvidenceId: evidenceId), ct);
        if (result.IsFailure) return result.Errors.ToActionProblem(ct);
        var file = (PrivateMedia)result.Value;
        Response.Headers.XContentTypeOptions = "nosniff";
        return File(file.Content, file.ContentType, file.FileName);
    }

    [HttpPost("{id:guid}/approve"), Permission(PermissionNames.AccountRecoveryApprove)]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> Approve(Guid id, AccountRecoveryReviewRequest request, CancellationToken ct) => Decide(id, request, RecoveryAction.Approve, ct);

    [HttpPost("{id:guid}/reject"), Permission(PermissionNames.AccountRecoveryReject)]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> Reject(Guid id, AccountRecoveryReviewRequest request, CancellationToken ct) => Decide(id, request, RecoveryAction.Reject, ct);

    [HttpPost("{id:guid}/request-modification"), Permission(PermissionNames.AccountRecoveryRequestModification)]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> RequestModification(Guid id, AccountRecoveryReviewRequest request, CancellationToken ct) => Decide(id, request, RecoveryAction.RequestModification, ct);

    private async Task<IActionResult> Read(AccountRecoveryQuery query, CancellationToken ct) => (await sender.Send(query, ct)).ToIActionResult(ct);

    private async Task<IActionResult> Decide(Guid id, AccountRecoveryReviewRequest request, RecoveryAction action, CancellationToken ct) =>
        (await sender.Send(new AccountRecoveryCommand(action, id, RowVersion: request.RowVersion, ReviewedTargetPatientId: request.TargetPatientId,
            Reason: request.Reason, ReviewedEvidenceIds: request.ReviewedEvidenceIds), ct)).ToIActionResult(ct);
}

public sealed record AccountRecoveryReviewRequest(string RowVersion, string Reason, Guid? TargetPatientId = null, Guid[]? ReviewedEvidenceIds = null);
