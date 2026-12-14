using ATProtoNet.Crypto;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Spaces;

namespace ATProtoNet.Server.Spaces;

/// <summary>A syncer's registration for a space's notifications.</summary>
/// <param name="Endpoint">Where the syncer is called, and the token it is called with. The two together identify the registration.</param>
/// <param name="ExpiresAt">When it lapses: the expiry of the credential from the syncer's latest authorization.</param>
/// <param name="ExpiryNotified">Whether the syncer has been told that it lapsed. It is then sent nothing more, other than that the space was deleted.</param>
/// <param name="CredentialId">The <c>jti</c> of the credential from the syncer's latest authorization. Revoking that one drops the registration.</param>
public sealed record SpaceNotifyRegistration(
    SpaceNotifyEndpoint Endpoint, DateTimeOffset ExpiresAt, bool ExpiryNotified = false, string? CredentialId = null);

/// <summary>The space revision the authority assigned to a change of the writer set.</summary>
/// <param name="SpaceRev">The revision assigned: strictly greater than every one assigned before it in the space.</param>
/// <param name="PrevSpaceRev">The revision assigned before <paramref name="SpaceRev"/>, or <see langword="null"/> for the space's first.</param>
public sealed record SpaceWriteSequence(Tid SpaceRev, Tid? PrevSpaceRev);

/// <summary>The state a space <em>authority</em> keeps: which repos hold data in each space, and which syncers have asked to be told when they advance.</summary>
/// <remarks>
/// <para>Notably absent is the member list. Membership belongs to a space's policy
/// (<see cref="ISpaceManagementStore"/> for the baseline ones), not to the protocol —
/// <c>listWriters</c> returns <em>writers</em>, and the protocol does not enumerate readers at
/// all.</para>
/// <para>The writer set is only what the authority claims, kept current by the
/// <c>notifyRepoUpdate</c> calls it receives. A listed account's repo host is the source of truth,
/// which is why each entry carries revisions: the space-wide <c>spaceRev</c>, assigned here in the
/// order changes are accepted, lets a syncer resume from a checkpoint and re-sync only what advanced.</para>
/// </remarks>
public interface ISpaceAuthorityStore
{
    /// <summary>Reports whether a space exists, and whether it has been deleted.</summary>
    Task<SpaceAccessOutcome> GetSpaceStateAsync(SpaceUri space, CancellationToken cancellationToken = default);

    /// <summary>The last space revision assigned in a space, or <see langword="null"/> before the first.</summary>
    Task<Tid?> GetSpaceRevAsync(SpaceUri space, CancellationToken cancellationToken = default);

    /// <summary>Lists the latest update to each repo that holds data in a space — the sync boundary, not an access-control list.</summary>
    /// <param name="limit">Maximum number of results.</param>
    /// <param name="cursor">An exclusive <c>spaceRev</c> checkpoint, or <see langword="null"/> for the first page.</param>
    /// <returns>
    /// The entries after <paramref name="cursor"/> in ascending <c>spaceRev</c> order: a
    /// <see cref="SpaceRepoWrite"/> each, or a <see cref="SpaceRepoRemoved"/> for a removed writer. A
    /// non-empty page carries its last entry's <c>spaceRev</c> as its cursor (even a short page); an empty
    /// one has none.
    /// </returns>
    Task<ListSpaceWritersResponse> ListWritersAsync(
        SpaceUri space, int limit, string? cursor, CancellationToken cancellationToken = default);

    /// <summary>Records that a repo advanced and sequences it in the space.</summary>
    /// <param name="repo">The DID of the account whose repo advanced.</param>
    /// <param name="repoRev">The repo's revision after the write.</param>
    /// <param name="data">The repo's commit digest after the write.</param>
    /// <returns>
    /// The space revision assigned, or <see langword="null"/> when <paramref name="repoRev"/> is not
    /// after the one already recorded for the repo: a stale or duplicate notification, which is neither
    /// recorded nor sequenced, and which the caller must not forward.
    /// </returns>
    /// <remarks>
    /// <para>This is also how an account joins the writer set, and how one that was removed joins it
    /// again.</para>
    /// <para>Allocating the revision and updating the writer are one atomic step. Revisions are strictly
    /// increasing across every writer in the order the steps commit, which is what makes a
    /// <c>listWriters</c> checkpoint safe to resume from: nothing can later appear below one.</para>
    /// </remarks>
    Task<SpaceWriteSequence?> RecordWriteAsync(
        SpaceUri space, Did repo, Tid repoRev, byte[] data, CancellationToken cancellationToken = default);

