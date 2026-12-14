using System.Buffers;
using System.Security.Cryptography;
using System.Text.Json;
using ATProtoNet.Auth;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Serialization;

namespace ATProtoNet.Spaces;

/// <summary>The three classes of JWT the permissioned data protocol uses to reach a space.</summary>
/// <remarks>
/// They share a wire shape and differ only in who signs them, who they are addressed to, and
/// how long they live.
/// </remarks>
public enum SpaceTokenType
{
    /// <summary>Minted by a user's PDS, proving an application is acting on that user's behalf. Single-use, 60 seconds, addressed to the space authority.</summary>
    /// <remarks>
    /// It asserts <em>only</em> the user-to-app delegation. Whether the user is a member of the
    /// space is the authority's determination, and the token says nothing about it.
    /// </remarks>
    Delegation,

    /// <summary>Issued by a space authority, in exchange for whatever proof the space requires. Multi-use, ten minutes by default, with no audience — it is presented to every repo host in the space — and bound to the holder's key through its <c>cnf.kid</c> claim.</summary>
    Credential,

    /// <summary>Signed by an application's own client authentication key, proving the application's identity to a space authority. Required only when a space gates on app identity.</summary>
    ClientAttestation,
}

/// <summary>A parsed space token: its header, its claims, and the signing input its signature covers.</summary>
public sealed class SpaceToken
{
    internal SpaceToken(
        SpaceTokenType type,
        string raw,
        string algorithm,
        string? keyId,
        string issuer,
        string subject,
        string? audience,
        string? confirmationKeyId,
        DateTimeOffset issuedAt,
        DateTimeOffset expiresAt,
        string? tokenId,
        byte[] signingInput,
        byte[] signature)
    {
        Type = type;
        Raw = raw;
        Algorithm = algorithm;
        KeyId = keyId;
        Issuer = issuer;
        Subject = subject;
        Audience = audience;
        ConfirmationKeyId = confirmationKeyId;
        IssuedAt = issuedAt;
        ExpiresAt = expiresAt;
        TokenId = tokenId;
        SigningInput = signingInput;
        Signature = signature;
    }

    /// <summary>Which class of token this is.</summary>
    public SpaceTokenType Type { get; }

    /// <summary>The token as it arrived, for presenting on a request.</summary>
    public string Raw { get; }

    /// <summary>The JWT <c>alg</c> — <c>ES256</c> or <c>ES256K</c>.</summary>
    public string Algorithm { get; }

    /// <summary>The JWT <c>kid</c>, naming which of the issuer's keys signed the token.</summary>
    public string? KeyId { get; }

    /// <summary>The <c>iss</c>: the user's DID, the space authority's DID, or a client ID.</summary>
    public string Issuer { get; }

    /// <summary>The <c>sub</c>: the space URI, or the client ID for a client attestation.</summary>
    public string Subject { get; }

    /// <summary>The <c>aud</c>. Absent on a credential, which has many recipients.</summary>
    public string? Audience { get; }

    /// <summary>The <c>cnf.kid</c>: the <c>did:key</c> of the P-256 key a credential is bound to, which signs every request made with it.</summary>
    public string? ConfirmationKeyId { get; }

    /// <summary>The <c>iat</c>.</summary>
    public DateTimeOffset IssuedAt { get; }

    /// <summary>The <c>exp</c>.</summary>
    public DateTimeOffset ExpiresAt { get; }

    /// <summary>The <c>jti</c>, which a single-use token is consumed by and a credential is revoked by.</summary>
    public string? TokenId { get; }

    /// <summary>The bytes the signature covers: <c>{header}.{payload}</c>.</summary>
    public byte[] SigningInput { get; }

    /// <summary>The raw signature bytes.</summary>
    public byte[] Signature { get; }

    /// <summary>Whether the token is expired as of <paramref name="now"/>, allowing for clock skew.</summary>
    /// <param name="now">The instant to check against. Defaults to the current time.</param>
    /// <param name="clockSkew">Tolerance for clock skew. Defaults to <see cref="SpaceTokens.DefaultClockSkew"/>.</param>
    public bool IsExpired(DateTimeOffset? now = null, TimeSpan? clockSkew = null) =>
        (now ?? DateTimeOffset.UtcNow) - (clockSkew ?? SpaceTokens.DefaultClockSkew) >= ExpiresAt;
}

