using System.Security.Cryptography;
using System.Text;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The MACs of commits and records: what a syncer asks for, what a host answers and what the syncer
/// accepts. Cases from the reference implementation's <c>mac.test.ts</c>.
/// </summary>
public class SpaceMacTests
{
    private const string KeyShare = "did:key:zDnaehpewypegZXBqk8rh1EGpfU5c2vmdP6bXvg7sE2B2XiCW";
    private const string OtherKeyShare = "did:key:zDnaerx9CtbPJ1q36T5Ln5wYt3MQYeGRG5ehnPAmxcf5mDZpv";
    private const string CommitParameters = $"(\"atproto-space-commit\";sf);keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"";
    private const string RecordParameters = $"(\"atproto-space-record\";sf);keyid=\"{KeyShare}\";tag=\"atproto-space-record\"";
    private const string Space = "at:space/did:example:space/app.bsky.group/test";

    private const string CoveredCommit =
        $"ver=1, repo=\"did:example:alice\", space=\"{Space}\", rev=\"3kbcq3p7ad22b\", data=:AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=:";

    // The CIDs of {"text": "hello"} and {"text": "world"}.
    private static readonly Cid Hello = Cid.Parse("bafyreidefdycgbfy3oglcb6ism3eqhyp5llsrpzxjsuac2gsy4mtrtx244");
    private static readonly Cid World = Cid.Parse("bafyreidpw4cbv6gr4ukh33z23pvvrpr3wi4gnpmi4doamlsl3sa4rgri2a");

    private static readonly SpaceRecordUri RecordUri = SpaceRecordUri.Parse($"{Space}/did:example:alice/app.bsky.feed.post/1");

    private static readonly SpaceCommit Commit = new()
    {
        Ver = 1,
        Repo = Did.Parse("did:example:alice"),
        Space = SpaceUri.Parse(Space),
        Rev = Tid.Parse("3kbcq3p7ad22b"),
        Data = Enumerable.Repeat((byte)1, 32).ToArray(),
    };

    private static readonly byte[] Secret = SHA256.HashData("a shared secret"u8);

    // The MAC over a header under these parameters, as any implementation of RFC 9421 computes it.
    private static string Hmac(string profile, string covered, string parameters) =>
        Convert.ToBase64String(HMACSHA256.HashData(Secret, Encoding.ASCII.GetBytes($"\"{profile}\";sf: {covered}\n\"@signature-params\": {parameters}")));

    // A response MAC'd by another implementation, as its headers.
    private static Dictionary<string, string?> Response(string parameters = CommitParameters, string covered = CoveredCommit, string label = "mac") => new()
    {
        ["atproto-space-commit"] = covered,
        ["Signature-Input"] = $"{label}={parameters}",
        ["Signature"] = $"{label}=:{Hmac("atproto-space-commit", covered, parameters)}:",
    };

    private static SpaceCommit Verify(Dictionary<string, string?> headers, byte[]? secret = null) =>
        SpaceMac.VerifyCommit(name => headers.GetValueOrDefault(name), KeyShare, secret ?? Secret);

    private static void AssertRefused(Dictionary<string, string?> headers) =>
        Assert.Throws<SpaceRepoVerificationException>(() => Verify(headers));

    // ── Requests ─────────────────────────────────────────────────

    [Fact]
    public void FormatRequest_EachProfile_IsTheReferencesHeader()
    {
        Assert.Equal($"mac={CommitParameters}", SpaceMac.FormatRequest(SpaceMacProfile.Commit, KeyShare));
        Assert.Equal($"mac={RecordParameters}", SpaceMac.FormatRequest(SpaceMacProfile.Record, KeyShare));
    }

