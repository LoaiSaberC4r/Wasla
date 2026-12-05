using BuildingBlock.Application.Abstraction.Security;
using Microsoft.AspNetCore.Http;
using Wasla.Application.Persistence;

namespace Wasla.Infrastructure.EntityFrameworkCore.SqlServer.Persistence;

internal sealed class RequestAccessSnapshot(IHttpContextAccessor http, ICurrentUser currentUser, IWaslaDataStore store)
    : IRequestAccessSnapshot, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HttpContext? _request;
    private Guid _userId;
    private UserAccessSnapshot? _snapshot;

    public async Task<UserAccessSnapshot?> ReadAsync(Guid userId, CancellationToken ct)
    {
        var request = http.HttpContext;
        if (request is null || !HttpMethods.IsGet(request.Request.Method) ||
            !currentUser.IsAuthenticated || currentUser.UserId != userId)
            return await store.GetAccessSnapshotAsync(userId, ct);

        await _gate.WaitAsync(ct);
        try
        {
            if (!ReferenceEquals(_request, request) || _userId != userId)
            {
                _snapshot = await store.GetAccessSnapshotAsync(userId, ct);
                _userId = userId;
                _request = request;
            }
            return _snapshot;
        }
        finally { _gate.Release(); }
    }

    public void Dispose() => _gate.Dispose();
}
