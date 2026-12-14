using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Server.Authentication;
using ATProtoNet.Server.Spaces;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;

namespace ATProtoNet.Tests.Server.Spaces;

/// <summary>
/// The <c>kid</c> of a delegation token and of a space credential, which proposal 0016 says MUST
/// be <c>#atproto</c>: anything else is refused, a missing one is not guessed at, and neither costs
/// a refetch of the issuer's document.
/// </summary>
public class SpaceTokenKeyIdTests
{
    private static readonly Did Issuer = Did.Parse("did:plc:bbbbbbbbbbbbbbbbbbbbbbbb");
    private static readonly SpaceUri Space = SpaceUri.Parse($"at:space/{Issuer}/com.atmoboards.forum/default");

    public static TheoryData<SpaceTokenType, string?, bool> KeyIds()
    {
        var data = new TheoryData<SpaceTokenType, string?, bool>();
        foreach (var type in new[] { SpaceTokenType.Delegation, SpaceTokenType.Credential })
        {
            data.Add(type, "#atproto", true);
            foreach (var kid in new[] { null, "", "atproto", "#atproto_space", "#atproto_kem", $"{Issuer}#atproto" })
                data.Add(type, kid, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KeyIds))]
    public async Task VerifyAsync_Kid_MustNameTheAccountsSigningKey(SpaceTokenType type, string? kid, bool accepted)
    {
        using var key = AtProtoCrypto.GenerateP256Key();
        var resolver = new StubDidResolver().PublishAccount(Issuer, key, kemKey: key);
        var delegation = type == SpaceTokenType.Delegation;
        var now = DateTimeOffset.UtcNow;

        var header = new Dictionary<string, object> { ["typ"] = SpaceTokens.TypeHeader(type), ["alg"] = "ES256" };
        if (kid is not null)
            header["kid"] = kid;
        var payload = new Dictionary<string, object>
        {
            ["iss"] = Issuer.Value,
            ["sub"] = Space.Value,
            ["iat"] = now.ToUnixTimeSeconds(),
            ["exp"] = now.AddSeconds(60).ToUnixTimeSeconds(),
            ["jti"] = Guid.NewGuid().ToString("N"),
        };
        if (delegation)
            payload["aud"] = Space.HostAudience;
        else
            payload["cnf"] = new Dictionary<string, string> { ["kid"] = TestHolder.KeyId };
        var jwt = TestJws.Mint(header, payload, input => key.Sign(input));

        Task Verify() => delegation
            ? new SpaceDelegationTokenVerifier(resolver, new InMemoryJtiReplayStore()).VerifyAsync(jwt, Space)
            : new SpaceCredentialVerifier(resolver).VerifyAsync(jwt, Space);

        if (accepted)
        {
            await Verify();
            return;
        }

        var ex = await Assert.ThrowsAsync<SpaceVerificationException>(Verify);
        Assert.Equal(delegation ? SpaceErrors.InvalidDelegationToken : SpaceErrors.NotAuthorized, ex.Error);
        Assert.Contains("kid", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, resolver.Refreshes);
    }
}
