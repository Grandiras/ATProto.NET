using System.Security.Cryptography;
using System.Text.Json;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// Agreement with the reference implementation, over what it produced from fixed keys
/// (<c>Spaces/TestData/space-vectors.json</c>): each side must accept the other's output byte for byte.
/// </summary>
public class SpaceVectorTests
{
    private static readonly JsonElement Vectors = JsonDocument.Parse(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Spaces", "TestData", "space-vectors.json"))).RootElement;

    private static string Text(JsonElement vector, params string[] path) => path.Aggregate(vector, (e, name) => e.GetProperty(name)).GetString()!;

    private static Func<string, string?> Headers(JsonElement vector) =>
        name => vector.GetProperty("headers").TryGetProperty(name.ToLowerInvariant(), out var value) ? value.GetString() : null;

    private static readonly string KeyShare = Text(Vectors, "kem", "keyShare");
    private static readonly byte[] SharedSecret = Vectors.GetProperty("kem").GetProperty("sharedSecret").GetBytesFromBase64();

    [Fact]
    public void VerifyRequest_TheReferencesSignature_Verifies()
    {
        var signature = Vectors.GetProperty("signature");

        SpaceHttpSignature.VerifyRequest(
            Text(signature, "headers", "authorization"),
            Did.Parse(Text(signature, "headers", "atproto-space-audience")),
            Text(signature, "headers", "signature-input"),
            Text(signature, "headers", "signature"),
            Text(signature, "key"));
    }

    [Fact]
    public void Decapsulate_TheReferencesKeyShare_YieldsItsSecret()
    {
        using var author = new AtProtoKey(
            ECDsa.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = Vectors.GetProperty("kem").GetProperty("authorPrivateKey").GetBytesFromBase64(),
            }),
            KeyCurve.P256);

        Assert.Equal(SharedSecret, SpaceKem.Decapsulate(author, KeyShare));
    }

    [Theory]
    [InlineData("repo")]
    [InlineData("emptyRepo")]
    public async Task Repo_TheReferencesArchiveAndMac_AreReadAndReproduced(string name)
    {
        var vector = Vectors.GetProperty(name);
        var star = vector.GetProperty("star").GetBytesFromBase64();
        var expected = vector.GetProperty("commit").Deserialize<SpaceCommit>()!;
        var records = vector.TryGetProperty("records", out var listed) ? listed.EnumerateArray().ToList() : [];

        // Reading what the reference wrote.
        var commit = SpaceMac.VerifyCommit(Headers(vector), KeyShare, SharedSecret);
        var repo = await SpaceRepoStar.ReadAsync(
            new MemoryStream(star), expected.Space, expected.Repo, commit, SpaceRepoStar.DefaultMaxBytes, default);

        Assert.True(expected.Describes(commit));
        Assert.Equal(records.Select(r => (Text(r, "path"), Text(r, "cid"))), repo.Records.Select(r => (r.Path, r.Cid.Value)));
        Assert.All(records.Zip(repo.Records), pair =>
            Assert.True(JsonElement.DeepEquals(pair.First.GetProperty("value"), DagCborDecoder.Decode(pair.Second.Bytes))));

        // Writing the same from the records' values, given in another order.
        var created = records.AsEnumerable().Reverse().Select(r => SpaceRepoRecord.Create(
            Nsid.Parse(Text(r, "path").Split('/')[0]), RecordKey.Parse(Text(r, "path").Split('/')[1]), r.GetProperty("value"))).ToList();
        var ours = SpaceRepoCommit.FromRecords(created.Select(r => (r.Collection, r.Rkey, r.Cid))).ToCommit(expected.Space, expected.Repo, expected.Rev);

        Assert.Equal(star, SpaceRepoStar.Serialize(ours, created));
        AssertHeaders(vector, SpaceMac.CreateHeaders(ours, SpaceMac.ParseRequest(Vectors.GetProperty("macRequests")[0].GetString(), SpaceMacProfile.Commit)!, SharedSecret));
    }

    [Fact]
    public void Record_TheReferencesMac_IsVerifiedAndReproduced()
    {
        var vector = Vectors.GetProperty("record");
        var uri = SpaceRecordUri.Parse(Text(vector, "uri"));
        var cid = Cid.Parse(Text(vector, "cid"));

        SpaceMac.VerifyRecord(uri, cid, Headers(vector), KeyShare, SharedSecret);
        AssertHeaders(vector, SpaceMac.CreateHeaders(uri, cid, SpaceMac.ParseRequest(Vectors.GetProperty("macRequests")[1].GetString(), SpaceMacProfile.Record)!, SharedSecret));
    }

    [Fact]
    public void FormatRequest_EachProfile_IsTheReferencesHeader()
    {
        Assert.Equal(Vectors.GetProperty("macRequests")[0].GetString(), SpaceMac.FormatRequest(SpaceMacProfile.Commit, KeyShare));
        Assert.Equal(Vectors.GetProperty("macRequests")[1].GetString(), SpaceMac.FormatRequest(SpaceMacProfile.Record, KeyShare));
    }

    [Fact]
    public void LtHash_TheReferencesElements_YieldItsStateAndDigest()
    {
        var vector = Vectors.GetProperty("lthash");
        var hash = new LtHash();
        foreach (var element in vector.GetProperty("elements").EnumerateArray())
            hash.Add(element.GetString()!);

        Assert.Equal(vector.GetProperty("state").GetBytesFromBase64(), SHA256.HashData(hash.GetState()));
        Assert.Equal(vector.GetProperty("digest").GetBytesFromBase64(), hash.Digest());
    }

    public static TheoryData<string, string?> Fields() => new(Vectors.GetProperty("fields").EnumerateArray()
        .Select(f => new TheoryDataRow<string, string?>(Text(f, "input"), f.GetProperty("canonical").GetString())));

    [Theory]
    [MemberData(nameof(Fields))]
    public void StructuredFields_Dictionary_IsReadAsTheReferenceReadsIt(string input, string? canonical)
    {
        if (canonical is null)
            Assert.Throws<FormatException>(() => StructuredFields.ParseDictionary(input));
        else
            Assert.Equal(canonical, StructuredFields.Serialize(StructuredFields.ParseDictionary(input)));
    }

    private static void AssertHeaders(JsonElement vector, IReadOnlyDictionary<string, string> headers) =>
        Assert.Equal(
            vector.GetProperty("headers").EnumerateObject().ToDictionary(h => h.Name, h => h.Value.GetString()!),
            headers.ToDictionary(h => h.Key.ToLowerInvariant(), h => h.Value));
}
