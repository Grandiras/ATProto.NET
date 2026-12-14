using System.Runtime.CompilerServices;
using ATProtoNet.Crypto;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Com.AtProto.Space;

/// <summary>Client for <c>com.atproto.space.*</c> XRPC endpoints — Atproto Spaces, the protocol for permissioned data.</summary>
/// <remarks>
/// <para>Permissioned data is AT Protocol's second data protocol, alongside public broadcast.
/// It keeps the same shape — DID-based authority, per-user repos, Lexicon-typed records,
/// applications crawling hosts to build views — but adds an access perimeter: a
/// <see cref="SpaceUri">space</see>. It provides <b>access control, not confidentiality</b>;
/// data is not end-to-end encrypted, and every service that handles it can read it.</para>
/// <para>The methods here fall into four groups by who serves them:</para>
/// <list type="bullet">
/// <item><description><b>PDS methods</b> — <see cref="GetDelegationTokenAsync"/>,
/// <see cref="ListSpacesAsync"/>, the record writes, and creating and managing spaces. Served by the
/// authenticated account's own PDS, to an OAuth session with a covering <c>space:</c> scope or one
/// signed in with the account's main password. An app password is refused.</description></item>
/// <item><description><b>Repo methods</b> — <see cref="GetRecordAsync(SpaceUri, Did, Nsid, RecordKey, CancellationToken)"/>,
/// <see cref="ListRecordsAsync"/>, <see cref="GetRepoAsync"/>, <see cref="ListRepoOpsAsync"/>,
/// and the rest of the read/sync surface. Served by whichever host holds the repo, and accept
/// either a session (for the caller's own repo) or a space credential (for a syncer).</description></item>
/// <item><description><b>Host methods</b> — <see cref="AuthorizeSpaceSyncAsync"/> and
/// <see cref="ListWritersAsync"/>. Served by the space authority.</description></item>
/// <item><description><b>Notifications</b> between services: <see cref="NotifyRepoUpdateAsync"/> and
/// <see cref="NotifyCredentialsRevokedAsync"/>.</description></item>
/// </list>
/// <para>Reading <em>another member's</em> repo needs a space credential, which is bound to a key
/// and cannot be presented as a bearer token. <see cref="SpaceCredentialProvider"/> runs that
/// exchange and hands out a <see cref="SpaceReader"/> whose client presents it, and
/// <see cref="SpaceSyncer"/> drives sync on top of it.</para>
/// <para>On a <see cref="SpaceReader"/>'s client, the methods that return a commit or a single record
/// also ask the host for a MAC and check it against the author's <c>#atproto_kem</c> key, throwing a
/// <see cref="SpaceRepoVerificationException"/> when it does not verify.</para>
/// </remarks>
public sealed class SpaceClient
{
    private readonly XrpcClient _xrpc;

    // Resolves the authors whose commits and records are verified; null on a session's client, which reads
    // only its own account's repo.
    private readonly IDidResolver? _authors;

    internal SpaceClient(XrpcClient xrpc, IDidResolver? authors = null)
    {
        _xrpc = xrpc;
        _authors = authors;
    }

    // ── Credentials ──────────────────────────────────────────

    /// <summary>Mints a delegation token for a space, proving this application is acting on the user's behalf. Served by the user's own PDS.</summary>
    /// <param name="space">The space the token is for.</param>
    /// <remarks>
    /// The token asserts only the user-to-app delegation; it says nothing about whether the
    /// user is a member of the space, which is the authority's determination. It is single-use,
    /// short-lived, and addressed to the space authority — exchange it promptly via
    /// <see cref="AuthorizeSpaceSyncAsync"/>. The session must hold a covering <c>space:</c>
    /// scope with a <c>read</c> grant; <c>read_self</c> alone does not confer this method.
    /// </remarks>
    public Task<GetDelegationTokenResponse> GetDelegationTokenAsync(
        SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.QueryAsync<GetDelegationTokenResponse>(
            "com.atproto.space.getDelegationToken",
            new XrpcParams()
                .Add("space", space),
            cancellationToken: cancellationToken);
    }

