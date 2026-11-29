using Asp.Versioning;
using BuildingBlock.Api;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Api.Security;
using Wasla.Application.Features.Subscriptions;
using Wasla.Domain.Subscriptions;

namespace Wasla.Api.Controllers;

public sealed record MovePracticeAllocationRequest(Guid TargetSubscriptionContractId, IReadOnlyList<Guid> ContinuedReceptionIds, string RowVersion);
public sealed record ReleasePracticeAllocationRequest(string RowVersion, string? Reason = null);
public sealed record SubmitPracticeTransferBody(PracticeTransferSelection Selection, string QuoteVersion, PracticeTransferReplacement? Replaces = null);
public sealed record CancelPracticeTransferBody(string RowVersion);
[ApiController, ApiVersion("1.0"), Authorize, Route("api/v{version:apiVersion}/doctors/me/practices/{practiceId:guid}/subscription-allocation")]
public sealed class PracticeSubscriptionAllocationsController(ISender sender) : ControllerBase
{
    [HttpGet, Permission(SubscriptionPermissionNames.ViewOwn)]
    public async Task<IActionResult> Get(Guid practiceId, CancellationToken ct) => (await sender.Send(new PracticeAllocationQuery(practiceId), ct)).ToIActionResult(ct);
    [HttpPost("move"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    public async Task<IActionResult> Move(Guid practiceId, MovePracticeAllocationRequest request, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new PracticeAllocationCommand(practiceId, request.TargetSubscriptionContractId, request.ContinuedReceptionIds, request.RowVersion, key), ct)).ToIActionResult(ct);
    [HttpPost("release"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    public async Task<IActionResult> Release(Guid practiceId, ReleasePracticeAllocationRequest request, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new PracticeAllocationCommand(practiceId, null, [], request.RowVersion, key, request.Reason), ct)).ToIActionResult(ct);
    [HttpPost("transfer-quote"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    [ProducesResponseType<PracticeTransferQuoteView>(200)]
    public async Task<IActionResult> QuoteTransfer(Guid practiceId, PracticeTransferSelection request, CancellationToken ct) =>
        (await sender.Send(new QuotePracticeTransfer(practiceId, request), ct)).ToIActionResult(ct);
    [HttpPost("transfer-requests"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    [ProducesResponseType<PracticeTransferView>(200)]
    public async Task<IActionResult> SubmitTransfer(Guid practiceId, SubmitPracticeTransferBody request,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new SubmitPracticeTransfer(practiceId, request.Selection, request.QuoteVersion, key, request.Replaces), ct)).ToIActionResult(ct);
}

public sealed record ConfirmPracticeTransferBody(string RowVersion, string QuoteVersion, decimal AmountReceived,
    DateTime? PaidAtUtc = null, string? Reference = null);

[ApiController, ApiVersion("1.0"), Authorize, Route("api/v{version:apiVersion}/admin/practice-transfer-requests")]
public sealed class AdminPracticeTransferRequestsController(ISender sender) : ControllerBase
{
    [HttpGet, Permission(SubscriptionPermissionNames.Activate)]
    [ProducesResponseType<PracticeTransferPage>(200)]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int size = 20) =>
        (await sender.Send(new ListPracticeTransfers(true, page, size), ct)).ToIActionResult(ct);
    [HttpPost("{requestId:guid}/approve"), Permission(SubscriptionPermissionNames.Activate)]
    [ProducesResponseType<PracticeTransferView>(200)]
    public async Task<IActionResult> Approve(Guid requestId, ConfirmPracticeTransferBody body,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new ConfirmPracticeTransfer(requestId, body.RowVersion, body.QuoteVersion,
            body.AmountReceived, key, body.PaidAtUtc, body.Reference), ct)).ToIActionResult(ct);
}
