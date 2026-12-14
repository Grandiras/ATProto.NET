using ATProtoNet.Crypto;
using ATProtoNet.Identity;

namespace ATProtoNet.Spaces;

/// <summary>The <c>Signature-Input</c> and <c>Signature</c> header values of a signed space request.</summary>
/// <param name="SignatureInput">The <c>Signature-Input</c> header value, <c>sig=(…);tag="atproto-space-credential"</c>.</param>
/// <param name="Signature">The <c>Signature</c> header value, <c>sig=:…:</c>.</param>
public sealed record SpaceSignatureHeaders(string SignatureInput, string Signature);

/// <summary>Signs and verifies the <see href="https://www.rfc-editor.org/rfc/rfc9421">HTTP message signatures</see> that bind space requests to the key their credential names.</summary>
/// <remarks>
/// <para>A space credential reads a whole space and is presented to every repo host in it, so it is
/// bound at issuance to a fresh P-256 key (the credential's <c>cnf.kid</c>, a <c>did:key</c>) and every
/// request is signed by that key. The signature is tagged <see cref="Tag"/>, which is what identifies it
/// (its label means nothing), and its algorithm is <c>ecdsa-p256-sha256</c>, with the signature as the
/// 64 bytes <c>r || s</c>.</para>
/// <para>It covers <c>"authorization"</c> (<c>Atproto-Space-Credential …</c>) and
/// <c>"atproto-space-audience"</c>, in that order: the DID of the party the request is addressed to, which
/// is the repo owner for a repo operation and the space authority for a space-host operation.</para>
/// <para>Nothing binds a signature to the method, the URL or the moment, so one signature serves every request
/// made with the same credential and audience for as long as the credential is valid.</para>
/// </remarks>
public static class SpaceHttpSignature
{
    /// <summary>The <c>tag</c> parameter that identifies a space credential's signature.</summary>
    public const string Tag = "atproto-space-credential";

    /// <summary>The signature algorithm, as the optional <c>alg</c> parameter names it.</summary>
    public const string Algorithm = "ecdsa-p256-sha256";

    /// <summary>The <c>Authorization</c> scheme a space credential is presented under.</summary>
    public const string CredentialScheme = "Atproto-Space-Credential";

    /// <summary>The header naming the DID a credential request is addressed to.</summary>
    public const string AudienceHeader = "Atproto-Space-Audience";

    private const string AuthorizationComponent = "\"authorization\"";
    private const string AudienceComponent = "\"atproto-space-audience\"";
    private const string Components = $"({AuthorizationComponent} {AudienceComponent})";

    /// <summary>Signs a request made with a space credential.</summary>
    /// <param name="key">The key the credential is bound to.</param>
    /// <param name="authorization">The <c>Authorization</c> header value as it is sent, <c>Atproto-Space-Credential &lt;credential&gt;</c>.</param>
    /// <param name="audience">The DID sent in <see cref="AudienceHeader"/>.</param>
    /// <exception cref="ArgumentException"><paramref name="key"/> is not a P-256 key.</exception>
    public static SpaceSignatureHeaders SignRequest(AtProtoKey key, string authorization, Did audience)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(authorization);
        ArgumentNullException.ThrowIfNull(audience);

        if (key.Curve != KeyCurve.P256)
            throw new ArgumentException("A space signature key must be a P-256 key.", nameof(key));

        const string parameters = $"{Components};tag=\"{Tag}\"";
        var signature = key.Sign(Base(parameters, authorization, audience));
        return new SpaceSignatureHeaders($"sig={parameters}", $"sig=:{Convert.ToBase64String(signature)}:");
    }

    /// <summary>Verifies a request made with a space credential against the key the credential is bound to.</summary>
    /// <param name="authorization">The request's <c>Authorization</c> header, which must have been sent exactly once.</param>
    /// <param name="audience">The request's <see cref="AudienceHeader"/>, which must have been sent exactly once.</param>
    /// <param name="signatureInput">The <c>Signature-Input</c> header.</param>
    /// <param name="signature">The <c>Signature</c> header.</param>
    /// <param name="credentialKeyId">The credential's <c>cnf.kid</c>, which signed the request.</param>
    /// <exception cref="SpaceSignatureException">The signature does not verify, or covers or names the wrong things.</exception>
    /// <remarks>This checks the signature only: that <paramref name="audience"/> is the party the request is for is the caller's to decide.</remarks>
    public static void VerifyRequest(
        string authorization, Did audience, string signatureInput, string signature, string credentialKeyId)
    {
        ArgumentException.ThrowIfNullOrEmpty(authorization);
        ArgumentNullException.ThrowIfNull(audience);
        ArgumentException.ThrowIfNullOrEmpty(credentialKeyId);

        if (!AtProtoCrypto.IsP256DidKey(credentialKeyId))
            throw new SpaceSignatureException("The signature key must be a P-256 did:key.");

        string parameters;
        byte[] bytes;
        try
        {
            (parameters, bytes) = HttpMessageSignatures.Find(signatureInput, signature, Tag, Components, Algorithm, credentialKeyId);
        }
        catch (FormatException ex)
        {
            throw new SpaceSignatureException($"Missing or malformed space signature: {ex.Message}", ex);
        }

        if (bytes.Length != 64 ||
            !AtProtoCrypto.TryVerifyJwtSignature(credentialKeyId, "ES256", Base(parameters, authorization, audience), bytes))
            throw new SpaceSignatureException("Invalid HTTP message signature.");
    }

    private static byte[] Base(string parameters, string authorization, Did audience) =>
        HttpMessageSignatures.Base(parameters, (AuthorizationComponent, authorization), (AudienceComponent, audience.Value));
}

/// <summary>Thrown when the HTTP message signature of a space request is malformed or does not verify.</summary>
public sealed class SpaceSignatureException : AtProtoException
{
    /// <summary>Creates a new exception with the given message.</summary>
    /// <param name="message">A description of what went wrong.</param>
    public SpaceSignatureException(string message) : base(message)
    {
    }

    /// <summary>Creates a new exception with the given message and cause.</summary>
    /// <param name="message">A description of what went wrong.</param>
    /// <param name="innerException">The underlying cause.</param>
    public SpaceSignatureException(string message, Exception innerException) : base(message, innerException)
    {
    }
}