    [Theory]
    [InlineData($"mac={CommitParameters}", "mac", CommitParameters)]
    // Found by its tag, under any label and among others.
    [InlineData($"other=(\"content-digest\");tag=\"other\", m={CommitParameters}", "m", CommitParameters)]
    [InlineData($"r={RecordParameters}, c={CommitParameters}", "c", CommitParameters)]
    [InlineData($"mac={CommitParameters};alg=\"hmac-sha256\"", "mac", $"{CommitParameters};alg=\"hmac-sha256\"")]
    // Answered with its parameters in canonical form.
    [InlineData($"mac=( \"atproto-space-commit\";sf ); keyid=\"{KeyShare}\"; tag=\"atproto-space-commit\"", "mac", CommitParameters)]
    public void ParseRequest_OneForTheProfile_IsReadWithItsLabelAndParameters(string header, string label, string parameters)
    {
        var request = SpaceMac.ParseRequest(header, SpaceMacProfile.Commit);

        Assert.Equal(new SpaceMacRequest(SpaceMacProfile.Commit, label, parameters, KeyShare), request);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("other=(\"content-digest\");tag=\"other\"")]
    [InlineData("other=(\"content-digest\")")]
    [InlineData($"mac={RecordParameters}")]
    public void ParseRequest_NoneForTheProfile_IsNull(string? header) =>
        Assert.Null(SpaceMac.ParseRequest(header, SpaceMacProfile.Commit));

