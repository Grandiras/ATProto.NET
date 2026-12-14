using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;
using ATProtoNet.Tests.TestSupport;
using Microsoft.Extensions.Logging.Abstractions;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The PDS of one member of a space, as a syncer reads it: it holds their repo and its operation log, and
/// answers the sync methods over an <see cref="HttpStub"/>, each response authenticated with the MAC its
/// request asked for.
/// </summary>
/// <remarks>
/// The MAC is put together here from proposal 0016 and RFC 9421 rather than by the SDK's own host half, so
/// that a reader agreeing with it agrees with the protocol. <see cref="TamperHeaders"/> and
/// <see cref="TamperOps"/> make the host lie.
/// </remarks>
internal sealed partial class StubRepoHost : IDisposable
{
    public const string GetRecord = "com.atproto.space.getRecord";
    public const string GetRepo = "com.atproto.space.getRepo";
    public const string GetLatestCommit = "com.atproto.space.getLatestCommit";
    public const string ListRepoOps = "com.atproto.space.listRepoOps";

    public static readonly SpaceUri Space = SpaceUri.Parse("at:space/did:plc:ewvi7nxzyoun6zhxrhs64oiz/com.atmoboards.forum/default");
    public static readonly Did Repo = Did.Parse("did:plc:z72i7hdynmk6r22z27h6tvur");

    private static readonly long FirstRev = Tid.Parse("3l6oveex3ii22").ToInt64();

    private readonly SortedDictionary<string, SpaceRepoRecord> _records = new(StringComparer.Ordinal);
    private readonly List<(Tid Rev, string Path, Cid? Cid, Cid? Prev)> _log = [];
    private readonly AtProtoKey _credentialKey = AtProtoCrypto.GenerateP256Key();
    private readonly HttpClient _http;

    public StubRepoHost()
    {
        KemKey = AtProtoCrypto.GenerateP256Key();
        Authors.Publish(Repo.Value, Document(KemKey));
        Stub.Fallback(Serve);
        _http = new HttpClient(Stub, disposeHandler: false);

        var token = SpaceTokens.Parse(SpaceTokenType.Credential, SpaceTokens.Create(
            SpaceTokenType.Credential, Space.Authority.Value, Space.Value, _credentialKey, confirmationKeyId: _credentialKey.ToDidKey()));
        Reader = new SpaceReader(
            "https://repo.example.com", new SpaceCredential(Space, token, _credentialKey, spaceRev: null), _http, Authors, NullLogger.Instance);
    }

    public HttpStub Stub { get; } = new();

    /// <summary>Where the reader finds the member's DID document, <c>#atproto_kem</c> key included.</summary>
    public StubDidResolver Authors { get; } = new();

    public SpaceReader Reader { get; }

    /// <summary>A client that authenticates what it reads, as a space credential's holder does.</summary>
    public SpaceClient Client => Reader.Space;

    /// <summary>The key the host answers MAC requests with.</summary>
    public AtProtoKey KemKey { get; set; }

    public Tid Rev { get; set; } = Tid.FromInt64(FirstRev);

    public IReadOnlyCollection<SpaceRepoRecord> Records => _records.Values;

    /// <summary>The operations a page lists, as they are about to be sent.</summary>
    public Func<JsonArray, IEnumerable<JsonNode?>>? TamperOps { get; set; }

    /// <summary>The MAC's headers, as they are about to be sent.</summary>
    public Action<Dictionary<string, string>>? TamperHeaders { get; set; }

    /// <summary>Pages are this long when a request sets no limit.</summary>
    public int PageSize { get; set; } = 100;

    /// <summary>Forgets every operation up to and including this revision, as a host compacting its log would.</summary>
    public void CompactLog(Tid upTo) => _log.RemoveAll(op => op.Rev.CompareTo(upTo) <= 0);

    public static DidDocument Document(AtProtoKey? kemKey) => new()
    {
        Id = Repo,
        VerificationMethod = kemKey is null
            ? []
            : [new VerificationMethod { Id = $"{Repo}#atproto_kem", Type = "Multikey", Controller = Repo.Value, PublicKeyMultibase = kemKey.ToMultikey() }],
    };

    public static SpaceRepoRecord Record(string path, string text)
    {
        var parts = path.Split('/');
        return SpaceRepoRecord.Create(Nsid.Parse(parts[0]), RecordKey.Parse(parts[1]), Value(parts[0], text));
    }

    public static JsonElement Value(string collection, string text) =>
        JsonSerializer.SerializeToElement(new Dictionary<string, object> { ["$type"] = collection, ["text"] = text });

    /// <summary>Writes a batch under one new revision; a null text deletes.</summary>
    public Tid Write(params (string Path, string? Text)[] writes)
    {
        Rev = Tid.FromInt64(Rev.ToInt64() + 1024);
        foreach (var (path, text) in writes)
        {
            var prev = _records.TryGetValue(path, out var before) ? before.Cid : null;
            if (text is null)
                _records.Remove(path);
            else
                _records[path] = Record(path, text);
            _log.Add((Rev, path, text is null ? null : _records[path].Cid, prev));
        }

        return Rev;
    }

    public SpaceCommit Commit() =>
        SpaceRepoCommit.FromRecords(_records.Values.Select(r => (r.Collection, r.Rkey, r.Cid))).ToCommit(Space, Repo, Rev);

