using System.Security.Cryptography;
using ATProtoNet.Crypto;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>The shared secret behind a commit or record MAC. Cases from the reference implementation's <c>kem.test.ts</c>.</summary>
public sealed class SpaceKemTests : IDisposable
{
    private readonly AtProtoKey _author = AtProtoCrypto.GenerateP256Key();

    public void Dispose() => _author.Dispose();

    [Fact]
    public void Decapsulate_HpkeVector_MatchesItsSecretExport()
    {
        // The keys are from the export-only DHKEM(P-256, HKDF-SHA256) entry of the HPKE test vectors
        // (github.com/cfrg/draft-irtf-cfrg-hpke): enc is the syncer's key share, skRm the author's key. The
        // expected secret, for info "atproto-mac" and an empty exporter context, is the reference
        // implementation's, which computed it with Go's crypto/hpke.
        var enc = Convert.FromHexString("04d804370b7e24b94749eb1dc8df6d4d4a5d75f9effad01739ebcad5c54a40d57aaa8b4190fc124dbde2e4f1e1d1b012a3bc4038157dc29b55533a932306d8d38d");
        using var author = new AtProtoKey(
            ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = Convert.FromHexString("62c3868357a464f8461d03aa0182c7cebcde841036aea7230ddc7339f1088346"),
            }),
            KeyCurve.P256);

        var secret = SpaceKem.Decapsulate(author, AtProtoCrypto.FormatDidKey(enc, KeyCurve.P256));

        Assert.Equal("2060e0558d1b34c10086bc137f849bb79ba59fcdc30544418e35c9cd301f0d0d", Convert.ToHexStringLower(secret));
    }

    [Fact]
    public void Encapsulate_TheSecret_IsTheOneTheAuthorDecapsulates()
    {
        var (keyShare, secret) = SpaceKem.Encapsulate(_author.ToDidKey());

        Assert.Equal(32, secret.Length);
        Assert.StartsWith("did:key:zDn", keyShare, StringComparison.Ordinal);
        Assert.Equal(secret, SpaceKem.Decapsulate(_author, keyShare));
    }

    [Fact]
    public void Encapsulate_Twice_SharesNothing()
    {
        var first = SpaceKem.Encapsulate(_author.ToDidKey());
        var second = SpaceKem.Encapsulate(_author.ToDidKey());

        Assert.NotEqual(first.KeyShare, second.KeyShare);
        Assert.NotEqual(first.SharedSecret, second.SharedSecret);
    }

    [Fact]
    public void Decapsulate_UnderAnotherAuthorsKey_YieldsAnotherSecret()
    {
        using var other = AtProtoCrypto.GenerateP256Key();
        var (keyShare, secret) = SpaceKem.Encapsulate(_author.ToDidKey());

        Assert.NotEqual(secret, SpaceKem.Decapsulate(other, keyShare));
    }

    [Theory]
    [InlineData("did:key:zQ3shUAFRuXMv1vipFqLoFXTZhmEwwva1mQ4R4iXqF3882H8U")] // K-256
    [InlineData("did:key:nope")]
    [InlineData("did:plc:z72i7hdynmk6r22z27h6tvur")]
    public void EncapsulateAndDecapsulate_AKeyThatIsNotAP256DidKey_Throws(string didKey)
    {
        Assert.Throws<FormatException>(() => SpaceKem.Encapsulate(didKey));
        Assert.Throws<FormatException>(() => SpaceKem.Decapsulate(_author, didKey));
    }
}