    /// <summary>Obtains a space credential, optionally registering for notifications. Called on the space authority's host.</summary>
    /// <param name="request">The space, the key to bind the credential to, and whatever proves the caller may read it.</param>
    /// <remarks>
    /// This is the raw endpoint. Use <see cref="SpaceCredentialProvider"/> for the whole exchange,
    /// including the key, the delegation token and credential caching.
    /// </remarks>
    public Task<AuthorizeSpaceSyncResponse> AuthorizeSpaceSyncAsync(
        AuthorizeSpaceSyncRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        return _xrpc.ProcedureAsync<AuthorizeSpaceSyncResponse>(
            "com.atproto.space.authorizeSpaceSync", request, cancellationToken: cancellationToken);
    }

    // ── Managing spaces ──────────────────────────────────────

    /// <summary>Creates a space under the authenticated account's DID, which becomes its authority.</summary>
    /// <param name="spaceType">The space type.</param>
    /// <param name="policy">Who may read the space, and whose writes are part of it.</param>
    /// <param name="skey">The space key. A TID is generated when omitted.</param>
    /// <returns>The space.</returns>
    /// <remarks>Needs a <c>space:</c> scope with <c>manage=create</c>. The key of a deleted space may be used again, which makes the records its members still hold readable under the new space's policy.</remarks>
    public async Task<SpaceUri> CreateSpaceAsync(
        Nsid spaceType, SpacePolicy policy, RecordKey? skey = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(spaceType);
        ArgumentNullException.ThrowIfNull(policy);

        var created = await _xrpc.ProcedureAsync<SpaceReference>(
            "com.atproto.space.createSpace",
            new CreateSpaceRequest { SpaceType = spaceType, Policy = policy, Skey = skey },
            cancellationToken: cancellationToken).ConfigureAwait(false);
        return created.Space;
    }

