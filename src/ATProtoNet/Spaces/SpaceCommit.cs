using System.Security.Cryptography;
using System.Text.Json.Serialization;
using ATProtoNet.Identity;
using ATProtoNet.Serialization;

namespace ATProtoNet.Spaces;

/// <summary>A commit over the current state of a permissioned repo (<c>com.atproto.space.defs#commit</c>).</summary>
/// <remarks>
/// <para>A commit is a short digest a syncer can compare against its own copy without
/// re-reading the repo. It carries no signature: what authenticates it is a MAC in the headers of
/// the response that delivered it, keyed by a secret only the reader and the repo host share. The
/// reader could have computed that MAC itself, so a leaked commit proves nothing to anyone else
/// about what its author wrote.</para>
/// <para>A <see cref="SpaceReader"/> requests and checks the MAC of every commit it returns.</para>
/// </remarks>
public sealed class SpaceCommit : Models.LexObject
{
    /// <summary>The commit format version currently defined by the protocol.</summary>
    public const int CurrentVersion = 1;

    /// <summary>The commit format version, currently <see cref="CurrentVersion"/>.</summary>
    [JsonPropertyName("ver")]
    public required int Ver { get; init; }

    /// <summary>The DID of the account whose repo this describes.</summary>
    [JsonPropertyName("repo")]
    public required Did Repo { get; init; }

    /// <summary>The space the repo is in.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The repo's revision.</summary>
    [JsonPropertyName("rev")]
    public required Tid Rev { get; init; }

    /// <summary>The <c>sha256</c> digest of the repo's <see cref="LtHash"/> state (32 bytes).</summary>
    [JsonPropertyName("data")]
    [JsonConverter(typeof(LexBytesJsonConverter))]
    public required byte[] Data { get; init; }

    // Whether this and another commit describe the same state of the same repo.
    internal bool Describes(SpaceCommit other) =>
        Ver == other.Ver && Repo == other.Repo && Space == other.Space && Rev == other.Rev && Data.AsSpan().SequenceEqual(other.Data);

    // Throws unless this is a commit this SDK reads, for the repo that was asked for.
    internal void RequireFor(SpaceUri space, Did repo)
    {
        if (Ver != CurrentVersion)
            throw new SpaceRepoVerificationException($"Unsupported commit version {Ver}.");
        if (Repo != repo)
            throw new SpaceRepoVerificationException($"The commit is for another repo, '{Repo}', not '{repo}'.");
        if (Space != space)
            throw new SpaceRepoVerificationException($"The commit is for another space, {Space}, not {space}.");
    }
}

/// <summary>A single operation in a permissioned repo's operation log, as applied to a set hash.</summary>
/// <param name="Collection">The record collection NSID.</param>
/// <param name="Rkey">The record key.</param>
/// <param name="Cid">The record's new CID, or <see langword="null"/> for a delete.</param>
/// <param name="Prev">The record's previous CID, or <see langword="null"/> for a create.</param>
public readonly record struct SpaceRepoOp(Nsid Collection, RecordKey Rkey, Cid? Cid, Cid? Prev);

/// <summary>The running <see cref="LtHash"/> over a permissioned repo's records, and the commit that summarizes it.</summary>
/// <remarks>
/// <para>A repo host maintains one of these per hosted repo and updates it on every write. A
/// syncer maintains its own alongside its copy of the repo; when the two digests agree, the
/// syncer's copy is exactly current. That comparison — not the receipt of every individual
/// operation — is what makes permissioned sync self-healing: a missed write shows up as a
/// mismatch on the next sync and is repaired by falling back to full-state recovery.</para>
/// </remarks>
public sealed class SpaceRepoCommit
{
    /// <summary>The underlying set hash. Mutating it directly changes what this commit describes.</summary>
    public LtHash SetHash { get; }

    /// <summary>Creates a commit over an empty repo.</summary>
    public SpaceRepoCommit() : this(new LtHash())
    {
    }

    /// <summary>Creates a commit over an existing set hash, which is taken by reference.</summary>
    /// <param name="setHash">The set hash to wrap.</param>
    public SpaceRepoCommit(LtHash setHash)
    {
        ArgumentNullException.ThrowIfNull(setHash);
        SetHash = setHash;
    }

