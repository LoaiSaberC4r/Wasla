namespace Wasla.Application.Persistence;

/// <summary>Shares authorization inputs for an authenticated read request.</summary>
public interface IRequestAccessSnapshot
{
    Task<UserAccessSnapshot?> ReadAsync(Guid userId, CancellationToken ct);
}
