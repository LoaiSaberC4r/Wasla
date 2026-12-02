using Asp.Versioning;
using BuildingBlock.Api;
using BuildingBlock.Domain.Results;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wasla.Api.Security;
using Wasla.Application.Features.Auth;
using Wasla.Domain.Security;

namespace Wasla.Api.Controllers;

[ApiController, ApiVersion("1.0"), Route("api/v{version:apiVersion}/patients/me/authentication-methods"), Authorize]
[EnableRateLimiting("patient-identity"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PatientAuthenticationMethodsController(ISender sender) : ControllerBase
{
    [HttpGet, Permission(PermissionNames.PatientProfileViewOwn)]
    [ProducesResponseType<PatientAuthenticationMethodsResponse>(200)]
    public async Task<IActionResult> Get(CancellationToken ct) => (await sender.Send(new PatientAuthenticationMethodsQuery(), ct)).ToIActionResult(ct);

    [HttpPost("change/start"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(202)]
    public async Task<IActionResult> Start(StartPatientCredentialChangeCommand command, CancellationToken ct) =>
        Reply(await sender.Send(command, ct), 202, ct);

    [HttpPost("change/verify-existing"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(200)]
    public Task<IActionResult> VerifyExisting(PatientCredentialOtpRequest request, CancellationToken ct) =>
        Run(request.OperationId, PatientCredentialOperation.VerifyExisting, ct, request.Otp);

    [HttpPost("change/start-new"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(202)]
    public Task<IActionResult> StartNewDestination(PatientCredentialStepRequest request, CancellationToken ct) =>
        Run(request.OperationId, PatientCredentialOperation.StartNew, ct, status: 202);

    [HttpPost("change/verify-new"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(200)]
    public Task<IActionResult> VerifyNew(PatientCredentialOtpRequest request, CancellationToken ct) =>
        Run(request.OperationId, PatientCredentialOperation.VerifyNew, ct, request.Otp);

    [HttpPost("change/complete"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(200)]
    public Task<IActionResult> Complete(PatientCredentialStepRequest request, [FromHeader(Name = "Idempotency-Key")] string idempotencyKey, CancellationToken ct) =>
        Run(request.OperationId, PatientCredentialOperation.Complete, ct, key: idempotencyKey);

    [HttpPost("change/cancel"), Permission(PermissionNames.PatientProfileUpdateOwn)]
    [ProducesResponseType<PatientCredentialOperationResponse>(200)]
    public Task<IActionResult> Cancel(PatientCredentialStepRequest request, CancellationToken ct) =>
        Run(request.OperationId, PatientCredentialOperation.Cancel, ct);

    private async Task<IActionResult> Run(Guid id, PatientCredentialOperation operation, CancellationToken ct,
        string? otp = null, string? key = null, int status = 200) => Reply(await sender.Send(new PatientCredentialOperationCommand(id, operation, otp, key), ct), status, ct);

    private IActionResult Reply(Result<PatientCredentialOperationResponse> result, int status, CancellationToken ct)
    {
        if (result.IsFailure) return result.Errors.ToActionProblem(ct);
        if (result.Value.Rejection is { } error) return new[] { error }.ToActionProblem(ct);
        return StatusCode(status, result.Value);
    }
}

public sealed record PatientCredentialStepRequest(Guid OperationId);
public sealed record PatientCredentialOtpRequest(Guid OperationId, string Otp);