    public byte[] Star() => SpaceRepoStar.Serialize(Commit(), _records.Values);

    /// <summary>Answers a request from what the repo holds. Script it behind a failure to have the host recover.</summary>
    public HttpResponseMessage Serve(HttpStub.RecordedRequest request)
    {
        var query = request.Parameters;
        return request.Nsid switch
        {
            GetLatestCommit => Authenticated(request, Json(new JsonObject { ["commit"] = CommitJson() })),
            GetRepo => Authenticated(request, new HttpResponseMessage { Content = new ByteArrayContent(Star()) }),
            ListRepoOps => Authenticated(request, Json(OpsPage(query["since"], query["cursor"], query["limit"], query["excludeValues"] == "true"))),
            GetRecord => _records.TryGetValue($"{query["collection"]}/{query["rkey"]}", out var record)
                ? Authenticated(request, Json(RecordJson(record)), record)
                : HttpStub.ErrorResponse(HttpStatusCode.BadRequest, SpaceErrors.RecordNotFound),
            var nsid => throw new InvalidOperationException($"The repo host does not serve {nsid}."),
        };
    }

    private JsonObject OpsPage(string? since, string? cursor, string? limit, bool excludeValues)
    {
        var from = cursor is null ? 0 : int.Parse(cursor);
        var window = _log.Where(op => since is null || string.CompareOrdinal(op.Rev.Value, since) > 0).ToList();
        var size = limit is null ? PageSize : int.Parse(limit);

        var ops = new JsonArray();
        foreach (var op in window.Skip(from).Take(size))
        {
            var entry = new JsonObject
            {
                ["rev"] = op.Rev.Value,
                ["collection"] = op.Path.Split('/')[0],
                ["rkey"] = op.Path.Split('/')[1],
                ["cid"] = op.Cid?.Value,
                ["prev"] = op.Prev?.Value,
            };
            // Only a record's current value is inlined, with the last operation on it.
            if (!excludeValues && op.Cid is not null && op == _log.Last(other => other.Path == op.Path))
                entry["value"] = JsonSerializer.SerializeToNode(DagCborDecoder.Decode(_records[op.Path].Bytes));
            ops.Add(entry);
        }

        var page = new JsonObject
        {
            ["ops"] = new JsonArray([.. (TamperOps?.Invoke(ops) ?? ops).Select(op => op?.DeepClone())]),
            ["commit"] = CommitJson(),
        };
        if (from + size < window.Count)
            page["cursor"] = $"{from + size}";
        return page;
    }

    public JsonNode CommitJson() => JsonSerializer.SerializeToNode(Commit())!;

    public static JsonObject RecordJson(SpaceRepoRecord record) => new()
    {
        ["uri"] = Space.Record(Repo, record.Collection, record.Rkey).Value,
        ["cid"] = record.Cid.Value,
        ["value"] = JsonSerializer.SerializeToNode(DagCborDecoder.Decode(record.Bytes)),
    };

    public static HttpResponseMessage Json(JsonNode body) => HttpStub.JsonResponse(body.ToJsonString());

    /// <summary>Puts the MAC a request asked for on a response: over <paramref name="record"/>, or else the repo's commit.</summary>
    public HttpResponseMessage Authenticated(HttpStub.RecordedRequest request, HttpResponseMessage response, SpaceRepoRecord? record = null)
    {
        var requested = MacRequest().Match(request.HeaderOrDefault("Accept-Signature") ?? "");
        var profile = record is null ? "atproto-space-commit" : "atproto-space-record";
        Assert.True(requested.Success && requested.Groups["tag"].Value == profile, "The request does not ask for the method's MAC.");

        var commit = Commit();
        var covered = record is { } r
            ? $"uri=\"{Space}/{Repo}/{r.Path}\", cid=\"{r.Cid}\""
            : $"ver=1, repo=\"{Repo}\", space=\"{Space}\", rev=\"{commit.Rev}\", data=:{Convert.ToBase64String(commit.Data)}:";
        var parameters = requested.Groups["params"].Value;
        var secret = SpaceKem.Decapsulate(KemKey, requested.Groups["keyid"].Value);
        var mac = HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes($"\"{profile}\";sf: {covered}\n\"@signature-params\": {parameters}"));

        var headers = new Dictionary<string, string>
        {
            [profile] = covered,
            ["Signature-Input"] = $"mac={parameters}",
            ["Signature"] = $"mac=:{Convert.ToBase64String(mac)}:",
        };
        TamperHeaders?.Invoke(headers);
        foreach (var (name, value) in headers)
            response.Headers.TryAddWithoutValidation(name, value);
        return response;
    }

    /// <summary>The key share each request to a method carried.</summary>
    public IReadOnlyList<string> KeyShares(string nsid) =>
        [.. Stub.To(nsid).Select(r => MacRequest().Match(r.HeaderOrDefault("Accept-Signature")!).Groups["keyid"].Value)];

    [GeneratedRegex("""^mac=(?<params>\("(?<tag>[a-z-]+)";sf\);keyid="(?<keyid>did:key:zDn[A-Za-z0-9]+)";tag="\k<tag>")$""")]
    private static partial Regex MacRequest();

    public void Dispose()
    {
        _http.Dispose();
        Stub.Dispose();
        _credentialKey.Dispose();
        KemKey.Dispose();
    }
}
