using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ATProtoNet.Identity;
using ATProtoNet.Repo;

namespace ATProtoNet.Spaces;

/// <summary>One record in a permissioned repo: its path, its CID, and its DAG-CBOR bytes.</summary>
/// <param name="Collection">The record collection NSID.</param>
/// <param name="Rkey">The record key.</param>
/// <param name="Cid">The record's CID.</param>
/// <param name="Bytes">The record encoded as DAG-CBOR. <see cref="DagCborDecoder.Decode"/> reads it.</param>
public readonly record struct SpaceRepoRecord(Nsid Collection, RecordKey Rkey, Cid Cid, byte[] Bytes)
{
    /// <summary>The record's path within the repo, <c>{collection}/{rkey}</c>.</summary>
    public string Path => $"{Collection}/{Rkey}";

    /// <summary>Encodes a record value as DAG-CBOR and computes its CID.</summary>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <param name="value">The record value, in the AT Protocol JSON data model.</param>
    public static SpaceRepoRecord Create(Nsid collection, RecordKey rkey, JsonElement value)
    {
        var (bytes, cid) = DagCborEncoder.EncodeWithCid(value);
        return new SpaceRepoRecord(collection, rkey, cid, bytes);
    }
}

/// <summary>A permissioned repo read in full from its STAR archive, whose records match its commit.</summary>
/// <param name="Commit">The repo's commit.</param>
/// <param name="Records">Every record the repo holds, in path order.</param>
public sealed record VerifiedSpaceRepo(SpaceCommit Commit, IReadOnlyList<SpaceRepoRecord> Records)
{
    // The set hash the records were checked with, so a syncer need not fold them a second time.
    internal SpaceRepoCommit? Contents { get; init; }
}

/// <summary>Reads and writes a permissioned repo in its serialized form, the <see href="https://dasl.ing/star.html">STAR</see> archive <c>com.atproto.space.getRepo</c> serves.</summary>
/// <remarks>
/// The archive's metadata is the repo's commit, and its body every record in path order. Folding the
/// records into a set hash and comparing it with the commit shows that the repo arrived complete and
/// unaltered, as the commit describes it. The commit itself is authenticated by a MAC in the headers of
/// the response that carried the archive, not by anything in it: <see cref="SpaceReader"/> checks that.
/// </remarks>
public static class SpaceRepoStar
{
    /// <summary>The media type of a STAR archive.</summary>
    public const string ContentType = StarArchive.ContentType;

    /// <summary>The largest archive read unless told otherwise: 256 MiB.</summary>
    public const long DefaultMaxBytes = 256L * 1024 * 1024;

    private const string ProfileType = "atproto-space-repo";

    /// <summary>Serializes a permissioned repo.</summary>
    /// <param name="commit">The commit over the repo's current contents.</param>
    /// <param name="records">The records the repo holds. Order does not matter; they are sorted by path.</param>
    /// <exception cref="ArgumentException">Two records share a path.</exception>
    /// <remarks>Blobs are never included; they are fetched separately via <c>getBlob</c>.</remarks>
    public static byte[] Serialize(SpaceCommit commit, IEnumerable<SpaceRepoRecord> records)
    {
        ArgumentNullException.ThrowIfNull(commit);
        ArgumentNullException.ThrowIfNull(records);

        // Built field by field, so that nothing a commit's extension data holds ends up in the archive.
        var metadata = new JsonObject
        {
            ["$type"] = ProfileType,
            ["ver"] = commit.Ver,
            ["repo"] = commit.Repo.Value,
            ["space"] = commit.Space.Value,
            ["rev"] = commit.Rev.Value,
            ["data"] = new JsonObject { ["$bytes"] = Convert.ToBase64String(commit.Data) },
        };

        // Paths are ASCII, so ordinal order is the byte order the archive needs.
        var sorted = records.OrderBy(record => record.Path, StringComparer.Ordinal).ToList();
        for (var i = 1; i < sorted.Count; i++)
            if (sorted[i].Path == sorted[i - 1].Path)
                throw new ArgumentException($"The record '{sorted[i].Path}' is listed twice.", nameof(records));

        using var output = new MemoryStream();
        StarArchive.Write(
            output,
            DagCborEncoder.Encode(metadata),
            sorted.Select(record => (Encoding.ASCII.GetBytes(record.Path), record.Bytes)));
        return output.ToArray();
    }

