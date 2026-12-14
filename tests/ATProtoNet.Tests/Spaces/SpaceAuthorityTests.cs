using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

public class SpaceAuthorityTests
{
    [Fact]
    public void HostAudience_IsTheAuthoritysPds()
    {
        // Both a delegation token and a client attestation name it: "did:example:space_did#atproto_pds".
        Assert.Equal("did:plc:abc123#atproto_pds", SpaceAuthority.HostAudience(Did.Parse("did:plc:abc123")));
        Assert.Equal("did:plc:abc123#atproto_pds", SpaceUri.Parse("at:space/did:plc:abc123/com.example.forum/a").HostAudience);
    }

    [Theory]
    [InlineData("did:web:forum.example.com#atproto_forum", "did:web:forum.example.com", "#atproto_forum")]
    [InlineData("did:plc:abc123", "did:plc:abc123", null)]
    public void ParseServiceIdentifier_SplitsTheFragmentOff(string identifier, string did, string? fragment) =>
        Assert.Equal((Did.Parse(did), fragment), SpaceAuthority.ParseServiceIdentifier(identifier));

    [Theory]
    [InlineData("forum.example.com#atproto_forum")]
    [InlineData("#atproto_forum")]
    [InlineData("")]
    public void ParseServiceIdentifier_WithoutADid_Throws(string identifier) =>
        Assert.Throws<ArgumentException>(() => SpaceAuthority.ParseServiceIdentifier(identifier));
}
