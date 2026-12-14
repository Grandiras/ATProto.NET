using System.Net.Http.Headers;
using ATProtoNet.Auth;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

// An outbound XRPC call from the space server to another service, signed with service auth.
internal static class SpaceServiceCall
{
    // The URL of nsid at the service a did#fragment names, or null when its DID document publishes no usable
    // endpoint for it.
    public static async Task<Uri?> ResolveAsync(
        IDidResolver resolver, string service, Nsid nsid, CancellationToken cancellationToken)
    {
        var (did, fragment) = SpaceAuthority.ParseServiceIdentifier(service);
        var document = await resolver.ResolveOrRefuseAsync(did, refresh: false, cancellationToken).ConfigureAwait(false);
        var endpoint = fragment is null ? null : document.GetServiceEndpoint(fragment);

        return AtProtoHttp.TryNormalizeBaseUrl(endpoint?.OriginalString, out var baseUrl)
            ? new Uri(baseUrl, $"xrpc/{nsid}")
            : null;
    }

    // Sends request with a service auth token for audience and nsid.
    public static Task<HttpResponseMessage> SendAsync(
        HttpClient client,
        HttpRequestMessage request,
        ServiceAuthGenerator signer,
        string audience,
        Nsid nsid,
        CancellationToken cancellationToken)
    {
        Sign(request, signer, audience, nsid);
        return client.SendAsync(request, cancellationToken);
    }

    // Authenticates request with a service auth token for audience and nsid.
    public static void Sign(HttpRequestMessage request, ServiceAuthGenerator signer, string audience, Nsid nsid) =>
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", signer.CreateToken(audience, nsid));
}