    /// <summary>Reads a serialized repo, checking that it is the one asked for and that its records match its commit.</summary>
    /// <param name="star">The archive. It is read to its end and left open.</param>
    /// <param name="space">The space the repo must be in.</param>
    /// <param name="repo">The DID of the account whose repo it must be.</param>
    /// <param name="maxBytes">The largest archive to accept.</param>
    /// <exception cref="SpaceRepoVerificationException">Thrown at the first thing that does not check out.</exception>
    /// <remarks>
    /// Nothing here vouches for the commit itself, which suits an account's own export. To read another
    /// account's repo, use <see cref="SpaceReader"/>, whose <c>GetRepoAsync</c> authenticates it.
    /// </remarks>
    public static Task<VerifiedSpaceRepo> ReadAsync(
        Stream star, SpaceUri space, Did repo, long maxBytes = DefaultMaxBytes, CancellationToken cancellationToken = default) =>
        ReadAsync(star, space, repo, authenticated: null, maxBytes, cancellationToken);

    // authenticated: The commit the response's MAC vouched for, which the archive's must equal.
    internal static async Task<VerifiedSpaceRepo> ReadAsync(
        Stream star, SpaceUri space, Did repo, SpaceCommit? authenticated, long maxBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(star);
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);

        try
        {
            // Not disposed, which would close the caller's stream. It only buffers reads, so nothing is lost.
            var (metadata, pairs) = await StarArchive.OpenAsync(new BufferedStream(star, 64 * 1024), maxBytes, cancellationToken).ConfigureAwait(false);
            var commit = ReadCommit(metadata);
            commit.RequireFor(space, repo);
            if (authenticated is not null && !commit.Describes(authenticated))
                throw new SpaceRepoVerificationException("The archive's commit is not the one its MAC covers.");

            var records = new List<SpaceRepoRecord>();
            var contents = new SpaceRepoCommit();
            byte[]? previous = null;
            while (await pairs.ReadPairAsync(cancellationToken).ConfigureAwait(false) is var (key, value))
            {
                var (collection, rkey) = ParsePath(key);
                if (previous is not null && key.AsSpan().SequenceCompareTo(previous) <= 0)
                    throw new FormatException($"'{collection}/{rkey}' is repeated or out of order.");
                previous = key;

                if (!SpaceRecordCbor.TryValidateRecord(value, out var error))
                    throw new FormatException($"the record at '{collection}/{rkey}' is not a DAG-CBOR map: {error}");

                var cid = CidComputation.ComputeForDagCbor(value);
                contents.Add(collection, rkey, cid);
                records.Add(new SpaceRepoRecord(collection, rkey, cid, value));
            }

            return contents.Matches(commit)
                ? new VerifiedSpaceRepo(commit, records) { Contents = contents }
                : throw new SpaceRepoVerificationException("The repo's records do not match its commit.");
        }
        catch (FormatException ex)
        {
            throw new SpaceRepoVerificationException($"Could not read the repo archive: {ex.Message}", ex);
        }
    }

    private static SpaceCommit ReadCommit(byte[] metadata)
    {
        var element = DagCborDecoder.Decode(metadata);
        if (element.GetProperty("$type").GetString() != ProfileType)
            throw new FormatException($"the metadata is not of type {ProfileType}.");

        try
        {
            return element.Deserialize<SpaceCommit>() ?? throw new FormatException("the metadata is empty.");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"the metadata is not a commit: {ex.Message}", ex);
        }
    }

    // Splits a key into its collection and record key: exactly one /, with a valid NSID before it and a
    // valid record key after it.
    private static (Nsid Collection, RecordKey Rkey) ParsePath(byte[] key)
    {
        var path = Encoding.UTF8.GetString(key).Split('/');
        return path.Length == 2 && Nsid.TryParse(path[0], out var collection) && RecordKey.TryParse(path[1], out var rkey)
            ? (collection, rkey)
            : throw new FormatException($"'{string.Join('/', path)}' is not a record path.");
    }
}
