using System.Text.Json;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Memberspace;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Serialization;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The Spaces models follow the SDK's union and extension-data pattern: policies and updates are open
/// unions, <c>applyWrites</c> is closed as its Lexicon says, and object models keep fields they do not
/// declare.
/// </summary>
public class SpaceUnionTests
{
    private static readonly JsonSerializerOptions Options = AtProtoJsonDefaults.Options;

    [Fact]
    public void Policy_FromANewerSchema_ReadsAsUnknownAndIsWrittenBack()
    {
        const string json = """{"$type":"com.example.paidspace.policy","price":5}""";

        var policy = JsonSerializer.Deserialize<SpacePolicy>(json, Options);

        Assert.Equal("com.example.paidspace.policy", Assert.IsType<UnknownSpacePolicy>(policy).Type);
        Assert.Equal(json, JsonSerializer.Serialize(policy, Options));
    }

    [Fact]
    public void KnownPolicy_KeepsFieldsItDoesNotDeclare()
    {
        const string json =
            """{"$type":"com.atproto.managedspace.policy","managingApp":"did:web:app.example.com#forum","since":"2026"}""";

        var policy = Assert.IsType<ManagedspacePolicy>(JsonSerializer.Deserialize<SpacePolicy>(json, Options));

        Assert.Equal("did:web:app.example.com#forum", policy.ManagingApp);
        Assert.Contains("\"since\":\"2026\"", JsonSerializer.Serialize<SpacePolicy>(policy, Options), StringComparison.Ordinal);
    }

    [Fact]
    public void MemberspacePolicy_WithoutItsOptionalFields_TakesTheLexiconsDefaults()
    {
        var policy = Assert.IsType<MemberspacePolicy>(
            JsonSerializer.Deserialize<SpacePolicy>("""{"$type":"com.atproto.memberspace.policy"}""", Options));

        Assert.False(policy.PublicRead || policy.PublicWrite || policy.PublishPolicy || policy.PublishMembers);
        Assert.Null(policy.AllowedApps);
    }

    [Theory]
    [InlineData("""{"$type":"com.atproto.space.notifySpaceUpdate#spaceDeleted"}""", typeof(SpaceDeletedUpdate))]
    [InlineData("""{"$type":"com.atproto.space.notifySpaceUpdate#registrationExpired","spaceRev":"3l6oveex3ii2l"}""", typeof(SpaceRegistrationExpired))]
    [InlineData("""{"$type":"com.atproto.space.defs#repoRemoved","repo":"did:plc:aaaaaaaaaaaaaaaaaaaaaaaa","spaceRev":"3l6oveex3ii2l"}""", typeof(SpaceRepoRemoved))]
    [InlineData("""{"$type":"com.example.defs#later","n":1}""", typeof(UnknownSpaceUpdate))]
    public void Update_RoundTrips(string json, Type type)
    {
        var update = JsonSerializer.Deserialize<SpaceUpdate>(json, Options);

        Assert.IsType(type, update);
        Assert.Equal(json, JsonSerializer.Serialize(update, Options));
    }

    // The Lexicon lists both as required and nullable, so a reader refuses an entry that leaves one out.
    [Fact]
    public void RepoOpEntry_WritesItsNullCids()
    {
        var json = JsonSerializer.Serialize(
            new SpaceRepoOpEntry { Rev = Tid.Parse("3l6oveex3ii2l"), Collection = Nsid.Parse("com.example.n"), Rkey = RecordKey.Parse("a") }, Options);

        Assert.Contains("\"cid\":null", json, StringComparison.Ordinal);
        Assert.Contains("\"prev\":null", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ApplyWritesOperation_WithAnUnknownType_IsRefused()
    {
        // The Lexicon marks `writes` closed.
        const string json = """{"$type":"com.atproto.space.applyWrites#move","collection":"com.example.n","rkey":"a"}""";

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<SpaceWriteOp>(json, Options));
    }

    [Fact]
    public void ApplyWritesOperation_RoundTripsItsDiscriminator()
    {
        var op = new SpaceDeleteOp { Collection = Nsid.Parse("com.example.n"), Rkey = RecordKey.Parse("a") };

        var json = JsonSerializer.Serialize<SpaceWriteOp>(op, Options);

        Assert.StartsWith("""{"$type":"com.atproto.space.applyWrites#delete",""", json, StringComparison.Ordinal);
        Assert.IsType<SpaceDeleteOp>(JsonSerializer.Deserialize<SpaceWriteOp>(json, Options));
    }

    [Fact]
    public void ClosedSpaceUnion_TakesNoRegisteredVariants()
    {
        var ex = Assert.Throws<ArgumentException>(
            () => LexiconTypeRegistry.Instance.RegisterUnionVariant<SpaceWriteOp, RegisteredMove>("com.example.move"));

        Assert.Contains("closed", ex.Message, StringComparison.Ordinal);
        Assert.Empty(LexiconTypeRegistry.Instance.GetUnionVariants(typeof(SpaceWriteOp)));
    }

    [Fact]
    public void SpaceMember_KeepsFieldsItDoesNotDeclare()
    {
        const string json = """{"did":"did:plc:aaaaaaaaaaaaaaaaaaaaaaaa","read":true,"write":false,"role":"moderator"}""";

        var member = JsonSerializer.Deserialize<SpaceMember>(json, Options)!;

        Assert.Equal("moderator", member.ExtensionData!["role"].GetString());
    }

    private sealed class RegisteredMove : SpaceWriteOp;
}