    /// <summary>Restores a commit from a persisted <see cref="LtHash"/> state.</summary>
    /// <param name="state">The state, or an empty span for an empty repo.</param>
    public static SpaceRepoCommit FromState(ReadOnlySpan<byte> state) => new(new LtHash(state));

    /// <summary>Folds a set of records into a fresh commit.</summary>
    /// <param name="records">The records currently in the repo.</param>
    public static SpaceRepoCommit FromRecords(IEnumerable<(Nsid Collection, RecordKey Rkey, Cid Cid)> records)
    {
        ArgumentNullException.ThrowIfNull(records);

        var commit = new SpaceRepoCommit();
        foreach (var (collection, rkey, cid) in records)
            commit.Add(collection, rkey, cid);
        return commit;
    }

    /// <summary>The element a record contributes to the set hash.</summary>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <param name="cid">The record's CID.</param>
    public static string SetHashElement(Nsid collection, RecordKey rkey, Cid cid) =>
        $"{collection}/{rkey}/{cid}";

    /// <summary>Adds a record to the repo's contents.</summary>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <param name="cid">The record's CID.</param>
    /// <returns>This instance, for chaining.</returns>
    public SpaceRepoCommit Add(Nsid collection, RecordKey rkey, Cid cid)
    {
        SetHash.Add(SetHashElement(collection, rkey, cid));
        return this;
    }

    /// <summary>Removes a record from the repo's contents.</summary>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <param name="cid">The CID the record had.</param>
    /// <returns>This instance, for chaining.</returns>
    public SpaceRepoCommit Remove(Nsid collection, RecordKey rkey, Cid cid)
    {
        SetHash.Remove(SetHashElement(collection, rkey, cid));
        return this;
    }

    /// <summary>Applies one operation-log entry: removes the previous version if there was one, adds the new version unless the operation was a delete.</summary>
    /// <param name="op">The operation.</param>
    /// <returns>This instance, for chaining.</returns>
    public SpaceRepoCommit ApplyOp(SpaceRepoOp op)
    {
        if (op.Prev is not null)
            Remove(op.Collection, op.Rkey, op.Prev);
        if (op.Cid is not null)
            Add(op.Collection, op.Rkey, op.Cid);
        return this;
    }

    /// <summary>Applies a sequence of operation-log entries in order.</summary>
    /// <param name="ops">The operations.</param>
    /// <returns>This instance, for chaining.</returns>
    public SpaceRepoCommit ApplyOps(IEnumerable<SpaceRepoOp> ops)
    {
        ArgumentNullException.ThrowIfNull(ops);

        foreach (var op in ops)
            ApplyOp(op);
        return this;
    }

    /// <summary>The 32-byte digest of the repo's current contents — what a commit carries as its <see cref="SpaceCommit.Data"/>.</summary>
    public byte[] Digest() => SetHash.Digest();

    /// <summary>Whether this repo's contents match a commit's digest.</summary>
    /// <param name="commit">The commit to compare against, from a <see cref="SpaceReader"/>.</param>
    /// <remarks>On its own this says nothing about authenticity, only that two digests agree.</remarks>
    public bool Matches(SpaceCommit commit)
    {
        ArgumentNullException.ThrowIfNull(commit);
        return CryptographicOperations.FixedTimeEquals(SetHash.Digest(), commit.Data);
    }

    /// <summary>Builds a commit over the repo's current contents.</summary>
    /// <param name="space">The space the repo is in.</param>
    /// <param name="repo">The DID of the account whose repo this is.</param>
    /// <param name="rev">The repo's revision.</param>
    public SpaceCommit ToCommit(SpaceUri space, Did repo, Tid rev)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(rev);

        return new SpaceCommit { Ver = SpaceCommit.CurrentVersion, Repo = repo, Space = space, Rev = rev, Data = SetHash.Digest() };
    }
}

/// <summary>Thrown when a commit, record or serialized repo read from a space fails verification.</summary>
public sealed class SpaceRepoVerificationException : AtProtoException
{
    /// <summary>Creates a new exception with the given message.</summary>
    /// <param name="message">A description of what failed to verify.</param>
    public SpaceRepoVerificationException(string message) : base(message)
    {
    }

    /// <summary>Creates a new exception with the given message and cause.</summary>
    /// <param name="message">A description of what failed to verify.</param>
    /// <param name="innerException">The underlying cause.</param>
    public SpaceRepoVerificationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
