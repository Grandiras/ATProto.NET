using System.Security.Cryptography;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;

namespace ATProtoNet.Spaces;

// The MACs that authenticate what a repo host serves from a space. A syncer asks for one with an
// Accept-Signature header naming a fresh key share; the host answers with a header describing the commit or
// record it returned and an HTTP message signature (hmac-sha256) over that header, keyed by the secret the
// key share gives them both (SpaceKem).
internal sealed class SpaceMacProfile
{
    // Covers an Atproto-Space-Commit header: getLatestCommit, getRepo and listRepoOps.
    public static readonly SpaceMacProfile Commit = new("atproto-space-commit");

    // Covers an Atproto-Space-Record header: getRecord.
    public static readonly SpaceMacProfile Record = new("atproto-space-record");

    private SpaceMacProfile(string name) => Name = name;

    // The signature's tag, which is also the name of the header it covers.
    public string Name { get; }

    // The covered component: the header, flagged as a structured field.
    public string Component => $"\"{Name}\";sf";

    public string Components => $"({Component})";
}

// A MAC request as the host reads it: the label and parameters to answer with, and the syncer's key share.
internal sealed record SpaceMacRequest(SpaceMacProfile Profile, string Label, string Parameters, string KeyShare);

internal static class SpaceMac
{
    public const string RequestHeader = "Accept-Signature";
    private const string Algorithm = "hmac-sha256";

    // ── Syncer ───────────────────────────────────────────────

    // The Accept-Signature header asking for a MAC keyed by keyShare's secret.
    public static string FormatRequest(SpaceMacProfile profile, string keyShare) =>
        $"mac={profile.Components};keyid=\"{keyShare}\";tag=\"{profile.Name}\"";

    // Verifies the commit a response's Atproto-Space-Commit header describes, and returns it.
    //
    // header: Reads a response header, or null when it is absent.
    //
    // Throws SpaceRepoVerificationException: The MAC is missing or wrong, or the header is not a commit.
    public static SpaceCommit VerifyCommit(Func<string, string?> header, string keyShare, byte[] sharedSecret)
    {
        var fields = Verify(SpaceMacProfile.Commit, header, keyShare, sharedSecret);

        if (Value(fields, "ver") is long ver and >= 0 and <= int.MaxValue &&
            Did.TryParse(Value(fields, "repo") as string, out var repo) &&
            SpaceUri.TryParse(Value(fields, "space") as string, out var space) &&
            Tid.TryParse(Value(fields, "rev") as string, out var rev) &&
            Value(fields, "data") is byte[] data)
        {
            return new SpaceCommit { Ver = (int)ver, Repo = repo, Space = space, Rev = rev, Data = data };
        }

        throw new SpaceRepoVerificationException($"The {SpaceMacProfile.Commit.Name} header does not describe a commit.");
    }

    // Verifies that a response's MAC covers the record at uri with this CID.
    //
    // Throws SpaceRepoVerificationException: The MAC is missing or wrong, or covers another record.
    public static void VerifyRecord(SpaceRecordUri uri, Cid cid, Func<string, string?> header, string keyShare, byte[] sharedSecret)
    {
        var fields = Verify(SpaceMacProfile.Record, header, keyShare, sharedSecret);
        if (Value(fields, "uri") as string != uri.Value || Value(fields, "cid") as string != cid.Value)
            throw new SpaceRepoVerificationException("The record does not match its MAC.");
    }

    private static StructuredFields.Dictionary Verify(
        SpaceMacProfile profile, Func<string, string?> header, string keyShare, byte[] sharedSecret)
    {
        try
        {
            var (parameters, mac) = HttpMessageSignatures.Find(
                header("Signature-Input"), header("Signature"), profile.Name, profile.Components, Algorithm, keyShare);
            var fields = StructuredFields.ParseDictionary(
                header(profile.Name) ?? throw new FormatException($"The {profile.Name} header is missing."));

            // The sf flag covers the header as it is re-serialized from its parsed form.
            var expected = HMACSHA256.HashData(
                sharedSecret, HttpMessageSignatures.Base(parameters, (profile.Component, StructuredFields.Serialize(fields))));
            return CryptographicOperations.FixedTimeEquals(expected, mac) ? fields : throw new FormatException("The MAC does not match.");
        }
        catch (FormatException ex)
        {
            throw new SpaceRepoVerificationException($"The response's MAC does not verify: {ex.Message}", ex);
        }
    }

    private static object? Value(StructuredFields.Dictionary fields, string key) =>
        fields.Get(key) is StructuredFields.Item item ? item.Value : null;

    // ── Repo host ────────────────────────────────────────────

    // Reads the MAC a request asks for, or null when it asks for none of this profile.
    //
    // Throws FormatException: It asks for one the host cannot answer.
    public static SpaceMacRequest? ParseRequest(string? acceptSignature, SpaceMacProfile profile)
    {
        if (string.IsNullOrEmpty(acceptSignature) ||
            HttpMessageSignatures.FindTagged(StructuredFields.ParseDictionary(acceptSignature), profile.Name) is not { } tagged)
            return null;

        var (label, input) = tagged;
        HttpMessageSignatures.RequireComponents(input, profile.Components);
        HttpMessageSignatures.RequireParameter(input, "alg", Algorithm);
        if (input.Parameters.FirstOrDefault(p => p.Key is not ("keyid" or "tag" or "alg")).Key is { } unsupported)
            throw new FormatException($"The MAC parameter \"{unsupported}\" is not supported.");
        if (HttpMessageSignatures.Parameter(input, "keyid") is not string keyShare || !AtProtoCrypto.IsP256DidKey(keyShare))
            throw new FormatException("The MAC request's keyid must be a P-256 did:key.");

        return new SpaceMacRequest(profile, label, StructuredFields.Serialize(input), keyShare);
    }

    // The response headers for a commit: the header describing it, and the MAC over that header.
    public static IReadOnlyDictionary<string, string> CreateHeaders(SpaceCommit commit, SpaceMacRequest request, byte[] sharedSecret) =>
        CreateHeaders(
            $"ver={commit.Ver}, repo=\"{commit.Repo}\", space=\"{commit.Space}\", rev=\"{commit.Rev}\", data=:{Convert.ToBase64String(commit.Data)}:",
            request, sharedSecret);

    // The response headers for a record, as for a commit.
    public static IReadOnlyDictionary<string, string> CreateHeaders(
        SpaceRecordUri uri, Cid cid, SpaceMacRequest request, byte[] sharedSecret) =>
        CreateHeaders($"uri=\"{uri}\", cid=\"{cid}\"", request, sharedSecret);

    private static Dictionary<string, string> CreateHeaders(string covered, SpaceMacRequest request, byte[] sharedSecret)
    {
        var mac = HMACSHA256.HashData(
            sharedSecret, HttpMessageSignatures.Base(request.Parameters, (request.Profile.Component, covered)));
        return new()
        {
            [request.Profile.Name] = covered,
            ["Signature-Input"] = $"{request.Label}={request.Parameters}",
            ["Signature"] = $"{request.Label}=:{Convert.ToBase64String(mac)}:",
        };
    }
}