/// <summary>Creates, parses, and verifies the JWTs that gate access to a permissioned space.</summary>
/// <remarks>
/// <para>Reaching a space takes two tokens on two axes. <b>Which user</b> is being acted for is
/// established by a <see cref="SpaceTokenType.Delegation">delegation token</see> minted by that
/// user's PDS. <b>Which application</b> is acting is established by a
/// <see cref="SpaceTokenType.ClientAttestation">client attestation</see> signed by the
/// application itself. They are presented together but signed by different parties and
/// evaluated independently, and the authority exchanges them for a
/// <see cref="SpaceTokenType.Credential">space credential</see>.</para>
/// <para>Most applications do not call this directly —
/// <see cref="SpaceCredentialProvider"/> runs the whole exchange. It is public because a
/// service acting as a space authority, or as a PDS, has to mint and verify these itself.</para>
/// </remarks>
public static class SpaceTokens
{
    /// <summary>The <c>typ</c> header of a delegation token.</summary>
    public const string DelegationType = "atproto-space-delegation+jwt";

    /// <summary>The <c>typ</c> header of a space credential.</summary>
    public const string CredentialType = "atproto-space-credential+jwt";

    /// <summary>The <c>typ</c> header of a client attestation.</summary>
    public const string ClientAttestationType = "atproto-client-attestation+jwt";

    /// <summary>Default lifetime of a delegation token and a client attestation.</summary>
    public static readonly TimeSpan DefaultShortLifetime = TimeSpan.FromSeconds(60);

    /// <summary>Default lifetime of a space credential.</summary>
    public static readonly TimeSpan DefaultCredentialLifetime = TimeSpan.FromMinutes(10);

    /// <summary>The longest lifetime a space credential may have: an issuer will not mint a longer one, and a verifier refuses one.</summary>
    public static readonly TimeSpan MaxCredentialLifetime = TimeSpan.FromHours(1);

    /// <summary>Tolerance applied to expiry checks.</summary>
    public static readonly TimeSpan DefaultClockSkew = TimeSpan.FromSeconds(5);

    /// <summary>Returns the <c>typ</c> header value for a token type.</summary>
    /// <param name="type">The token type.</param>
    public static string TypeHeader(SpaceTokenType type) => type switch
    {
        SpaceTokenType.Delegation => DelegationType,
        SpaceTokenType.Credential => CredentialType,
        SpaceTokenType.ClientAttestation => ClientAttestationType,
        _ => throw new ArgumentOutOfRangeException(nameof(type)),
    };

