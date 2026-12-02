using Wasla.Application.Security;
using Wasla.Domain.Security;

namespace Wasla.Application.Features.PatientOnboarding;

internal static class AccountRecoveryProof
{
    public static string TrackingToken(IPasswordResetProtector protector, Guid id, string proof) =>
        protector.HashResetToken($"account-recovery:tracking-token:v1:{id:N}:{proof}");

    public static string TrackingScope(Guid id, string token) => $"account-recovery:tracking-proof:v1:{id:N}:{token}";

    public static bool CanTrack(IPasswordResetProtector protector, AccountRecoveryRequest request, string? token) =>
        token is { Length: > 0 and <= 500 } && protector.VerifyResetToken(TrackingScope(request.Id, token), request.TrackingHash);
}
