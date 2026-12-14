using ATProtoNet.Identity;

namespace ATProtoNet.Spaces;

/// <summary>Finds what the Spaces protocol reads from an account's DID document: where a space authority is hosted, and the key a member's repo is authenticated with.</summary>
/// <remarks>
/// A space authority is resolved like any other account. Its <c>#atproto_pds</c> service is the
/// space host, and its <c>#atproto</c> key signs the space's credentials, so an ordinary account is
/// a space authority with no change to its DID document.
/// </remarks>
public static class SpaceAuthority
{
    /// <summary>The DID document verification method holding the P-256 key an account's repo host authenticates its commits and records with: <c>#atproto_kem</c>.</summary>
    public const string KemKeyId = "#atproto_kem";

    /// <summary>The service identifier that a delegation token or client attestation addressed to a space authority names as its <c>aud</c>: <c>{did}#atproto_pds</c>.</summary>
    /// <param name="authorityDid">The space authority's DID.</param>
    public static string HostAudience(Did authorityDid)
    {
        ArgumentNullException.ThrowIfNull(authorityDid);
        return $"{authorityDid}{DidDocument.PdsServiceId}";
    }

    /// <summary>Splits a service identifier — a DID with an optional service fragment, as <c>managingApp</c> carries — into its DID and fragment.</summary>
    /// <param name="serviceIdentifier">
    /// The identifier, e.g. <c>did:web:forum.example.com#atproto_forum</c>.
    /// </param>
    /// <returns>The DID and the fragment (including its leading <c>#</c>), or a null fragment when bare.</returns>
    /// <exception cref="ArgumentException">Thrown when the DID part is not a valid DID.</exception>
    public static (Did Did, string? Fragment) ParseServiceIdentifier(string serviceIdentifier)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceIdentifier);

        var hash = serviceIdentifier.IndexOf('#');
        var fragment = hash < 0 ? null : serviceIdentifier[hash..];

        if (!Did.TryParse(hash < 0 ? serviceIdentifier : serviceIdentifier[..hash], out var did))
        {
            throw new ArgumentException(
                $"Service identifier must begin with a DID: '{serviceIdentifier}'.", nameof(serviceIdentifier));
        }

        return (did, fragment);
    }
}
