namespace ATProtoNet.Server.Authentication;

/// <summary>
/// What one login asks for, beyond who signs in
/// (<see cref="AtProtoOAuthService.StartLoginAsync(Microsoft.AspNetCore.Http.HttpContext, string, AtProtoLoginOptions, CancellationToken)"/>).
/// </summary>
public sealed class AtProtoLoginOptions
{
    /// <summary>
    /// The local URL to return to after the login (a path such as <c>/admin</c>); anything else is
    /// ignored in favour of <see cref="AtProtoOAuthServerOptions.DefaultReturnUrl"/>.
    /// </summary>
    public string? ReturnUrl { get; init; }

    /// <summary>A PDS URL to sign in at, skipping discovery.</summary>
    public string? PdsUrl { get; init; }

    /// <summary>
    /// The scopes to ask for in this login instead of <see cref="AtProtoOAuthServerOptions.Scopes"/>:
    /// for a step that needs more than signing in does, such as a permission asked the first time
    /// someone uses a feature. It must include <c>atproto</c>, and the client metadata must declare
    /// each scope (<see cref="AtProtoOAuthServerOptions.OccasionalScopes"/>).
    /// </summary>
    public string? Scope { get; init; }
}
