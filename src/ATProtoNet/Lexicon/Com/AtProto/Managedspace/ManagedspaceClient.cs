using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Com.AtProto.Managedspace;

/// <summary>Client for <c>com.atproto.managedspace.*</c>: how a space authority asks a managing app for an access decision.</summary>
/// <remarks>Served by the app a <see cref="ManagedspacePolicy"/> names, not by a PDS, and called by the space's authority with service auth. Here for authorities and for testing a managing app.</remarks>
public sealed class ManagedspaceClient
{
    private readonly XrpcClient _xrpc;

    internal ManagedspaceClient(XrpcClient xrpc) => _xrpc = xrpc;

    /// <summary>Asks what access an account has to a space.</summary>
    /// <param name="repo">The account being checked, or <see langword="null"/> for a credential request that named none.</param>
    /// <param name="clientId">The attested client ID, when there is one. There never is for a write.</param>
    public Task<CheckSpaceAccessResponse> CheckAccessAsync(
        SpaceUri space, Did? repo = null, string? clientId = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.QueryAsync<CheckSpaceAccessResponse>(
            "com.atproto.managedspace.checkAccess",
            new XrpcParams()
                .Add("space", space)
                .Add("repo", repo)
                .Add("clientId", clientId),
            cancellationToken: cancellationToken);
    }
}
