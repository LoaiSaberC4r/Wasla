using Asp.Versioning;
using BuildingBlock.Api;
using MediatR;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Wasla.Api.OpenApi;
using Wasla.Application.Features.Auth;
using Wasla.Application.Features.PatientOnboarding;
using Wasla.Domain.Common;
using Wasla.Domain.Patients;
using Wasla.Domain.Security;

namespace Wasla.Api.Controllers;

[ApiController, ApiVersion("1.0"), Route("api/v{version:apiVersion}/account-recovery")]
[AllowAnonymous, EnableRateLimiting("patient-identity"), ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AccountRecoveryController(ISender sender) : ControllerBase
{
    [HttpPost("start")]
    [ProducesResponseType<PatientEmailStartResponse>(202)]
    public Task<IActionResult> Start(AccountRecoveryStartRequest request, CancellationToken ct) =>
        Write(new(RecoveryAction.Start, Destination: request.Destination), 202, ct);

    [HttpPost("verify-destination")]
    [ProducesResponseType<PatientEmailVerifiedResponse>(200)]
    public Task<IActionResult> Verify(AccountRecoveryOtpRequest request, CancellationToken ct) => VerifyAsync(request, false, null, null, ct);

    [HttpPost("requests"), Consumes("multipart/form-data")]
    [ProducesResponseType<AccountRecoverySubmitted>(201)]
    public Task<IActionResult> Submit([FromForm] AccountRecoveryApplicantRequest request,
        [FromHeader(Name = "X-Onboarding-Token")] string proof, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        Write(new(RecoveryAction.Submit, Token: proof, IdempotencyKey: key, Applicant: Applicant(request)), 201, ct);

    [HttpGet("requests/{id:guid}")]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public async Task<IActionResult> Track(Guid id, [FromHeader(Name = "X-Recovery-Token")] string? token, CancellationToken ct) =>
        (await sender.Send(new AccountRecoveryQuery(RecoveryRead.Track, id, token), ct)).ToIActionResult(ct);

    [HttpPost("requests/{id:guid}/resubmit"), Consumes("multipart/form-data")]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> Resubmit(Guid id, [FromForm] AccountRecoveryResubmissionRequest request,
        [FromHeader(Name = "X-Recovery-Token")] string? token, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        Write(new(RecoveryAction.Resubmit, id, token, key, Applicant: Applicant(request), RowVersion: request.RowVersion), 200, ct);

    [HttpPost("requests/{id:guid}/completion/start")]
    [ProducesResponseType<PatientEmailStartResponse>(202)]
    public Task<IActionResult> StartCompletion(Guid id, [FromHeader(Name = "X-Recovery-Token")] string? token, CancellationToken ct) =>
        Write(new(RecoveryAction.StartCompletion, id, token), 202, ct);

    [HttpPost("requests/{id:guid}/completion/verify")]
    [ProducesResponseType<PatientEmailVerifiedResponse>(200)]
    public Task<IActionResult> VerifyCompletion(Guid id, AccountRecoveryOtpRequest request,
        [FromHeader(Name = "X-Recovery-Token")] string? token, CancellationToken ct) => VerifyAsync(request, true, id, token, ct);

    [HttpPost("requests/{id:guid}/complete")]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> Complete(Guid id, AccountRecoveryCompleteRequest request,
        [FromHeader(Name = "X-Recovery-Token")] string? token, [FromHeader(Name = "Idempotency-Key")] string key, CancellationToken ct) =>
        Write(new(RecoveryAction.Complete, id, token, key, VerificationToken: request.VerificationToken,
            Password: request.Password, ConfirmPassword: request.ConfirmPassword), 200, ct);

    [HttpPost("requests/{id:guid}/cancel")]
    [ProducesResponseType<AccountRecoveryView>(200)]
    public Task<IActionResult> Cancel(Guid id, [FromHeader(Name = "X-Recovery-Token")] string? token, CancellationToken ct) =>
        Write(new(RecoveryAction.Cancel, id, token), 200, ct);

    private async Task<IActionResult> VerifyAsync(AccountRecoveryOtpRequest request, bool completion, Guid? id, string? token, CancellationToken ct)
    {
        var result = await sender.Send(new PatientIdentityCommand(PatientIdentityMutation.Verify, new()
        {
            Purpose = completion ? PatientOnboardingPurpose.RecoveryCompletion : PatientOnboardingPurpose.RecoveryIntake,
            Channel = VerificationChannel.WhatsApp, RequestId = request.RequestId, Otp = request.Otp, PatientReference = id, VerificationToken = token
        }), ct);
        if (result.IsFailure) return result.Errors.ToActionProblem(ct);
        if (result.Value is PatientOtpVerificationFailure failed) return new[] { failed.Error }.ToActionProblem(ct);
        return Ok(result.Value);
    }

    private async Task<IActionResult> Write(AccountRecoveryCommand command, int status, CancellationToken ct)
    {
        var result = await sender.Send(command, ct);
        return result.IsSuccess ? StatusCode(status, result.Value) : result.Errors.ToActionProblem(ct);
    }

    private static AccountRecoveryApplicant Applicant(AccountRecoveryApplicantRequest request) => new(request.Identifier, request.IdentifierType,
        request.ApplicantName, request.DateOfBirth, request.Gender, PatientOnboardingController.Upload(request.IdentityFront),
        PatientOnboardingController.Upload(request.IdentityBack), PatientOnboardingController.Upload(request.BirthCertificate));
}

public sealed record AccountRecoveryStartRequest(string Destination);
public sealed record AccountRecoveryOtpRequest(Guid RequestId, string Otp);
public sealed record AccountRecoveryCompleteRequest(string VerificationToken, string Password, string ConfirmPassword);

public class AccountRecoveryApplicantRequest
{
    public string Identifier { get; set; } = string.Empty;
    public AuthenticationIdentifierType IdentifierType { get; set; }
    public string ApplicantName { get; set; } = string.Empty;
    public DateOnly DateOfBirth { get; set; }
    public Gender Gender { get; set; }
    public IFormFile? IdentityFront { get; set; }
    public IFormFile? IdentityBack { get; set; }
    public IFormFile? BirthCertificate { get; set; }
}

public sealed class AccountRecoveryResubmissionRequest : AccountRecoveryApplicantRequest
{
    public string RowVersion { get; set; } = string.Empty;
}