    /// <summary>Removes a repo from the writer set and sequences the removal in the space, as <see cref="RecordWriteAsync"/> does a write.</summary>
    /// <param name="repo">The DID of the account to remove.</param>
    /// <returns>The space revision assigned, or <see langword="null"/> when the repo is not in the writer set.</returns>
    /// <remarks>The entry stays behind, marked removed, for <see cref="ListWritersAsync"/> to report. It may be dropped after 72 hours.</remarks>
    Task<SpaceWriteSequence?> RemoveWriterAsync(SpaceUri space, Did repo, CancellationToken cancellationToken = default);

    /// <summary>Drops a deleted space's writer set and registrations. The space revision carries on from where it was should the space be created again.</summary>
    Task ClearSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default);

    /// <summary>Registers a syncer for a space's notifications, or renews its registration.</summary>
    /// <param name="endpoint">The syncer's endpoint and token.</param>
    /// <param name="expiresAt">When the registration lapses.</param>
    /// <param name="credentialId">The <c>jti</c> of the credential issued with it.</param>
    Task PutRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset expiresAt, string? credentialId = null, CancellationToken cancellationToken = default);

    /// <summary>Records that a syncer was told its registration lapsed. Does nothing if it has been renewed since.</summary>
    /// <param name="registration">The registration, as it was read.</param>
    Task MarkExpiryNotifiedAsync(
        SpaceUri space, SpaceNotifyRegistration registration, CancellationToken cancellationToken = default);

    /// <summary>Removes a registration. Idempotent.</summary>
    /// <param name="endpoint">The syncer's endpoint and token.</param>
    /// <param name="expiresAt">Remove it only if it still lapses at this instant, so that one renewed since is kept; <see langword="null"/> to remove it whatever it says.</param>
    Task RemoveRegistrationAsync(
        SpaceUri space, SpaceNotifyEndpoint endpoint, DateTimeOffset? expiresAt = null, CancellationToken cancellationToken = default);

    /// <summary>Lists a space's registrations, lapsed ones included.</summary>
    Task<IReadOnlyList<SpaceNotifyRegistration>> ListRegistrationsAsync(
        SpaceUri space, CancellationToken cancellationToken = default);
}

/// <summary>The reads a <em>repo host</em> serves for the permissioned repos it holds.</summary>
/// <remarks>
/// <para>Every method here is reached with a space credential the authority issued, verified by
/// <see cref="SpaceCredentialVerifier"/> before the call. A repo host does not re-evaluate the
/// authority's decision and has no way to: it holds no member list, and the protocol enumerates
/// no readers.</para>
/// <para><see cref="SpaceErrors.RepoNotFound"/> deliberately does not distinguish a member that
/// has never written from an account that is not a member at all. The protocol carries no reader
/// set, so a repo host has nothing else to say — and saying more would leak membership.</para>
/// </remarks>
public interface ISpaceRepoHost
{
    /// <summary>Reports whether an account's repo is hosted here.</summary>
    /// <param name="did">The account's DID.</param>
    /// <returns><see langword="true"/> when this host holds the account, whatever its status: deactivated and taken-down accounts count.</returns>
    /// <remarks>
    /// Answers whether a credential revocation addressed to <paramref name="did"/> is meant for this
    /// host (<c>notifyCredentialsRevoked</c>), so a host never records a revocation it was not sent.
    /// </remarks>
    Task<bool> HostsAccountAsync(Did did, CancellationToken cancellationToken = default);

    /// <summary>Returns the key an account's commits and records are authenticated with: the P-256 private key whose public half its DID document publishes as <c>#atproto_kem</c>.</summary>
    /// <param name="did">The account's DID.</param>
    /// <returns>The key, or <see langword="null"/> when this host has none for the account. The host keeps ownership: callers never dispose it.</returns>
    /// <remarks>Use a key of its own for this, not the account's <c>#atproto</c> signing key.</remarks>
    ValueTask<AtProtoKey?> GetKemKeyAsync(Did did, CancellationToken cancellationToken = default);