    /// <summary>Mints a space token.</summary>
    /// <param name="type">Which class of token to create.</param>
    /// <param name="issuer">The <c>iss</c>: a DID, or a client ID for a client attestation.</param>
    /// <param name="subject">The <c>sub</c>: the space URI, or the client ID for a client attestation.</param>
    /// <param name="signingKey">The issuer's signing key.</param>
    /// <param name="audience">
    /// The <c>aud</c>. Required for a delegation token and a client attestation, and rejected
    /// for a credential, which is presented to many hosts.
    /// </param>
    /// <param name="confirmationKeyId">
    /// The <c>did:key</c> of the P-256 key to bind a credential to, copied into <c>cnf.kid</c>.
    /// Required for a credential.
    /// </param>
    /// <param name="lifetime">
    /// Token lifetime. Defaults to the type's standard lifetime; a credential's may not exceed
    /// <see cref="MaxCredentialLifetime"/>.
    /// </param>
    /// <param name="keyId">
    /// The <c>kid</c> of a client attestation: the signing key's id in the client's JWKS. The other
    /// token types always name <c>#atproto</c>.
    /// </param>
    /// <exception cref="ArgumentException">Thrown when a claim required by the token type is missing, or one it does not have is given.</exception>
    public static string Create(
        SpaceTokenType type,
        string issuer,
        string subject,
        AtProtoKey signingKey,
        string? audience = null,
        string? confirmationKeyId = null,
        TimeSpan? lifetime = null,
        string? keyId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(signingKey);

        var requiresAudience = type is SpaceTokenType.Delegation or SpaceTokenType.ClientAttestation;
        if (requiresAudience && string.IsNullOrEmpty(audience))
            throw new ArgumentException($"A {type} token requires an audience.", nameof(audience));
        if (type == SpaceTokenType.Credential && audience is not null)
            throw new ArgumentException("A space credential has no audience: it is presented to many hosts.", nameof(audience));

        if (type == SpaceTokenType.Credential && !Did.TryParse(confirmationKeyId, out _))
        {
            throw new ArgumentException(
                "A space credential must be bound to its holder's key; supply the key's did:key.",
                nameof(confirmationKeyId));
        }

        if (type == SpaceTokenType.ClientAttestation && !string.Equals(issuer, subject, StringComparison.Ordinal))
        {
            throw new ArgumentException(
                "A client attestation's issuer and subject must both be the client ID.", nameof(subject));
        }

        var now = DateTimeOffset.UtcNow;
        var expiry = lifetime ?? (type == SpaceTokenType.Credential
            ? DefaultCredentialLifetime
            : DefaultShortLifetime);

        if (type == SpaceTokenType.Credential && (expiry <= TimeSpan.Zero || expiry > MaxCredentialLifetime))
        {
            throw new ArgumentOutOfRangeException(
                nameof(lifetime), expiry, $"A space credential lasts more than zero and at most {MaxCredentialLifetime}.");
        }

        // A client attestation's key comes from the client's own JWKS, so it has no default kid.
        var kid = type == SpaceTokenType.ClientAttestation ? keyId : DidDocument.SigningKeyId;
        var header = Jwt.EncodeHeader(TypeHeader(type), signingKey.Curve, kid);

        var payload = new ArrayBufferWriter<byte>(512);
        using (var writer = new Utf8JsonWriter(payload))
        {
            writer.WriteStartObject();
            writer.WriteString("iss"u8, issuer);
            writer.WriteString("sub"u8, subject);

            if (!string.IsNullOrEmpty(audience))
                writer.WriteString("aud"u8, audience);

            if (!string.IsNullOrEmpty(confirmationKeyId))
            {
                writer.WriteStartObject("cnf"u8);
                writer.WriteString("kid"u8, confirmationKeyId);
                writer.WriteEndObject();
            }

            writer.WriteNumber("iat"u8, now.ToUnixTimeSeconds());
            writer.WriteNumber("exp"u8, now.Add(expiry).ToUnixTimeSeconds());
            Jwt.WriteTokenId(writer);
            writer.WriteEndObject();
        }

        return Jwt.Sign(header, payload.WrittenSpan, signingKey);
    }

    /// <summary>Parses and structurally validates a space token, without checking its signature.</summary>
    /// <param name="type">The token class the caller expects.</param>
    /// <param name="jwt">The encoded token.</param>
    /// <exception cref="SpaceTokenException">Thrown when the token is malformed or is not of the expected class.</exception>
    /// <remarks>
    /// This is as far as verification can go for a client attestation, whose key comes from the
    /// client's published JWKS rather than a DID document.
    /// </remarks>
    public static SpaceToken Parse(SpaceTokenType type, string jwt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jwt);

        if (!Jwt.TryDecode(jwt, out var decoded, out var error))
            throw new SpaceTokenException($"Malformed token: {error}.");

        var (header, payload, signingInput, signature) = decoded;

        var expectedType = TypeHeader(type);
        var actualType = header.GetStringOrNull("typ");
        if (!string.Equals(actualType, expectedType, StringComparison.Ordinal))
        {
            throw new SpaceTokenException(
                $"Wrong token type: expected \"{expectedType}\", got \"{actualType ?? "(none)"}\".");
        }

        var algorithm = header.GetStringOrNull("alg")
            ?? throw new SpaceTokenException("Token is missing its \"alg\" header.");
        var issuer = payload.GetStringOrNull("iss")
            ?? throw new SpaceTokenException("Token is missing its \"iss\" claim.");
        var subject = payload.GetStringOrNull("sub")
            ?? throw new SpaceTokenException("Token is missing its \"sub\" claim.");

        if (!payload.TryGetNumericDate("exp", out var exp))
            throw new SpaceTokenException("Token's \"exp\" claim is not a valid time.");
        if (exp is not { } expiresAt)
            throw new SpaceTokenException("Token is missing its \"exp\" claim.");

        var audience = payload.GetStringOrNull("aud");
        if (type is SpaceTokenType.Delegation or SpaceTokenType.ClientAttestation && audience is null)
            throw new SpaceTokenException("Token is missing its \"aud\" claim.");

        string? keyId = null;
        if (payload.TryGetProperty("cnf", out var cnf) && cnf.ValueKind == JsonValueKind.Object)
            keyId = cnf.GetStringOrNull("kid");

        if (type == SpaceTokenType.Credential && !Did.TryParse(keyId, out _))
            throw new SpaceTokenException("A space credential must carry a \"cnf.kid\" claim naming its key.");