    /// <summary>Gets a space's current policy. Only its authority may.</summary>
    public Task<GetSpaceResponse> GetSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.QueryAsync<GetSpaceResponse>(
            "com.atproto.space.getSpace", new XrpcParams().Add("space", space), cancellationToken: cancellationToken);
    }

    /// <summary>Replaces a space's policy wholesale. Needs <c>manage=update</c>.</summary>
    /// <param name="policy">The new policy. One of another kind discards the old one's state, such as a member list.</param>
    public Task UpdateSpaceAsync(SpaceUri space, SpacePolicy policy, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(policy);

        return _xrpc.ProcedureAsync(
            "com.atproto.space.updateSpace",
            new UpdateSpaceRequest { Space = space, Policy = policy },
            cancellationToken: cancellationToken);
    }

    /// <summary>Deletes a space and the authority's own repo in it. Needs <c>manage=delete</c>. Deleting a deleted space succeeds.</summary>
    /// <remarks>
    /// The other members' records stay in their own repos, where they become unreadable to everyone but
    /// their author; each member clears theirs with <see cref="ClearRecordsAsync"/>. A syncer asking for
    /// a credential is answered <see cref="SpaceErrors.SpaceDeleted"/>.
    /// </remarks>
    public Task DeleteSpaceAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.ProcedureAsync(
            "com.atproto.space.deleteSpace", new SpaceReference(space), cancellationToken: cancellationToken);
    }

    /// <summary>Removes an account from a space's writer set, under any policy. Needs <c>manage=update</c>. Does nothing when it is not in the set.</summary>
    /// <param name="repo">The DID of the account to remove.</param>
    /// <remarks>The removal is sent to registered syncers. The account is added back when it makes another authorized write.</remarks>
    public Task RemoveWriterAsync(SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return _xrpc.ProcedureAsync(
            "com.atproto.space.removeWriter", new SpaceRepoRequest(space, repo), cancellationToken: cancellationToken);
    }

    // ── Discovery ────────────────────────────────────────────

    /// <summary>Lists one page of the spaces the authenticated account holds a repo in or is the authority of.</summary>
    /// <param name="spaceType">Filter to spaces of this type.</param>
    /// <param name="spaceDid">Filter to spaces under this authority.</param>
    /// <param name="limit">Maximum number of results per page (1–100, default 50).</param>
    /// <param name="cursor">Pagination cursor.</param>
    /// <remarks>
    /// This does not list the spaces the account is merely a member of: membership is the authority's
    /// business, and the account's PDS never sees it. An OAuth session's scope must cover the filter, so
    /// an unfiltered listing needs <c>space:*?authority=*</c>.
    /// </remarks>
    public Task<ListSpacesResponse> ListSpacesAsync(
        Nsid? spaceType = null,
        Did? spaceDid = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default) =>
        _xrpc.QueryAsync<ListSpacesResponse>(
            "com.atproto.space.listSpaces",
            new XrpcParams()
                .Add("spaceType", spaceType)
                .Add("spaceDid", spaceDid)
                .Add("limit", limit)
                .Add("cursor", cursor),
            cancellationToken: cancellationToken);

    /// <summary>Lists one page of a space's writer set: the repos that hold data in it. Served by the space host, for a space credential.</summary>
    /// <param name="limit">Maximum number of results per page (1–1000, default 100).</param>
    /// <param name="cursor">
    /// A <c>spaceRev</c> checkpoint, exclusive: the cursor of a previous page, or a <c>spaceRev</c>
    /// already processed.
    /// </param>
    /// <remarks>
    /// <para>This is the sync boundary, not an access-control list: it enumerates accounts that
    /// have <em>written at least one record</em>, never the broader set allowed to write and
    /// never readers, which the protocol does not enumerate at all.</para>
    /// <para>It is also only what the authority claims, kept current by the notifications
    /// it has received. A listed account's repo host is the source of truth. Entries come
    /// in ascending <c>spaceRev</c> order and <paramref name="cursor"/> is an exclusive <c>spaceRev</c>
    /// checkpoint, so a syncer resumes from the last one it processed and re-syncs only what advanced
    /// (<see cref="SpaceSyncer.ListChangedReposAsync"/>). A removal may be forgotten after 72 hours, so
    /// with an older checkpoint list the whole set and drop the repos missing from it.</para>
    /// </remarks>
    public Task<ListSpaceWritersResponse> ListWritersAsync(
        SpaceUri space,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.QueryAsync<ListSpaceWritersResponse>(
            "com.atproto.space.listWriters",
            new XrpcParams()
                .Add("space", space)
                .Add("limit", limit)
                .Add("cursor", cursor),
            cancellationToken: cancellationToken);
    }

    /// <summary>Enumerates the updates in a space's writer set, fetching pages as needed.</summary>
    /// <param name="after">List only what advanced after this <c>spaceRev</c>; <see langword="null"/> for the whole set.</param>
    /// <param name="pageSize">Repos per request (1–1000); <see langword="null"/> for the server default.</param>
    /// <remarks>
    /// A <see cref="SpaceRepoRemoved"/> entry is a repo that is <em>not</em> part of the space any more. A
    /// repo updated while enumerating may be yielded again, in which case its last entry counts. Entries of
    /// a kind this SDK version does not model are skipped.
    /// </remarks>
    public async IAsyncEnumerable<SpaceWriterUpdate> EnumerateWritersAsync(
        SpaceUri space,
        Tid? after = null,
        int? pageSize = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        var updates = Pagination.EnumerateAsync<ListSpaceWritersResponse, SpaceUpdate>(
            (cursor, ct) => ListWritersAsync(space, pageSize, cursor ?? after?.Value, ct), cancellationToken);
        await foreach (var update in updates.ConfigureAwait(false))
            if (update is SpaceWriterUpdate writer)
                yield return writer;
    }

    // ── Reads ────────────────────────────────────────────────

    /// <summary>Gets a single record from a permissioned repo.</summary>
    /// <param name="repo">The DID of the account whose repo to read from.</param>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    public Task<GetSpaceRecordResponse> GetRecordAsync(
        SpaceUri space,
        Did repo,
        Nsid collection,
        RecordKey rkey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(rkey);

        var uri = space.Record(repo, collection, rkey);
        return VerifiedAsync(
            repo,
            SpaceMacProfile.Record,
            options => _xrpc.QueryAsync<GetSpaceRecordResponse>(
                "com.atproto.space.getRecord",
                new XrpcParams()
                    .Add("space", space)
                    .Add("repo", repo)
                    .Add("collection", collection)
                    .Add("rkey", rkey),
                options,
                cancellationToken),
            (record, mac) =>
            {
                if (record.Uri != uri)
                    throw new SpaceRepoVerificationException($"The host answered with {record.Uri}, not {uri}.");
                SpaceMac.VerifyRecord(uri, record.Cid, mac.Header, mac.KeyShare, mac.SharedSecret);
                if (!SpaceRecordCbor.HasCid(record.Value, record.Cid))
                    throw new SpaceRepoVerificationException($"The value of {uri} does not match its CID.");
                return record;
            },
            cancellationToken);
    }

    /// <summary>Gets the record a space record URI names.</summary>
    /// <param name="uri">The record's URI, which names its space, author, collection and key.</param>
    public Task<GetSpaceRecordResponse> GetRecordAsync(
        SpaceRecordUri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return GetRecordAsync(uri.Space, uri.Author, uri.Collection, uri.Rkey, cancellationToken);
    }

    /// <summary>Lists one page of the records in an account's repo within a space.</summary>
    /// <param name="repo">The DID of the account whose repo to list.</param>
    /// <param name="collection">Restrict to one collection. Lists across all collections when omitted.</param>
    /// <param name="excludeValues">
    /// Return only metadata (collection, rkey, cid). Combined with <c>getLatestCommit</c> this
    /// is the cheap way to heal a copy that has diverged only slightly: diff the listing against
    /// what you hold and fetch just the differing records.
    /// </param>
    /// <param name="limit">Maximum number of results per page (1–1000, default 50).</param>
    /// <param name="cursor">Pagination cursor.</param>
    /// <remarks>A listing is not covered by a MAC, unlike <see cref="GetRepoAsync"/> and <see cref="ListRepoOpsAsync"/>.</remarks>
    public Task<ListSpaceRecordsResponse> ListRecordsAsync(
        SpaceUri space,
        Did repo,
        Nsid? collection = null,
        bool? excludeValues = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return _xrpc.QueryAsync<ListSpaceRecordsResponse>(
            "com.atproto.space.listRecords",
            new XrpcParams()
                .Add("space", space)
                .Add("repo", repo)
                .Add("collection", collection)
                .Add("excludeValues", excludeValues)
                .Add("limit", limit)
                .Add("cursor", cursor),
            cancellationToken: cancellationToken);
    }

    /// <summary>Enumerates every record in an account's repo within a space, fetching pages as needed.</summary>
    /// <param name="repo">The DID of the account whose repo to list.</param>
    /// <param name="collection">Restrict to one collection.</param>
    /// <param name="excludeValues">Return only metadata.</param>
    /// <param name="pageSize">Records per request (1–1000); <see langword="null"/> for the server default.</param>
    public IAsyncEnumerable<SpaceRecordView> EnumerateRecordsAsync(
        SpaceUri space,
        Did repo,
        Nsid? collection = null,
        bool? excludeValues = null,
        int? pageSize = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return Pagination.EnumerateAsync<ListSpaceRecordsResponse, SpaceRecordView>(
            (cursor, ct) => ListRecordsAsync(space, repo, collection, excludeValues, pageSize, cursor, ct),
            cancellationToken);
    }

    /// <summary>Gets the current commit of an account's repo within a space.</summary>
    /// <param name="repo">The DID of the account.</param>
    public Task<GetSpaceLatestCommitResponse> GetLatestCommitAsync(
        SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return VerifiedAsync(
            repo,
            SpaceMacProfile.Commit,
            options => _xrpc.QueryAsync<GetSpaceLatestCommitResponse>(
                "com.atproto.space.getLatestCommit",
                new XrpcParams()
                    .Add("space", space)
                    .Add("repo", repo),
                options,
                cancellationToken),
            (response, mac) =>
            {
                VerifyCommit(response.Commit, space, repo, mac);
                return response;
            },
            cancellationToken);
    }

    /// <summary>Downloads an account's whole permissioned repo as a STAR archive, for full-state recovery or migration.</summary>
    /// <param name="repo">The DID of the account.</param>
    /// <returns>The download, which the caller disposes. <see cref="SpaceRepoResponse.ReadAsync"/> reads and verifies it.</returns>
    public Task<SpaceRepoResponse> GetRepoAsync(SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return VerifiedAsync(
            repo,
            SpaceMacProfile.Commit,
            async options => new SpaceRepoResponse(
                await _xrpc.DownloadAsync(
                    "com.atproto.space.getRepo",
                    new XrpcParams()
                        .Add("space", space)
                        .Add("repo", repo),
                    options,
                    cancellationToken).ConfigureAwait(false),
                space, repo, commit: null),
            // The MAC covers the commit in the headers; reading the archive checks its own against that.
            (response, mac) => response.WithCommit(AuthenticateCommit(space, repo, mac)),
            cancellationToken);
    }

    /// <summary>Lists an account's operation log for a space, the primary incremental sync mechanism.</summary>
    /// <param name="repo">The DID of the account.</param>
    /// <param name="since">Return operations after this revision — the caller's own sync position.</param>
    /// <param name="excludeValues">Return operation metadata only, without inlined record values.</param>
    /// <param name="limit">Maximum number of operations per page (1–1000, default 100).</param>
    /// <param name="cursor">Opaque pagination cursor. Takes precedence over <paramref name="since"/>.</param>
    /// <remarks>
    /// <para>The oplog is a transport optimization, not a committed data structure. A host may
    /// compact or drop it, and it does not survive account migration, so omitting
    /// <paramref name="since"/> returns whatever window is retained rather than the repo's full
    /// history. A syncer whose <paramref name="since"/> is no longer available falls back to
    /// <see cref="GetRepoAsync"/>.</para>
    /// <para>Every page carries the repo's current commit. After the last one, the page without a
    /// cursor, a syncer compares it with its own running set hash.</para>
    /// </remarks>
    public Task<ListSpaceRepoOpsResponse> ListRepoOpsAsync(
        SpaceUri space,
        Did repo,
        Tid? since = null,
        bool? excludeValues = null,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return VerifiedAsync(
            repo,
            SpaceMacProfile.Commit,
            options => _xrpc.QueryAsync<ListSpaceRepoOpsResponse>(
                "com.atproto.space.listRepoOps",
                new XrpcParams()
                    .Add("space", space)
                    .Add("repo", repo)
                    .Add("since", since)
                    .Add("excludeValues", excludeValues)
                    .Add("limit", limit)
                    .Add("cursor", cursor),
                options,
                cancellationToken),
            (page, mac) =>
            {
                VerifyCommit(page.Commit, space, repo, mac);
                return page;
            },
            cancellationToken);
    }

    /// <summary>Downloads a blob referenced from a record in a permissioned space.</summary>
    /// <param name="repo">The DID of the account whose repo holds the blob.</param>
    /// <param name="cid">The blob's CID.</param>
    /// <remarks>
    /// Blobs are not uploaded through this namespace. A space record references a blob uploaded
    /// with <c>com.atproto.repo.uploadBlob</c>, so a client writing blob-bearing records into a
    /// space needs a <c>blob:</c> permission alongside its <c>space:</c> one.
    /// </remarks>
    /// <returns>The blob's bytes and declared media type, which the caller disposes.</returns>
    public Task<XrpcStreamResponse> GetBlobAsync(
        SpaceUri space, Did repo, Cid cid, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(cid);

        return _xrpc.DownloadAsync(
            "com.atproto.space.getBlob",
            new XrpcParams()
                .Add("space", space)
                .Add("repo", repo)
                .Add("cid", cid),
            cancellationToken: cancellationToken);
    }

    /// <summary>Lists one page of the CIDs of blobs referenced by an account's records within a space.</summary>
    /// <param name="repo">The DID of the account.</param>
    /// <param name="limit">Maximum number of results per page (1–1000, default 500).</param>
    /// <param name="cursor">Pagination cursor.</param>
    /// <remarks>
    /// Scoped to one space. Blobs behind permissioned records are never enumerated by
    /// <c>com.atproto.sync.listBlobs</c>, which is unauthenticated.
    /// </remarks>
    public Task<ListSpaceBlobsResponse> ListBlobsAsync(
        SpaceUri space,
        Did repo,
        int? limit = null,
        string? cursor = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return _xrpc.QueryAsync<ListSpaceBlobsResponse>(
            "com.atproto.space.listBlobs",
            new XrpcParams()
                .Add("space", space)
                .Add("repo", repo)
                .Add("limit", limit)
                .Add("cursor", cursor),
            cancellationToken: cancellationToken);
    }

    // What a response's MAC is checked with: its headers, and the key share and secret it was asked for with.
    private readonly record struct MacContext(Func<string, string?> Header, string KeyShare, byte[] SharedSecret);

    // Sends a read whose response a repo host authenticates with a MAC, and verifies it.
    //
    // A MAC that fails is asked for once more under the author's DID document fetched afresh, since the
    // account may have rotated its #atproto_kem key. Each request uses a key share of its own.
    //
    // send: Sends the request with these options.
    //
    // verify: Checks the response, throwing SpaceRepoVerificationException on failure.
    private async Task<T> VerifiedAsync<T>(
        Did author,
        SpaceMacProfile profile,
        Func<XrpcCallOptions?, Task<T>> send,
        Func<T, MacContext, T> verify,
        CancellationToken cancellationToken)
    {
        if (_authors is null)
            return await send(null).ConfigureAwait(false);

        try
        {
            return await AttemptAsync(await _authors.ResolveAsync(author, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch (SpaceRepoVerificationException)
        {
            return await AttemptAsync(await _authors.RefreshAsync(author, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }

        async Task<T> AttemptAsync(DidDocument document)
        {
            if (document.TryGetVerificationKey(SpaceAuthority.KemKeyId, out var kemKey) != DidDocumentEntryStatus.Found ||
                !AtProtoCrypto.IsP256DidKey(kemKey!))
                throw new SpaceRepoVerificationException($"'{author}' publishes no usable {SpaceAuthority.KemKeyId} key.");

            var (keyShare, sharedSecret) = ("", Array.Empty<byte>());
            Func<string, string?> header = _ => null;
            var response = await send(new XrpcCallOptions
            {
                // A secret is for one request, and a retry is another.
                OnRequest = headers =>
                {
                    (keyShare, sharedSecret) = SpaceKem.Encapsulate(kemKey!);
                    headers.TryAddWithoutValidation(SpaceMac.RequestHeader, SpaceMac.FormatRequest(profile, keyShare));
                },
                OnResponse = message => header = name =>
                    message.Headers.TryGetValues(name, out var values) ? string.Join(", ", values) : null,
            }).ConfigureAwait(false);

            try
            {
                return verify(response, new MacContext(header, keyShare, sharedSecret));
            }
            catch
            {
                (response as IDisposable)?.Dispose();
                throw;
            }
        }
    }

    // The commit a response's MAC vouches for, which must be one for the repo that was asked for.
    private static SpaceCommit AuthenticateCommit(SpaceUri space, Did repo, MacContext mac)
    {
        var commit = SpaceMac.VerifyCommit(mac.Header, mac.KeyShare, mac.SharedSecret);
        commit.RequireFor(space, repo);
        return commit;
    }

    private static void VerifyCommit(SpaceCommit commit, SpaceUri space, Did repo, MacContext mac)
    {
        if (!commit.Describes(AuthenticateCommit(space, repo, mac)))
            throw new SpaceRepoVerificationException("The commit does not match its MAC.");
    }

    // ── Writes ───────────────────────────────────────────────

    /// <summary>Creates a record in the caller's permissioned repo for a space.</summary>
    /// <param name="repo">The DID of the repo to write to (the authenticated member).</param>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="record">The record. Must carry a <c>$type</c>.</param>
    /// <param name="rkey">The record key. Generated by the host when omitted.</param>
    /// <param name="validate">Lexicon validation behaviour; <see langword="null"/> validates known Lexicons only.</param>
    /// <remarks>Writes accept only an OAuth credential — a write is attributed to the authoring user.</remarks>
    public Task<SpaceWriteResult> CreateRecordAsync(
        SpaceUri space,
        Did repo,
        Nsid collection,
        object record,
        RecordKey? rkey = null,
        bool? validate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(record);

        return _xrpc.ProcedureAsync<SpaceWriteResult>(
            "com.atproto.space.createRecord",
            new CreateSpaceRecordRequest(
                Space: space,
                Repo: repo,
                Collection: collection,
                Rkey: rkey,
                Validate: validate,
                Record: record),
            cancellationToken: cancellationToken);
    }

    /// <summary>Creates or updates a record in the caller's permissioned repo for a space.</summary>
    /// <param name="repo">The DID of the repo to write to (the authenticated member).</param>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    /// <param name="record">The record to write.</param>
    /// <param name="validate">Lexicon validation behaviour; <see langword="null"/> validates known Lexicons only.</param>
    public Task<SpaceWriteResult> PutRecordAsync(
        SpaceUri space,
        Did repo,
        Nsid collection,
        RecordKey rkey,
        object record,
        bool? validate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(rkey);
        ArgumentNullException.ThrowIfNull(record);

        return _xrpc.ProcedureAsync<SpaceWriteResult>(
            "com.atproto.space.putRecord",
            new PutSpaceRecordRequest(
                Space: space,
                Repo: repo,
                Collection: collection,
                Rkey: rkey,
                Validate: validate,
                Record: record),
            cancellationToken: cancellationToken);
    }

    /// <summary>Deletes a record from the caller's permissioned repo, or ensures it does not exist. Succeeds whether or not the record was present.</summary>
    /// <param name="repo">The DID of the repo to delete from (the authenticated member).</param>
    /// <param name="collection">The record collection NSID.</param>
    /// <param name="rkey">The record key.</param>
    public async Task DeleteRecordAsync(
        SpaceUri space,
        Did repo,
        Nsid collection,
        RecordKey rkey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(collection);
        ArgumentNullException.ThrowIfNull(rkey);

        await _xrpc.ProcedureAsync(
            "com.atproto.space.deleteRecord",
            new DeleteSpaceRecordRequest(Space: space, Repo: repo, Collection: collection, Rkey: rkey),
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Deletes the record a space record URI names from the caller's permissioned repo, or ensures it does not exist.</summary>
    /// <param name="uri">The record's URI. Its author must be the authenticated member.</param>
    public Task DeleteRecordAsync(SpaceRecordUri uri, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uri);
        return DeleteRecordAsync(uri.Space, uri.Author, uri.Collection, uri.Rkey, cancellationToken);
    }

    /// <summary>Applies a batch of creates, updates, and deletes to one permissioned repo atomically.</summary>
    /// <param name="repo">The DID of the repo to write to (the authenticated member).</param>
    /// <param name="writes">The operations.</param>
    /// <param name="validate">Lexicon validation behaviour across all operations.</param>
    /// <remarks>
    /// The batch lands under a single revision, which is how a syncer recognises the operations
    /// as one atomic change: entries sharing a <c>rev</c> belong together.
    /// </remarks>
    public Task<ApplySpaceWritesResponse> ApplyWritesAsync(
        SpaceUri space,
        Did repo,
        IEnumerable<SpaceWriteOp> writes,
        bool? validate = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(writes);

        return _xrpc.ProcedureAsync<ApplySpaceWritesResponse>(
            "com.atproto.space.applyWrites",
            new ApplySpaceWritesRequest(Space: space, Repo: repo, Validate: validate, Writes: [.. writes]),
            cancellationToken: cancellationToken);
    }

    /// <summary>Deletes every record in the caller's permissioned repo for a space at once. It works on a space that was deleted, too.</summary>
    /// <param name="repo">The DID of the repo to clear (the authenticated member).</param>
    /// <remarks>Records a PDS publishes from a space's configuration stay in its authority's repo.</remarks>
    public Task ClearRecordsAsync(SpaceUri space, Did repo, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);

        return _xrpc.ProcedureAsync(
            "com.atproto.space.clearRecords", new SpaceRepoRequest(space, repo), cancellationToken: cancellationToken);
    }

    // ── Account migration ────────────────────────────────────

    /// <summary>Imports the authenticated account's repo in a space from a STAR archive, replacing what the host held of it.</summary>
    /// <param name="star">The archive, as <see cref="GetRepoAsync"/> on the old host returned it (<see cref="SpaceRepoResponse.Content"/>).</param>
    /// <remarks>Import a space the account is the authority of with <see cref="ImportSpaceMetaAsync"/> first. Blobs are copied separately.</remarks>
    public Task ImportRepoAsync(Stream star, CancellationToken cancellationToken = default) =>
        _xrpc.UploadAsync("com.atproto.space.importRepo", star, SpaceRepoStar.ContentType, cancellationToken: cancellationToken);

    /// <summary>Downloads the state a space's host keeps beside its records (policy, member list, writer set) as a STAR archive. Only the authority may.</summary>
    /// <returns>The archive, which the caller disposes.</returns>
    public Task<XrpcStreamResponse> ExportSpaceMetaAsync(SpaceUri space, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);

        return _xrpc.DownloadAsync(
            "com.atproto.space.exportSpaceMeta", new XrpcParams().Add("space", space), cancellationToken: cancellationToken);
    }

    /// <summary>Imports a space under the authenticated account from the archive <see cref="ExportSpaceMetaAsync"/> on the old host returned.</summary>
    /// <param name="star">The archive.</param>
    public Task ImportSpaceMetaAsync(Stream star, CancellationToken cancellationToken = default) =>
        _xrpc.UploadAsync("com.atproto.space.importSpaceMeta", star, SpaceRepoStar.ContentType, cancellationToken: cancellationToken);

    // ── Notifications between services ───────────────────────

    /// <summary>Tells a space host that a repo in one of its spaces advanced.</summary>
    /// <param name="repo">The DID of the account whose repo advanced.</param>
    /// <param name="repoRev">The repo's revision after the write.</param>
    /// <param name="data">The repo's commit digest (<see cref="SpaceCommit.Data"/>) after the write.</param>
    /// <remarks>
    /// Sent by a repo host with service auth from the writer, addressed to the space authority. A PDS
    /// does this for its accounts' writes by itself. Answers <see cref="SpaceErrors.SpaceNotFound"/>
    /// for an unknown space and <see cref="SpaceErrors.FutureRev"/> for a revision more than five
    /// minutes ahead.
    /// </remarks>
    public Task NotifyRepoUpdateAsync(
        SpaceUri space,
        Did repo,
        Tid repoRev,
        byte[] data,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(repo);
        ArgumentNullException.ThrowIfNull(repoRev);
        ArgumentNullException.ThrowIfNull(data);

        return _xrpc.ProcedureAsync(
            "com.atproto.space.notifyRepoUpdate",
            new NotifyRepoUpdateRequest { Space = space, Repo = repo, RepoRev = repoRev, Data = data },
            cancellationToken: cancellationToken);
    }

    /// <summary>Tells a repo host that a space's authority revoked credentials it had issued.</summary>
    /// <param name="space">The space the credentials grant access to.</param>
    /// <param name="credentials">The <c>jti</c> of each revoked credential: 1 to 100 non-empty identifiers, not the credentials themselves.</param>
    /// <remarks>
    /// Sent by the space authority with service auth, signed as the authority and addressed to a repo
    /// DID the receiving host holds (<c>aud</c>), for this method (<c>lxm</c>). The host then refuses
    /// each credential with <see cref="SpaceErrors.CredentialRevoked"/> until it would have expired
    /// anyway. Idempotent. Revoking is optional for an authority, since credentials are short-lived.
    /// </remarks>
    /// <exception cref="ArgumentException"><paramref name="credentials"/> is empty, longer than 100, or holds a blank identifier.</exception>
    public Task NotifyCredentialsRevokedAsync(
        SpaceUri space, IReadOnlyList<string> credentials, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(space);
        ArgumentNullException.ThrowIfNull(credentials);
        if (credentials.Count is 0 or > NotifyCredentialsRevokedRequest.MaxCredentials || credentials.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException(
                $"Revoke between 1 and {NotifyCredentialsRevokedRequest.MaxCredentials} credentials, each named by a non-blank jti.",
                nameof(credentials));

        return _xrpc.ProcedureAsync(
            "com.atproto.space.notifyCredentialsRevoked",
            new NotifyCredentialsRevokedRequest(space, credentials),
            cancellationToken: cancellationToken);
    }
}
