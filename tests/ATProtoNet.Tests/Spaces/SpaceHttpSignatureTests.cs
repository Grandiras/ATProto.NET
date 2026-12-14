using System.Numerics;
using System.Text;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The HTTP message signature that binds a space credential to its holder's key and to one audience
/// (RFC 9421, tag <c>atproto-space-credential</c>).
/// </summary>
/// <remarks>
/// The pinned signatures are RFC 6979 ones by a fixed key, SHA-256("atproto.net space vector key 1"), over
/// signature bases written out by hand. The negative tests are the reference implementation's own cases
/// (<c>http-signature.test.ts</c>), plus the checks this SDK makes beyond it, which are marked.
/// </remarks>
public class SpaceHttpSignatureTests
{
    private const string KeyId = "did:key:zDnaehpewypegZXBqk8rh1EGpfU5c2vmdP6bXvg7sE2B2XiCW";
    private const string K256KeyId = "did:key:zQ3shUAFRuXMv1vipFqLoFXTZhmEwwva1mQ4R4iXqF3882H8U";

    private const string Token =
        "eyJhbGciOiJFUzI1NiIsInR5cCI6ImF0cHJvdG8tc3BhY2UtY3JlZGVudGlhbCtqd3QiLCJraWQiOiIjYXRwcm90byJ9.eyJzdWIiOiJhdDpzcGFjZS9kaWQ6cGxjOmF1dGhvcml0eS9jb20uZXhhbXBsZS5mb3J1bS9kZWZhdWx0In0.c2ln";

    private const string Authorization = $"Atproto-Space-Credential {Token}";
    private const string Components = "(\"authorization\" \"atproto-space-audience\")";
    private const string Tag = ";tag=\"atproto-space-credential\"";
    private const string Input = $"sig={Components}{Tag}";
    private const string Signature = "sig=:2sZzVrKPDuob7RX69h+oawbmGodHB/ZRsnAG0ZImt6MbqzEN8Fj+9mIVH6nvEdp4Ob/6fo8OBYnvKdRKJj+h+w==:";

    private static readonly Did Audience = Did.Parse("did:plc:repoowner");

    private static void Verify(
        string input = Input, string signature = Signature, string authorization = Authorization, string? audience = null, string keyId = KeyId) =>
        SpaceHttpSignature.VerifyRequest(authorization, audience is null ? Audience : Did.Parse(audience), input, signature, keyId);

    private static string AssertRefused(Action verify) => Assert.Throws<SpaceSignatureException>(verify).Message;

    private static byte[] Decode(string signatureHeader) => Convert.FromBase64String(signatureHeader["sig=:".Length..^1]);