        // Every token has one: a single-use token is consumed by it, a credential revoked by it.
        var tokenId = Jwt.RequireTokenId(payload, $"{type} token", message => new SpaceTokenException(message));

        if (type == SpaceTokenType.ClientAttestation && !string.Equals(issuer, subject, StringComparison.Ordinal))
            throw new SpaceTokenException("A client attestation's \"iss\" and \"sub\" must both be the client ID.");

        if (!payload.TryGetNumericDate("iat", out var issuedAt))
            throw new SpaceTokenException("Token's \"iat\" claim is not a valid time.");

        if (type == SpaceTokenType.Credential)
        {
            if (issuedAt is not { } issued)
                throw new SpaceTokenException("A space credential is missing its \"iat\" claim.");
            if (expiresAt <= issued || expiresAt - issued > MaxCredentialLifetime)
                throw new SpaceTokenException($"A space credential must expire after it was issued and within {MaxCredentialLifetime} of it.");
        }

        return new SpaceToken(
            type,
            jwt,
            algorithm,
            header.GetStringOrNull("kid"),
            issuer,
            subject,
            audience,
            keyId,
            issuedAt ?? DateTimeOffset.MinValue,
            expiresAt,
            tokenId,
            signingInput,
            signature);
    }

    /// <summary>Checks a parsed token's expiry and the claims the caller pins, and verifies its signature against the issuer's key.</summary>
    /// <param name="token">A token from <see cref="Parse"/>, whose <c>iss</c> and <c>kid</c> name the key to check.</param>
    /// <param name="issuerDidKey">The issuer's signing key as a <c>did:key</c> string.</param>
    /// <param name="expectedAudience">The audience this service answers to, or <see langword="null"/> to skip the check.</param>
    /// <param name="expectedSubject">The space the token must name, or <see langword="null"/> to skip the check.</param>
    /// <param name="now">The instant to evaluate expiry against. Defaults to the current time.</param>
    /// <returns><paramref name="token"/>, once every check has passed.</returns>
    /// <exception cref="SpaceTokenException">Thrown when any check fails.</exception>
    public static SpaceToken Verify(
        SpaceToken token,
        string issuerDidKey,
        string? expectedAudience = null,
        SpaceUri? expectedSubject = null,
        DateTimeOffset? now = null)
    {
        ArgumentNullException.ThrowIfNull(token);
        ArgumentException.ThrowIfNullOrWhiteSpace(issuerDidKey);

        if (token.IsExpired(now))
            throw new SpaceTokenException("Token is expired.");

        if (token.Type == SpaceTokenType.Credential &&
            token.IssuedAt > (now ?? DateTimeOffset.UtcNow) + DefaultClockSkew)
        {
            throw new SpaceTokenException("The space credential was issued in the future.");
        }

        if (expectedAudience is not null &&
            !string.Equals(token.Audience, expectedAudience, StringComparison.Ordinal))
        {
            throw new SpaceTokenException("Token audience does not match this service.");
        }

        if (expectedSubject is not null &&
            !string.Equals(token.Subject, expectedSubject.Value, StringComparison.Ordinal))
        {
            throw new SpaceTokenException("Token subject does not match the requested space.");
        }

        bool valid;
        try
        {
            valid = AtProtoCrypto.VerifySignature(issuerDidKey, token.SigningInput, token.Signature);
        }
        catch (Exception ex) when (ex is ArgumentException or FormatException or CryptographicException)
        {
            throw new SpaceTokenException($"Could not verify token signature: {ex.Message}", ex) { IsSignatureFailure = true };
        }

        return valid ? token : throw new SpaceTokenException("Invalid token signature.") { IsSignatureFailure = true };
    }
}

/// <summary>Thrown when a space token is malformed, expired, or fails verification.</summary>
public sealed class SpaceTokenException : AtProtoException
{
    /// <summary>Creates a new exception with the given message.</summary>
    /// <param name="message">A description of what went wrong.</param>
    public SpaceTokenException(string message) : base(message)
    {
    }

    /// <summary>Creates a new exception with the given message and cause.</summary>
    /// <param name="message">A description of what went wrong.</param>
    /// <param name="innerException">The underlying cause.</param>
    public SpaceTokenException(string message, Exception innerException) : base(message, innerException)
    {
    }

    // Whether the token failed on its signature, the one failure a key refreshed from the issuer's DID
    // document can change.
    internal bool IsSignatureFailure { get; init; }
}
