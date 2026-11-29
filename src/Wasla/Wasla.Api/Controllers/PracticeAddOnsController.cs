using Asp.Versioning;
using BuildingBlock.Api;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Wasla.Api.Security;
using Wasla.Application.Features.Subscriptions;
using Wasla.Domain.Subscriptions;

namespace Wasla.Api.Controllers;

public sealed record PracticeAddOnSelection(IReadOnlyList<string> Codes, string? QuoteVersion = null);
public sealed record PracticeAddOnReviewBody(string RowVersion, string? QuoteVersion = null, decimal? AmountReceived = null,
    DateTime? PaidAtUtc = null, string? Reference = null, string? Reason = null);

[ApiController, ApiVersion("1.0"), Authorize, Route("api/v{version:apiVersion}/doctors/me")]
public sealed class PracticeAddOnsController(ISender sender) : ControllerBase
{
    [HttpGet("practice-transfer-requests"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    [ProducesResponseType<PracticeTransferPage>(200)]
    public async Task<IActionResult> Transfers(CancellationToken ct, [FromQuery] int page = 1, [FromQuery] int size = 20) =>
        (await sender.Send(new ListPracticeTransfers(false, page, size), ct)).ToIActionResult(ct);
    [HttpPost("practice-transfer-requests/{requestId:guid}/cancel"), Permission(SubscriptionPermissionNames.AllocationsManageOwn)]
    [ProducesResponseType<PracticeTransferView>(200)]
    public async Task<IActionResult> CancelTransfer(Guid requestId, CancelPracticeTransferBody body,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new CancelPracticeTransfer(requestId, body.RowVersion, key), ct)).ToIActionResult(ct);
    [HttpGet("practices/{practiceId:guid}/add-ons"), Permission(SubscriptionPermissionNames.ViewOwn)]
    [ProducesResponseType<PracticeAddOnOverview>(200)]
    public async Task<IActionResult> Get(Guid practiceId, CancellationToken ct) =>
        (await sender.Send(new PracticeAddOnsQuery(practiceId), ct)).ToIActionResult(ct);

    [HttpPost("practices/{practiceId:guid}/add-ons/quote"), Permission(SubscriptionPermissionNames.RequestChangeOwn)]
    [ProducesResponseType<PracticeAddOnQuoteView>(200)]
    public async Task<IActionResult> Quote(Guid practiceId, PracticeAddOnSelection selection, CancellationToken ct) =>
        (await sender.Send(new PracticeAddOnQuoteQuery(practiceId, selection.Codes), ct)).ToIActionResult(ct);

    [HttpPost("practices/{practiceId:guid}/add-ons/requests"), Permission(SubscriptionPermissionNames.RequestChangeOwn)]
    [ProducesResponseType<PracticeAddOnRequestView>(200)]
    public async Task<IActionResult> Submit(Guid practiceId, PracticeAddOnSelection selection,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new CreatePracticeAddOnRequest(practiceId, selection.Codes, selection.QuoteVersion ?? "", key), ct)).ToIActionResult(ct);

    [HttpGet("add-on-requests"), Permission(SubscriptionPermissionNames.ViewOwn)]
    [ProducesResponseType<PracticeAddOnRequestPage>(200)]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] PracticeAddOnRequestStatus? status = null,
        [FromQuery] int page = 1, [FromQuery] int size = 20) =>
        (await sender.Send(new PracticeAddOnRequestsQuery(false, status, page, size), ct)).ToIActionResult(ct);

    [HttpGet("add-on-requests/{requestId:guid}/quote"), Permission(SubscriptionPermissionNames.RequestChangeOwn)]
    [ProducesResponseType<PracticeAddOnQuoteView>(200)]
    public async Task<IActionResult> CurrentQuote(Guid requestId, CancellationToken ct) =>
        (await sender.Send(new PracticeAddOnConfirmationQuoteQuery(requestId, false), ct)).ToIActionResult(ct);

    [HttpPost("add-on-requests/{requestId:guid}/accept-quote"), Permission(SubscriptionPermissionNames.RequestChangeOwn)]
    [ProducesResponseType<PracticeAddOnRequestView>(200)]
    public async Task<IActionResult> Accept(Guid requestId, PracticeAddOnReviewBody request,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new ReviewPracticeAddOnRequest(requestId, PracticeAddOnReview.AcceptRevision, request.RowVersion, key, request.QuoteVersion), ct)).ToIActionResult(ct);

    [HttpPost("add-on-requests/{requestId:guid}/cancel"), Permission(SubscriptionPermissionNames.RequestChangeOwn)]
    [ProducesResponseType<PracticeAddOnRequestView>(200)]
    public async Task<IActionResult> Cancel(Guid requestId, PracticeAddOnReviewBody request,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new ReviewPracticeAddOnRequest(requestId, PracticeAddOnReview.Cancel, request.RowVersion, key, Reason: request.Reason), ct)).ToIActionResult(ct);
}

[ApiController, ApiVersion("1.0"), Authorize, Route("api/v{version:apiVersion}/admin/add-on-requests")]
public sealed class AdminPracticeAddOnsController(ISender sender) : ControllerBase
{
    [HttpGet, Permission(SubscriptionPermissionNames.ViewAll)]
    [ProducesResponseType<PracticeAddOnRequestPage>(200)]
    public async Task<IActionResult> List(CancellationToken ct, [FromQuery] PracticeAddOnRequestStatus? status = PracticeAddOnRequestStatus.PendingPayment,
        [FromQuery] int page = 1, [FromQuery] int size = 20) =>
        (await sender.Send(new PracticeAddOnRequestsQuery(true, status, page, size), ct)).ToIActionResult(ct);

    [HttpGet("{requestId:guid}/quote"), Permission(SubscriptionPermissionNames.Activate)]
    [ProducesResponseType<PracticeAddOnQuoteView>(200)]
    public async Task<IActionResult> Quote(Guid requestId, CancellationToken ct) =>
        (await sender.Send(new PracticeAddOnConfirmationQuoteQuery(requestId, true), ct)).ToIActionResult(ct);

    [HttpPost("{requestId:guid}/approve"), Permission(SubscriptionPermissionNames.Activate)]
    [ProducesResponseType<PracticeAddOnRequestView>(200)]
    public async Task<IActionResult> Approve(Guid requestId, PracticeAddOnReviewBody request,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new ReviewPracticeAddOnRequest(requestId, PracticeAddOnReview.Confirm, request.RowVersion, key, request.QuoteVersion,
            request.AmountReceived, request.PaidAtUtc, request.Reference), ct)).ToIActionResult(ct);

    [HttpPost("{requestId:guid}/reject"), Permission(SubscriptionPermissionNames.Activate)]
    [ProducesResponseType<PracticeAddOnRequestView>(200)]
    public async Task<IActionResult> Reject(Guid requestId, PracticeAddOnReviewBody request,
        [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        (await sender.Send(new ReviewPracticeAddOnRequest(requestId, PracticeAddOnReview.Reject, request.RowVersion, key, Reason: request.Reason), ct)).ToIActionResult(ct);
}