    [Theory]
    [InlineData("???")]
    [InlineData($"a={CommitParameters}, b={CommitParameters}")]
    [InlineData($"mac={CommitParameters}, mac={CommitParameters}")]
    [InlineData($"mac={CommitParameters};created=1700000000")]
    [InlineData($"mac={CommitParameters};expires=1700000000")]
    [InlineData($"mac={CommitParameters};nonce=\"n\"")]
    [InlineData($"mac={CommitParameters};alg=\"ecdsa-p256-sha256\"")]
    [InlineData($"mac={CommitParameters};alg=hmac-sha256")] // a token, not the string
    [InlineData($"mac=(\"atproto-space-record\";sf);keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"mac=(\"atproto-space-commit\");keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"mac=(\"atproto-space-commit\";sf \"authorization\");keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"mac=(\"atproto-space-commit\";sf;req);keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"mac=();keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData("mac=(\"atproto-space-commit\";sf);tag=\"atproto-space-commit\"")]
    [InlineData("mac=(\"atproto-space-commit\";sf);keyid=\"key-1\";tag=\"atproto-space-commit\"")]
    [InlineData("mac=(\"atproto-space-commit\";sf);keyid=\"did:plc:z72i7hdynmk6r22z27h6tvur\";tag=\"atproto-space-commit\"")]
    [InlineData("mac=(\"atproto-space-commit\";sf);keyid=\"did:key:zQ3shUAFRuXMv1vipFqLoFXTZhmEwwva1mQ4R4iXqF3882H8U\";tag=\"atproto-space-commit\"")] // K-256
    public void ParseRequest_OneTheHostCannotAnswer_Throws(string header) =>
        Assert.Throws<FormatException>(() => SpaceMac.ParseRequest(header, SpaceMacProfile.Commit));

    // ── Responses ────────────────────────────────────────────────

    [Fact]
    public void CreateHeaders_Commit_CoversItsFieldsUnderTheRequestedParameters()
    {
        var request = SpaceMac.ParseRequest($"sig1={CommitParameters}", SpaceMacProfile.Commit)!;

        Assert.Equal(
            new Dictionary<string, string>
            {
                ["atproto-space-commit"] = CoveredCommit,
                ["Signature-Input"] = $"sig1={CommitParameters}",
                ["Signature"] = $"sig1=:{Hmac("atproto-space-commit", CoveredCommit, CommitParameters)}:",
            },
            SpaceMac.CreateHeaders(Commit, request, Secret));
    }

    [Fact]
    public void CreateHeaders_Record_CoversItsUriAndCid()
    {
        var request = SpaceMac.ParseRequest($"mac={RecordParameters}", SpaceMacProfile.Record)!;
        var covered = $"uri=\"{RecordUri}\", cid=\"{Hello}\"";

        var headers = SpaceMac.CreateHeaders(RecordUri, Hello, request, Secret);

        Assert.Equal(covered, headers["atproto-space-record"]);
        Assert.Equal($"mac=:{Hmac("atproto-space-record", covered, RecordParameters)}:", headers["Signature"]);
    }

    // ── Verifying a commit ───────────────────────────────────────

    [Fact]
    public void VerifyCommit_AGoodMac_YieldsTheCommitItCovers() => Assert.True(Commit.Describes(Verify(Response())));

    [Fact]
    public void VerifyCommit_UnderAnotherSecret_IsRefused() =>
        Assert.Throws<SpaceRepoVerificationException>(() => Verify(Response(), RandomNumberGenerator.GetBytes(32)));

    [Theory]
    [InlineData("ver=1", "ver=2")]
    [InlineData("did:example:alice", "did:example:bob")]
    [InlineData("app.bsky.group/test", "app.bsky.group/test2")]
    [InlineData("3kbcq3p7ad22b", "3kbcq3p7ad22c")]
    [InlineData(":AQEB", ":AgEB")]
    [InlineData("ver=1, ", "")]
    [InlineData("ver=1", "extra, ver=1")]
    public void VerifyCommit_AChangedHeader_IsRefused(string field, string changed)
    {
        var headers = Response();
        headers["atproto-space-commit"] = CoveredCommit.Replace(field, changed, StringComparison.Ordinal);

        AssertRefused(headers);
    }

    [Theory]
    [InlineData(", ", ",   ")]
    [InlineData(", ", " ,\t")]
    [InlineData("AQE=:", "AQE:")] // padding is optional on input
    public void VerifyCommit_InsignificantSpellingOfTheHeader_IsNormalizedAway(string canonical, string spelled)
    {
        // The sf flag covers the header as re-serialized from its parsed form.
        var headers = Response();
        headers["atproto-space-commit"] = CoveredCommit.Replace(canonical, spelled, StringComparison.Ordinal);

        Assert.True(Commit.Describes(Verify(headers)));
    }

    [Theory]
    [InlineData($"(\"atproto-space-commit\";sf);tag=\"atproto-space-commit\";created=1700000000;keyid=\"{KeyShare}\"")]
    [InlineData("(\"atproto-space-commit\";sf);tag=\"atproto-space-commit\"")]
    [InlineData($"{CommitParameters};alg=\"hmac-sha256\"")]
    public void VerifyCommit_ParametersTheHostMayChoose_AreAccepted(string parameters) =>
        Assert.True(Commit.Describes(Verify(Response(parameters, label: "relabelled"))));

    [Theory]
    [InlineData($"(\"atproto-space-commit\";sf);keyid=\"{OtherKeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"{CommitParameters};alg=\"hmac-sha512\"")]
    [InlineData($"(\"atproto-space-commit\");keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"();keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"(\"atproto-space-commit\";sf \"date\");keyid=\"{KeyShare}\";tag=\"atproto-space-commit\"")]
    [InlineData($"(\"atproto-space-commit\";sf);keyid=\"{KeyShare}\";tag=\"other\"")]
    [InlineData($"(\"atproto-space-commit\";sf);keyid=\"{KeyShare}\"")]
    public void VerifyCommit_ParametersThatDoNotQualify_AreRefusedHoweverTheyAreSigned(string parameters) =>
        AssertRefused(Response(parameters));

    [Theory]
    [InlineData("atproto-space-commit")]
    [InlineData("Signature")]
    [InlineData("Signature-Input")]
    public void VerifyCommit_AMissingOrMalformedHeader_IsRefused(string name)
    {
        foreach (var value in new[] { null, "", "???", "mac=1" })
        {
            var headers = Response();
            headers[name] = value;
            AssertRefused(headers);
        }
    }

    [Theory]
    [InlineData("mac=({0})")]     // an inner list
    [InlineData("mac={0};x=1")]   // with a parameter
    [InlineData("mac={0}, mac={0}")]
    [InlineData("other={0}")]     // under a label that is not the MAC's
    public void VerifyCommit_ASignatureThatIsNotOneBareByteSequence_IsRefused(string format)
    {
        var headers = Response();
        headers["Signature"] = format.Replace("{0}", headers["Signature"]!["mac=".Length..], StringComparison.Ordinal);

        AssertRefused(headers);
    }

    [Fact]
    public void VerifyCommit_ATruncatedMac_IsRefused()
    {
        var headers = Response();
        var mac = Convert.FromBase64String(headers["Signature"]!["mac=:".Length..^1]);
        foreach (var length in new[] { 0, 16, 31 })
        {
            headers["Signature"] = $"mac=:{Convert.ToBase64String(mac[..length])}:";
            AssertRefused(headers);
        }
    }

    [Theory]
    [InlineData("second")] // both tagged, under labels of their own
    [InlineData("mac")]    // one label, twice
    public void VerifyCommit_MoreThanOneMacWithTheTag_IsRefused(string label)
    {
        var headers = Response();
        headers["Signature-Input"] += $", {label}={CommitParameters}";
        headers["Signature"] += $", {label}{headers["Signature"]!["mac".Length..]}";

        AssertRefused(headers);
    }

    [Fact]
    public void VerifyCommit_AnotherSignatureBesideTheMac_IsIgnored()
    {
        var headers = Response();
        headers["Signature-Input"] = $"proxy=(\"date\");tag=\"proxy\", {headers["Signature-Input"]}";
        headers["Signature"] = $"proxy=:YWJj:, {headers["Signature"]}";

        Assert.True(Commit.Describes(Verify(headers)));
    }

    [Theory]
    [InlineData("ver=\"1\", ")]
    [InlineData("ver=1.0, ")]
    [InlineData("ver=-1, ")]
    [InlineData("ver=4294967297, ")] // 1, if it were truncated to 32 bits
    [InlineData("ver, ")]
    [InlineData("ver=(1), ")]
    [InlineData("")]
    public void VerifyCommit_ASignedHeaderWithoutAVersion_IsRefused(string ver) =>
        AssertRefused(Response(covered: CoveredCommit.Replace("ver=1, ", ver, StringComparison.Ordinal)));

    [Theory]
    [InlineData("repo=\"did:example:alice\"", "repo=\"alice.example.com\"")]
    [InlineData("space=\"at:space/", "space=\"at://")]
    [InlineData("rev=\"3kbcq3p7ad22b\"", "rev=\"yesterday\"")]
    [InlineData("data=:AQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQEBAQE=:", "data=\"AQEB\"")]
    public void VerifyCommit_ASignedHeaderWithAFieldOfAnotherFormat_IsRefused(string field, string changed) =>
        AssertRefused(Response(covered: CoveredCommit.Replace(field, changed, StringComparison.Ordinal)));

    // ── Verifying a record ───────────────────────────────────────

    private static Dictionary<string, string> RecordHeaders() => new(SpaceMac.CreateHeaders(
        RecordUri, Hello, SpaceMac.ParseRequest($"mac={RecordParameters}", SpaceMacProfile.Record)!, Secret));

    private static void VerifyRecord(SpaceRecordUri uri, Cid cid, Dictionary<string, string> headers) =>
        SpaceMac.VerifyRecord(uri, cid, name => headers.GetValueOrDefault(name), KeyShare, Secret);

    [Fact]
    public void VerifyRecord_TheRecordItsMacNames_Verifies() => VerifyRecord(RecordUri, Hello, RecordHeaders());

    [Fact]
    public void VerifyRecord_AnotherUriOrCid_IsRefused()
    {
        Assert.Throws<SpaceRepoVerificationException>(() => VerifyRecord(SpaceRecordUri.Parse($"{RecordUri}2"), Hello, RecordHeaders()));
        Assert.Throws<SpaceRepoVerificationException>(() => VerifyRecord(RecordUri, World, RecordHeaders()));
    }

    [Fact]
    public void Verify_AMacOfTheOtherProfile_IsRefused()
    {
        var commit = Response().ToDictionary(h => h.Key, h => h.Value!);
        var record = RecordHeaders().ToDictionary(h => h.Key, h => (string?)h.Value);

        Assert.Throws<SpaceRepoVerificationException>(() => VerifyRecord(RecordUri, Hello, commit));
        AssertRefused(record);
    }

    [Fact]
    public void CreateAndVerify_UnderAnEncapsulatedSecret_RoundTrip()
    {
        using var author = AtProtoCrypto.GenerateP256Key();
        var (keyShare, syncerSecret) = SpaceKem.Encapsulate(author.ToDidKey());

        var request = SpaceMac.ParseRequest(SpaceMac.FormatRequest(SpaceMacProfile.Commit, keyShare), SpaceMacProfile.Commit)!;
        var headers = SpaceMac.CreateHeaders(Commit, request, SpaceKem.Decapsulate(author, request.KeyShare));

        Assert.True(Commit.Describes(SpaceMac.VerifyCommit(name => headers.GetValueOrDefault(name), keyShare, syncerSecret)));
    }
}
