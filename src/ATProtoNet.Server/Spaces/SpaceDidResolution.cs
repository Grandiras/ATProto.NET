using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

// How the space server reads DID documents: resolution failures become the space error contract's
// SpaceVerificationException, and each kind of token has its key picked out of the document.
//
// Every signature check in the space flow ends at the #atproto key of a DID document: the user's for a
// delegation token, and the space authority's for a space credential.
internal static class SpaceDidResolution
{
    // Resolves a DID, or refreshes it past any cached copy, reporting failure as a refusal.
    //
    // Throws SpaceVerificationException: The DID cannot be resolved.
    public static async Task<DidDocument> ResolveOrRefuseAsync(
        this IDidResolver resolver, Did did, bool refresh, CancellationToken cancellationToken)
    {
        try
        {
            return refresh
                ? await resolver.RefreshAsync(did, cancellationToken).ConfigureAwait(false)
                : await resolver.ResolveAsync(did, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // A DID the caller named that does not resolve, whatever the reason, is a refusal
            // rather than a fault of this service.
            throw new SpaceVerificationException(
                SpaceErrors.NotAuthorized, $"Could not resolve '{did}': {ex.Message}", ex);
        }
    }

    // Verifies a space token against its issuer's #atproto key, through
    // DidResolverExtensions.VerifyWithRefreshAsync: only a failure on the signature refetches the document.
    //
    // token: The token. Its kid must name #atproto; a missing one is refused rather than guessed at.
    //
    // issuer: The token issuer's DID.
    //
    // error: The XRPC error name to report a failed verification, or a missing or malformed key, under.
    //
    // verify: Verifies against a key, throwing SpaceTokenException on failure.
    //
    // Returns: The verified token, and the key and document it verified against.
    //
    // Throws SpaceVerificationException: Thrown when the DID does not resolve, publishes no such key or
    // one that is not usable, or the token does not verify. The document is fetched from a party this
    // service does not control, so unusable key material in it is a failed verification rather than a
    // fault here.
    public static async Task<(SpaceToken Token, string Key, DidDocument Document)> VerifyTokenAsync(
        this IDidResolver resolver,
        SpaceToken token,
        Did issuer,
        string error,
        Func<string, SpaceToken> verify,
        CancellationToken cancellationToken)
    {
        const string fragment = DidDocument.SigningKeyId;
        if (token.KeyId != fragment)
            throw new SpaceVerificationException(error, $"The token's \"kid\" must be {fragment}; got '{token.KeyId}'.");

        SpaceToken? verified = null;
        SpaceTokenException? failure = null;
        DidDocument? document = null;
        (bool Verified, string? Key) result;
        try
        {
            result = await DidResolverExtensions.VerifyWithRefreshAsync(
                refresh => resolver.ResolveOrRefuseAsync(issuer, refresh, cancellationToken),
                resolved =>
                {
                    document = resolved;
                    return resolved.TryGetVerificationKey(fragment, out var key) switch
                    {
                        DidDocumentEntryStatus.Found => key,
                        DidDocumentEntryStatus.Absent => throw new SpaceVerificationException(
                            error, $"'{issuer}' publishes no '{fragment}' verification method to verify against."),
                        _ => throw new SpaceVerificationException(
                            error, $"'{issuer}' publishes a '{fragment}' verification method that is malformed or of an unsupported type."),
                    };
                },
                key =>
                {
                    try
                    {
                        verified = verify(key);
                        return true;
                    }
                    catch (SpaceTokenException ex) when (ex.IsSignatureFailure)
                    {
                        failure = ex;
                        return false;
                    }
                }).ConfigureAwait(false);
        }
        catch (SpaceTokenException ex)
        {
            throw new SpaceVerificationException(error, ex.Message, ex);
        }

        return result.Verified
            ? (verified!, result.Key!, document!)
            : throw new SpaceVerificationException(error, failure!.Message, failure);
    }
}