    /// <summary>Reads one record.</summary>
    /// <param name="repoDid">The DID of the account whose repo to read.</param>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <returns>The record, or <see langword="null"/> when there is none at that path.</returns>
    Task<GetSpaceRecordResponse?> GetRecordAsync(
        SpaceUri space, Did repoDid, Nsid collection, RecordKey rkey,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the records in an account's repo within a space.</summary>
    /// <param name="repoDid">The DID of the account whose repo to list.</param>
    /// <param name="collection">Restrict to one collection, or <see langword="null"/> for all.</param>
    /// <param name="excludeValues">Return only metadata.</param>
    /// <param name="limit">Maximum number of results.</param>
    /// <param name="cursor">Pagination cursor.</param>
    Task<ListSpaceRecordsResponse> ListRecordsAsync(
        SpaceUri space, Did repoDid, Nsid? collection, bool excludeValues, int limit,
        string? cursor, CancellationToken cancellationToken = default);

    /// <summary>Returns an account's current commit for a space.</summary>
    /// <param name="repoDid">The DID of the account.</param>
    /// <returns>The commit, or <see langword="null"/> when the account holds no repo here.</returns>
    /// <remarks>Build it with <see cref="SpaceRepoCommit.ToCommit"/>. The endpoint authenticates it to the reader.</remarks>
    Task<SpaceCommit?> GetLatestCommitAsync(
        SpaceUri space, Did repoDid, CancellationToken cancellationToken = default);

    /// <summary>Serializes an account's whole permissioned repo, for full-state recovery.</summary>
    /// <param name="repoDid">The DID of the account.</param>
    /// <returns>The archive and its commit, or <see langword="null"/> when the account holds no repo here.</returns>
    /// <remarks>Build the archive with <see cref="SpaceRepoStar.Serialize"/>.</remarks>
    Task<SpaceRepoContent?> GetRepoAsync(
        SpaceUri space, Did repoDid, CancellationToken cancellationToken = default);

    /// <summary>Returns a page of an account's operation log for a space.</summary>
    /// <param name="repoDid">The DID of the account.</param>
    /// <param name="since">Return operations after this revision.</param>
    /// <param name="excludeValues">Return operation metadata only.</param>
    /// <param name="limit">Maximum number of operations.</param>
    /// <param name="cursor">Opaque pagination cursor; takes precedence over <paramref name="since"/>.</param>
    /// <returns>The page, or <see langword="null"/> when the account holds no repo here.</returns>
    /// <remarks>
    /// The oplog is a transport optimization, not a committed data structure: a host may compact
    /// or drop it, and a <paramref name="since"/> it can no longer serve is an expected condition
    /// rather than an error. Answer such a request by returning the window that <em>is</em>
    /// retained together with the current commit — the syncer's digest comparison will disagree
    /// and it will recover through <see cref="GetRepoAsync"/> on its own.
    /// </remarks>
    Task<ListSpaceRepoOpsResponse?> ListRepoOpsAsync(
        SpaceUri space, Did repoDid, Tid? since, bool excludeValues, int limit, string? cursor,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the CIDs of blobs referenced by an account's records within a space.</summary>
    /// <param name="repoDid">The DID of the account.</param>
    /// <param name="limit">Maximum number of results.</param>
    /// <param name="cursor">Pagination cursor.</param>
    Task<ListSpaceBlobsResponse> ListBlobsAsync(
        SpaceUri space, Did repoDid, int limit, string? cursor,
        CancellationToken cancellationToken = default);

    /// <summary>Reads a blob referenced from a record in a space.</summary>
    /// <param name="repoDid">The DID of the account whose repo references the blob.</param>
    /// <param name="cid">The blob's CID.</param>
    /// <returns>The blob, or <see langword="null"/> when the repo does not reference it in this space.</returns>
    /// <remarks>
    /// The reference check is the access check. A blob is not uploaded through this namespace —
    /// it is uploaded with <c>com.atproto.repo.uploadBlob</c> and merely referenced by a
    /// permissioned record — so serving one on the basis of its CID alone would hand out any
    /// blob the account holds to anyone with a credential for any of its spaces.
    /// </remarks>
    Task<SpaceBlobContent?> GetBlobAsync(
        SpaceUri space, Did repoDid, Cid cid, CancellationToken cancellationToken = default);
}

/// <summary>A permissioned repo in its serialized form.</summary>
/// <param name="Commit">The commit in the archive's metadata.</param>
/// <param name="Content">The STAR archive. The routing disposes the stream after writing it.</param>
public sealed record SpaceRepoContent(SpaceCommit Commit, Stream Content);

/// <summary>A blob served from a permissioned repo.</summary>
/// <param name="Content">The blob bytes. The routing disposes the stream after writing it.</param>
/// <param name="MimeType">The blob's MIME type, as recorded when it was uploaded.</param>
/// <param name="Length">The blob's length when known.</param>
public sealed record SpaceBlobContent(Stream Content, string MimeType, long? Length = null);