    // Signs a request under these parameters, as another implementation might.
    private static (string Input, string Signature) SignedWith(AtProtoKey key, string parameters, string label = "sig") =>
        ($"{label}={parameters}",
         $"{label}=:{Convert.ToBase64String(key.Sign(Encoding.ASCII.GetBytes($"\"authorization\": {Authorization}\n\"atproto-space-audience\": {Audience}\n\"@signature-params\": {parameters}")))}:");

    // ── What verifies ────────────────────────────────────────────

    [Fact]
    public void VerifyRequest_TheVector_Verifies() => Verify();

    [Fact]
    public void VerifyRequest_AHighSSignature_IsAccepted() =>
        // The low-S rule is for content-addressed data: "verifiers MUST accept both".
        Verify(signature: "sig=:2sZzVrKPDuob7RX69h+oawbmGodHB/ZRsnAG0ZImt6PkVM7xD6cBCp3q4FYQ7iWHgycALxgJmPsEj/Z41iODVg==:");

    [Fact]
    public void VerifyRequest_AnySpellingOfTheScheme_IsCoveredAsItWasSent()
    {
        const string lowerCase = $"atproto-space-credential {Token}";

        Verify(authorization: lowerCase, signature: "sig=:Xam7QreWBEq80dbG0+Blng+qlzPab7zrRJ4LsM9jfltod48+v9AGxQN/zSzYG9MAnfp01cyKCNke0D+s+Q/4bg==:");
        // No case normalization: the signature over one spelling does not cover the other.
        AssertRefused(() => Verify(authorization: lowerCase));
    }

    [Fact]
    public void VerifyRequest_EveryParameterType_IsSignedInItsCanonicalForm()
    {
        // created (integer), nonce (string with escapes), flag (boolean), b (bytes), d (decimal) and t (token),
        // with a spelling that only its canonical form undoes. The signature is found under any label.
        Verify(
            $"other=(\"authorization\");keyid=\"other\", renamed=( \"authorization\"   \"atproto-space-audience\" ); created=1618884473;alg=\"ecdsa-p256-sha256\"; keyid=\"{KeyId}\";nonce=\"a\\\"b\\\\c\";flag=?1;b=:YWJj:;d=1.50;t=tok;tag=\"atproto-space-credential\"",
            "other=:YWJj:,  renamed=:RW4XQMmPrq3BY2+cSu6YwiUnuMGobjaCKbnJxl02swFUQLtofGLMXPDKqspY6CSFMSP0EWU1EQPZ7tRwgSuZSQ==:");
    }

    [Fact]
    public void VerifyRequest_WhitespaceAroundTheCoveredValue_IsIgnored() => Verify(authorization: $" {Authorization}  ");

    [Fact]
    public void VerifyRequest_TheSameSignatureAgain_StillVerifies()
    {
        // Replay against the same audience is allowed: it is how a syncer may reuse one per host.
        for (var i = 0; i < 3; i++)
            Verify();
    }

    // ── What this SDK signs ──────────────────────────────────────

    [Fact]
    public void SignRequest_SignsTheProtocolsSignatureBase()
    {
        using var key = AtProtoCrypto.GenerateP256Key();

        var signed = SpaceHttpSignature.SignRequest(key, Authorization, Audience);

        Assert.Equal(Input, signed.SignatureInput);
        Assert.StartsWith("sig=:", signed.Signature, StringComparison.Ordinal);
        Assert.Equal(64, Decode(signed.Signature).Length);

        // RFC 9421 lines joined by LF, no trailing LF.
        var signatureBase = $"\"authorization\": {Authorization}\n\"atproto-space-audience\": did:plc:repoowner\n\"@signature-params\": {Components}{Tag}";
        Assert.True(AtProtoCrypto.VerifySignature(key.ToDidKey(), Encoding.UTF8.GetBytes(signatureBase), Decode(signed.Signature)));
        Verify(signed.SignatureInput, signed.Signature, keyId: key.ToDidKey());
    }

    [Fact]
    public void SignRequest_WithAKeyThatIsNotP256_Throws()
    {
        using var key = AtProtoCrypto.GenerateK256Key();

        Assert.Throws<ArgumentException>(() => SpaceHttpSignature.SignRequest(key, Authorization, Audience));
    }

    // ── What is refused ──────────────────────────────────────────

    [Fact]
    public void VerifyRequest_ForAnotherCredentialAudienceOrKey_IsRefused()
    {
        using var other = AtProtoCrypto.GenerateP256Key();

        AssertRefused(() => Verify(authorization: Authorization + "-changed"));
        AssertRefused(() => Verify(authorization: "Atproto-Space-Credential another.credential.jwt"));
        AssertRefused(() => Verify(audience: "did:plc:someoneelse"));
        AssertRefused(() => Verify(keyId: other.ToDidKey()));
    }

    [Theory]
    [InlineData(K256KeyId)]
    [InlineData("did:key:nope")]
    [InlineData("did:plc:repoowner")]
    public void VerifyRequest_AgainstAKeyThatIsNotAP256DidKey_IsRefused(string keyId) =>
        Assert.Contains("P-256", AssertRefused(() => Verify(keyId: keyId)), StringComparison.Ordinal);

    [Theory]
    [InlineData("(\"atproto-space-audience\")")]
    [InlineData("(\"authorization\")")] // signed over the credential alone, the audience is anyone's to set
    [InlineData("(\"atproto-space-audience\" \"authorization\")")]
    [InlineData("(\"authorization\" \"atproto-space-audience\" \"content-type\")")]
    [InlineData("(\"authorization\" \"authorization\" \"atproto-space-audience\")")]
    [InlineData("(\"authorization\";sf \"atproto-space-audience\")")]
    [InlineData("(authorization \"atproto-space-audience\")")]
    [InlineData("(\"Authorization\" \"atproto-space-audience\")")]
    [InlineData("(\"@method\" \"atproto-space-audience\")")]
    [InlineData("()")]
    public void VerifyRequest_OtherComponents_AreRefused(string components) =>
        Assert.Contains("must cover exactly", AssertRefused(() => Verify($"sig={components}{Tag}")), StringComparison.Ordinal);

    [Theory]
    [InlineData("")]
    [InlineData(";tag=\"other\"")]
    [InlineData(";tag=atproto-space-credential")] // a token is not the string
    [InlineData(";tag=\"Atproto-Space-Credential\"")]
    public void VerifyRequest_WithoutTheTag_IsRefused(string parameters)
    {
        // Signed as given, so that nothing but the tag is at fault.
        using var key = AtProtoCrypto.GenerateP256Key();
        var (input, signature) = SignedWith(key, Components + parameters);

        AssertRefused(() => Verify(input, signature, keyId: key.ToDidKey()));
    }

    [Theory]
    [InlineData(";alg=\"ecdsa-p384-sha384\"")]
    [InlineData(";alg=\"ed25519\"")]
    [InlineData(";alg=ecdsa-p256-sha256")] // a token is not the string
    [InlineData(";alg")]
    [InlineData($";keyid=\"{K256KeyId}\"")]
    [InlineData(";keyid=1")]
    [InlineData(";keyid")]
    [InlineData(";keyid=tok")]
    public void VerifyRequest_AnAlgorithmOrKeyThatIsNotTheCredentials_IsRefusedHoweverItIsSigned(string parameter)
    {
        using var key = AtProtoCrypto.GenerateP256Key();
        var (input, signature) = SignedWith(key, Components + Tag + parameter);

        AssertRefused(() => Verify(input, signature, keyId: key.ToDidKey()));
    }

    [Theory]
    [InlineData(";alg=\"ecdsa-p256-sha256\"")]
    [InlineData(";created=1618884473")]
    public void VerifyRequest_AParameterAddedAfterSigning_IsRefused(string parameter) =>
        AssertRefused(() => Verify(Input + parameter));

    [Theory]
    [InlineData("sig=(\"authorization\"")]
    [InlineData("")]
    [InlineData("sig")]
    [InlineData("sig=1;tag=\"atproto-space-credential\"")]
    [InlineData("sig=\"authorization\";tag=\"atproto-space-credential\"")]
    [InlineData($"other={Components}{Tag}")] // tagged, but there is no signature under its label
    public void VerifyRequest_AMalformedInput_IsRefused(string input) => AssertRefused(() => Verify(input));

    [Theory]
    [InlineData("")]
    [InlineData("not-a-byte-sequence")]
    [InlineData("sig=not-a-byte-sequence")]
    [InlineData("sig=:YWJj:")]   // 3 bytes
    [InlineData("sig=:!!!:")]    // not base64
    [InlineData("sig=1")]
    [InlineData("other=:YWJj:")]
    [InlineData("sig=:YWJj:;x=1")]
    [InlineData("sig=(:YWJj:)")]
    public void VerifyRequest_AMalformedSignature_IsRefused(string signature) => AssertRefused(() => Verify(signature: signature));

    [Fact]
    public void VerifyRequest_TheSignatureInAnotherEncoding_IsRefused()
    {
        var compact = Decode(Signature);

        AssertRefused(() => Verify(signature: $"sig=:{Convert.ToBase64String(Der(compact))}:"));
        AssertRefused(() => Verify(signature: $"sig=:{Convert.ToBase64String([.. compact, 0])}:"));
        AssertRefused(() => Verify(signature: $"sig=:{Convert.ToBase64String(compact[..63])}:"));
        AssertRefused(() => Verify(signature: $"sig=:{Convert.ToBase64String(compact)}:;x"));
    }

    [Fact]
    public void VerifyRequest_ScalarsOutOfRange_AreRefusedNotFaulted()
    {
        var order = BigInteger.Parse("0ffffffff00000000ffffffffffffffffbce6faada7179e84f3b9cac2fc632551", System.Globalization.NumberStyles.HexNumber)
            .ToByteArray(isUnsigned: true, isBigEndian: true);
        var r = Decode(Signature)[..32];

        foreach (var bytes in new byte[][] { new byte[64], [.. Enumerable.Repeat((byte)0xff, 64)], [.. r, .. new byte[32]], [.. r, .. order], [.. order, .. r] })
            AssertRefused(() => Verify(signature: $"sig=:{Convert.ToBase64String(bytes)}:"));
    }

    [Fact]
    public void VerifyRequest_TwoSignaturesWithTheTag_AreRefused()
    {
        // Under labels of their own, whichever of the two would verify.
        AssertRefused(() => Verify($"{Input}, other={Components}{Tag}", $"{Signature}, other=:YWJj:"));
        AssertRefused(() => Verify($"other={Components}{Tag}, {Input}", $"other=:YWJj:, {Signature}"));
    }

    // ── Beyond the reference ─────────────────────────────────────

    [Fact]
    public void VerifyRequest_ALabelRepeated_IsRefused()
    {
        // RFC 8941 lets the last of a repeated key win; across several field lines that is ambiguous, so
        // the SDK refuses it where the reference takes the last.
        AssertRefused(() => Verify($"{Input}, {Input}"));
        AssertRefused(() => Verify(signature: $"{Signature}, {Signature}"));
    }

    // The DER SEQUENCE of two INTEGERs a verifier that takes DER would read this r || s as.
    private static byte[] Der(byte[] compact)
    {
        static byte[] Integer(ReadOnlySpan<byte> value)
        {
            var trimmed = value.TrimStart((byte)0);
            var body = trimmed.Length > 0 && (trimmed[0] & 0x80) != 0 ? [0, .. trimmed] : trimmed.ToArray();
            return [0x02, (byte)body.Length, .. body];
        }

        var content = Integer(compact.AsSpan(0, 32)).Concat(Integer(compact.AsSpan(32))).ToArray();
        return [0x30, (byte)content.Length, .. content];
    }
}
