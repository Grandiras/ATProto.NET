using System.Text.Json;
using System.Text.Json.Serialization;
using ATProtoNet.Http;
using ATProtoNet.Identity;
using ATProtoNet.Models;
using ATProtoNet.Serialization;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Com.AtProto.Space;

// ── com.atproto.space.getDelegationToken ─────────────────────

/// <summary>Response from <c>getDelegationToken</c>.</summary>
public sealed class GetDelegationTokenResponse
{
    /// <summary>A signed JWT delegation token, single-use and short-lived (60 seconds by default), addressed to the space authority.</summary>
    [JsonPropertyName("token")]
    public required string Token { get; init; }
}

// ── com.atproto.space.authorizeSpaceSync ─────────────────────

/// <summary>Where a space host sends a syncer's notifications (<c>com.atproto.space.authorizeSpaceSync#notify</c>).</summary>
/// <param name="Endpoint">
/// The base HTTPS URL that <c>com.atproto.space.confirmRegistration</c> and
/// <c>com.atproto.space.notifySpaceUpdate</c> are called against.
/// </param>
/// <param name="Token">
/// A secret of at most 512 characters, which the space host sends with every call: the calls carry no
/// other authentication. Use a different one for each space, and keep it the same across authorizations,
/// since the endpoint and token together identify the registration.
/// </param>
public sealed record SpaceNotifyEndpoint(
    [property: JsonPropertyName("endpoint")] string Endpoint,
    [property: JsonPropertyName("token")] string Token)
{
    /// <summary>The endpoint; never the token.</summary>
    public override string ToString() => Endpoint;
}

/// <summary>Request body for <c>authorizeSpaceSync</c>.</summary>
public sealed class AuthorizeSpaceSyncRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The P-256 <c>did:key</c> to bind the credential to.</summary>
    [JsonPropertyName("credentialKey")]
    public required string CredentialKey { get; init; }

    /// <summary>A delegation token from <c>getDelegationToken</c>. Required unless the space may be read by anyone.</summary>
    [JsonPropertyName("delegationToken")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DelegationToken { get; init; }

    /// <summary>A client attestation JWT establishing the app's identity. Required only when the space gates on app identity.</summary>
    [JsonPropertyName("clientAttestation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientAttestation { get; init; }

    /// <summary>An endpoint to register for notifications of updates to the space. The registration lasts as long as the credential.</summary>
    [JsonPropertyName("notify")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpaceNotifyEndpoint? Notify { get; init; }
}

/// <summary>Response from <c>authorizeSpaceSync</c>.</summary>
public sealed class AuthorizeSpaceSyncResponse
{
    /// <summary>A signed JWT space credential, bound through its <c>cnf.kid</c> claim to the key in the request.</summary>
    [JsonPropertyName("credential")]
    public required string Credential { get; init; }

    /// <summary>The space's current revision, or <see langword="null"/> before its first update.</summary>
    [JsonPropertyName("spaceRev")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Tid? SpaceRev { get; init; }
}

// ── com.atproto.space.listSpaces ─────────────────────────────

/// <summary>A space the authenticated account holds a repo in or is the authority of.</summary>
public sealed class SpaceView : LexObject
{
    /// <summary>The space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The revision of the account's repo in the space, if it has one.</summary>
    [JsonPropertyName("repoRev")]
    public Tid? RepoRev { get; init; }

    /// <summary>The commit digest (<see cref="SpaceCommit.Data"/>) of the account's repo in the space, if it has one.</summary>
    [JsonPropertyName("data")]
    [JsonConverter(typeof(LexBytesJsonConverter))]
    public byte[]? Data { get; init; }

    /// <summary>The space's current revision. Only given to its authority.</summary>
    [JsonPropertyName("spaceRev")]
    public Tid? SpaceRev { get; init; }
}

/// <summary>Response from <c>listSpaces</c>.</summary>
public sealed record ListSpacesResponse : CursorPage<SpaceView>
{
    /// <summary>This page's spaces.</summary>
    [JsonPropertyName("spaces")]
    public required IReadOnlyList<SpaceView> Spaces { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<SpaceView> Items => Spaces;
}

// ── Updates to a space: listWriters and notifySpaceUpdate ────

/// <summary>An update to a space, as a space host lists it in <c>listWriters</c> or sends it to a syncer in <c>notifySpaceUpdate</c>.</summary>
/// <remarks>The union is open: a kind this SDK version does not model reads as an <see cref="UnknownSpaceUpdate"/>.</remarks>
[AtProtoUnion(typeof(UnknownSpaceUpdate))]
[JsonDerivedType(typeof(SpaceRepoWrite), "com.atproto.space.defs#repoWrite")]
[JsonDerivedType(typeof(SpaceRepoRemoved), "com.atproto.space.defs#repoRemoved")]
[JsonDerivedType(typeof(SpaceDeletedUpdate), "com.atproto.space.notifySpaceUpdate#spaceDeleted")]
[JsonDerivedType(typeof(SpaceRegistrationExpired), "com.atproto.space.notifySpaceUpdate#registrationExpired")]
public abstract class SpaceUpdate : LexObject;

/// <summary>An update to a space whose <c>$type</c> this SDK version does not model. It keeps the raw object; see <see cref="IUnknownUnionVariant"/>.</summary>
/// <param name="type">The object's <c>$type</c>.</param>
/// <param name="raw">The complete JSON object, including <c>$type</c>.</param>
public sealed class UnknownSpaceUpdate(string type, JsonElement raw) : SpaceUpdate, IUnknownUnionVariant
{
    /// <inheritdoc/>
    public string Type { get; } = UnknownUnionVariant.RequireType(type);

    /// <inheritdoc/>
    public JsonElement Raw { get; } = UnknownUnionVariant.RequireObject(raw);
}

/// <summary>A change to a space's writer set, at its place in the space's sequence: a <see cref="SpaceRepoWrite"/> or a <see cref="SpaceRepoRemoved"/>.</summary>
public abstract class SpaceWriterUpdate : SpaceUpdate
{
    /// <summary>The DID of the account whose repo it is.</summary>
    [JsonPropertyName("repo")]
    public required Did Repo { get; init; }

    /// <summary>The space revision of this update. <c>listWriters</c> lists entries in ascending order of it.</summary>
    [JsonPropertyName("spaceRev")]
    public required Tid SpaceRev { get; init; }

    /// <summary>The space revision before <see cref="SpaceRev"/>. Set on a notification, unless it is the space's first update; not set by <c>listWriters</c>.</summary>
    [JsonPropertyName("prevSpaceRev")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Tid? PrevSpaceRev { get; init; }
}

/// <summary>A repo advanced to a new revision.</summary>
public sealed class SpaceRepoWrite : SpaceWriterUpdate
{
    /// <summary>The repo's revision, as last reported to the authority. May lag the repo host, which is the source of truth.</summary>
    [JsonPropertyName("repoRev")]
    public required Tid RepoRev { get; init; }

    /// <summary>The repo's commit digest (<see cref="SpaceCommit.Data"/>), as last reported to the authority.</summary>
    [JsonPropertyName("data")]
    [JsonConverter(typeof(LexBytesJsonConverter))]
    public required byte[] Data { get; init; }
}

/// <summary>A repo was removed from the writer set, and is no longer part of the space. It is listed again if its account makes another authorized write.</summary>
public sealed class SpaceRepoRemoved : SpaceWriterUpdate;

/// <summary>The space was deleted. Confirm it by asking for a new credential, which answers <see cref="SpaceErrors.SpaceDeleted"/>, before dropping the space's data.</summary>
public sealed class SpaceDeletedUpdate : SpaceUpdate;

/// <summary>The syncer's registration expired. Sent once, in place of the first update after that; ask for a new credential to keep receiving notifications.</summary>
public sealed class SpaceRegistrationExpired : SpaceUpdate
{
    /// <summary>The space revision of the update this was sent in place of.</summary>
    [JsonPropertyName("spaceRev")]
    public required Tid SpaceRev { get; init; }
}

/// <summary>Response from <c>listWriters</c>: the writer set, in ascending <see cref="SpaceWriterUpdate.SpaceRev"/> order.</summary>
/// <remarks>
/// <see cref="CursorPage{T}.Cursor"/> is the last entry's <see cref="SpaceWriterUpdate.SpaceRev"/> on any
/// non-empty page, even a short one, and is omitted on an empty page: keep walking until an empty page,
/// and keep the previous checkpoint when it omits the cursor. A repo reappears if it was updated while
/// paginating.
/// </remarks>
public sealed record ListSpaceWritersResponse : CursorPage<SpaceUpdate>
{
    /// <summary>The latest update to each repo: a <see cref="SpaceRepoWrite"/>, or a <see cref="SpaceRepoRemoved"/> for one no longer in the writer set.</summary>
    [JsonPropertyName("repos")]
    public required IReadOnlyList<SpaceUpdate> Repos { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<SpaceUpdate> Items => Repos;
}

// ── com.atproto.space.getRecord / listRecords ────────────────

/// <summary>Response from <c>getRecord</c>.</summary>
public sealed class GetSpaceRecordResponse
{
    /// <summary>The record's space URI.</summary>
    [JsonPropertyName("uri")]
    public required SpaceRecordUri Uri { get; init; }

    /// <summary>The record's CID.</summary>
    [JsonPropertyName("cid")]
    public required Cid Cid { get; init; }

    /// <summary>The record's value.</summary>
    [JsonPropertyName("value")]
    public required JsonElement Value { get; init; }
}

/// <summary>A record listed from a permissioned repo.</summary>
public sealed class SpaceRecordView : LexObject
{
    /// <summary>The record collection NSID.</summary>
    [JsonPropertyName("collection")]
    public required Nsid Collection { get; init; }

    /// <summary>The record key.</summary>
    [JsonPropertyName("rkey")]
    public required RecordKey Rkey { get; init; }

    /// <summary>The record's CID.</summary>
    [JsonPropertyName("cid")]
    public required Cid Cid { get; init; }

    /// <summary>The record's value. Inlined by default; omitted when <c>excludeValues</c> was set.</summary>
    [JsonPropertyName("value")]
    public JsonElement? Value { get; init; }

    /// <summary>The record's path within the repo, <c>{collection}/{rkey}</c>.</summary>
    public string Path => $"{Collection}/{Rkey}";
}

/// <summary>Response from <c>listRecords</c>.</summary>
public sealed record ListSpaceRecordsResponse : CursorPage<SpaceRecordView>
{
    /// <summary>This page's records.</summary>
    [JsonPropertyName("records")]
    public required IReadOnlyList<SpaceRecordView> Records { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<SpaceRecordView> Items => Records;
}

// ── com.atproto.space.listBlobs ──────────────────────────────

/// <summary>Response from <c>listBlobs</c>.</summary>
public sealed record ListSpaceBlobsResponse : CursorPage<Cid>
{
    /// <summary>The CIDs of the blobs referenced by the repo's records in this space.</summary>
    [JsonPropertyName("cids")]
    public required IReadOnlyList<Cid> Cids { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<Cid> Items => Cids;
}

// ── com.atproto.space.getLatestCommit ────────────────────────

/// <summary>Response from <c>getLatestCommit</c>.</summary>
public sealed class GetSpaceLatestCommitResponse
{
    /// <summary>The repo's current commit.</summary>
    [JsonPropertyName("commit")]
    public required SpaceCommit Commit { get; init; }
}

// ── com.atproto.space.listRepoOps ────────────────────────────

/// <summary>A single operation in a permissioned repo's oplog.</summary>
/// <remarks>
/// <see cref="Cid"/> is <see langword="null"/> for a delete and <see cref="Prev"/> is
/// <see langword="null"/> for a create. Operations sharing a <see cref="Rev"/> were applied
/// atomically as one batch. Both are written even when null, as the Lexicon requires.
/// </remarks>
public sealed class SpaceRepoOpEntry : LexObject
{
    /// <summary>The revision this operation was written at.</summary>
    [JsonPropertyName("rev")]
    public required Tid Rev { get; init; }

    /// <summary>The record collection NSID.</summary>
    [JsonPropertyName("collection")]
    public required Nsid Collection { get; init; }

    /// <summary>The record key.</summary>
    [JsonPropertyName("rkey")]
    public required RecordKey Rkey { get; init; }

    /// <summary>The record's new CID, or <see langword="null"/> for a delete.</summary>
    [JsonPropertyName("cid")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Cid? Cid { get; init; }

    /// <summary>The record's previous CID, or <see langword="null"/> for a create.</summary>
    [JsonPropertyName("prev")]
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public Cid? Prev { get; init; }

    /// <summary>The record's current value, inlined for create and update operations. Omitted when <c>excludeValues</c> was set, for deletes, or when a later operation superseded it.</summary>
    [JsonPropertyName("value")]
    public JsonElement? Value { get; init; }

    /// <summary>Projects this entry onto the form <see cref="SpaceRepoCommit.ApplyOp"/> consumes.</summary>
    public SpaceRepoOp ToRepoOp() => new(Collection, Rkey, Cid, Prev);
}

/// <summary>Response from <c>listRepoOps</c>.</summary>
public sealed record ListSpaceRepoOpsResponse : CursorPage<SpaceRepoOpEntry>
{
    /// <summary>The operations after the requested revision, in order.</summary>
    [JsonPropertyName("ops")]
    public required IReadOnlyList<SpaceRepoOpEntry> Ops { get; init; }

    /// <summary>The repo's current commit, on every page. Compare it with a running set hash after applying the last page, the one without a <see cref="CursorPage{T}.Cursor"/>.</summary>
    [JsonPropertyName("commit")]
    public required SpaceCommit Commit { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<SpaceRepoOpEntry> Items => Ops;
}

// ── com.atproto.space.createRecord / putRecord / deleteRecord ──

/// <summary>Known values for a write's <c>validationStatus</c>.</summary>
public static class SpaceValidationStatus
{
    /// <summary>The record was validated against a known Lexicon.</summary>
    public const string Valid = "valid";

    /// <summary>The record's Lexicon is unknown to the host, so it was not validated.</summary>
    public const string Unknown = "unknown";
}

internal sealed record CreateSpaceRecordRequest(
    [property: JsonPropertyName("space")] [property: JsonPropertyOrder(0)] SpaceUri Space,
    [property: JsonPropertyName("repo")] [property: JsonPropertyOrder(1)] Did Repo,
    [property: JsonPropertyName("collection")] [property: JsonPropertyOrder(2)] Nsid Collection,
    [property: JsonPropertyName("record")] [property: JsonPropertyOrder(5)] object Record,
    [property: JsonPropertyName("rkey")]
    [property: JsonPropertyOrder(3)]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    RecordKey? Rkey = null,
    [property: JsonPropertyName("validate")]
    [property: JsonPropertyOrder(4)]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Validate = null);

internal sealed record PutSpaceRecordRequest(
    [property: JsonPropertyName("space")] [property: JsonPropertyOrder(0)] SpaceUri Space,
    [property: JsonPropertyName("repo")] [property: JsonPropertyOrder(1)] Did Repo,
    [property: JsonPropertyName("collection")] [property: JsonPropertyOrder(2)] Nsid Collection,
    [property: JsonPropertyName("rkey")] [property: JsonPropertyOrder(3)] RecordKey Rkey,
    [property: JsonPropertyName("record")] [property: JsonPropertyOrder(5)] object Record,
    [property: JsonPropertyName("validate")]
    [property: JsonPropertyOrder(4)]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Validate = null);

internal sealed record DeleteSpaceRecordRequest(
    [property: JsonPropertyName("space")] SpaceUri Space,
    [property: JsonPropertyName("repo")] Did Repo,
    [property: JsonPropertyName("collection")] Nsid Collection,
    [property: JsonPropertyName("rkey")] RecordKey Rkey);

/// <summary>Result of a single-record write into a space.</summary>
public sealed class SpaceWriteResult
{
    /// <summary>URI of the written record.</summary>
    [JsonPropertyName("uri")]
    public required SpaceRecordUri Uri { get; init; }

    /// <summary>The record's CID.</summary>
    [JsonPropertyName("cid")]
    public required Cid Cid { get; init; }

    /// <summary>Whether the record validated against a known Lexicon. See <see cref="SpaceValidationStatus"/>.</summary>
    [JsonPropertyName("validationStatus")]
    public string? ValidationStatus { get; init; }
}

// ── com.atproto.space.applyWrites ────────────────────────────

/// <summary>Base type for the operations in an <c>applyWrites</c> batch.</summary>
/// <remarks>The Lexicon marks this union closed, so an unrecognized <c>$type</c> is an error.</remarks>
[AtProtoUnion(Closed = true)]
[JsonDerivedType(typeof(SpaceCreateOp), "com.atproto.space.applyWrites#create")]
[JsonDerivedType(typeof(SpaceUpdateOp), "com.atproto.space.applyWrites#update")]
[JsonDerivedType(typeof(SpaceDeleteOp), "com.atproto.space.applyWrites#delete")]
public abstract class SpaceWriteOp : LexObject
{
    /// <summary>The NSID of the record collection.</summary>
    [JsonPropertyName("collection")]
    public required Nsid Collection { get; init; }
}

/// <summary>Creates a new record in the batch.</summary>
public sealed class SpaceCreateOp : SpaceWriteOp
{
    /// <summary>The record key. Generated by the host when omitted.</summary>
    [JsonPropertyName("rkey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordKey? Rkey { get; init; }

    /// <summary>The record value.</summary>
    [JsonPropertyName("value")]
    public required object Value { get; init; }
}

/// <summary>Updates an existing record in the batch.</summary>
public sealed class SpaceUpdateOp : SpaceWriteOp
{
    /// <summary>The record key.</summary>
    [JsonPropertyName("rkey")]
    public required RecordKey Rkey { get; init; }

    /// <summary>The record value.</summary>
    [JsonPropertyName("value")]
    public required object Value { get; init; }
}

/// <summary>Deletes an existing record in the batch.</summary>
public sealed class SpaceDeleteOp : SpaceWriteOp
{
    /// <summary>The record key.</summary>
    [JsonPropertyName("rkey")]
    public required RecordKey Rkey { get; init; }
}

internal sealed record ApplySpaceWritesRequest(
    [property: JsonPropertyName("space")] [property: JsonPropertyOrder(0)] SpaceUri Space,
    [property: JsonPropertyName("repo")] [property: JsonPropertyOrder(1)] Did Repo,
    [property: JsonPropertyName("writes")] [property: JsonPropertyOrder(3)] IReadOnlyList<SpaceWriteOp> Writes,
    [property: JsonPropertyName("validate")]
    [property: JsonPropertyOrder(2)]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? Validate = null);

/// <summary>One entry in an <c>applyWrites</c> result, in the order the writes were given.</summary>
public sealed class SpaceWriteOpResult : LexObject
{
    /// <summary>The discriminator naming which kind of result this is.</summary>
    [JsonPropertyName("$type")]
    public string? Type { get; init; }

    /// <summary>URI of the written record. Absent for a delete.</summary>
    [JsonPropertyName("uri")]
    public SpaceRecordUri? Uri { get; init; }

    /// <summary>The record's CID. Absent for a delete.</summary>
    [JsonPropertyName("cid")]
    public Cid? Cid { get; init; }

    /// <summary>Whether the record validated against a known Lexicon. See <see cref="SpaceValidationStatus"/>.</summary>
    [JsonPropertyName("validationStatus")]
    public string? ValidationStatus { get; init; }
}

/// <summary>Response from <c>applyWrites</c>.</summary>
public sealed class ApplySpaceWritesResponse
{
    /// <summary>The per-operation results, or <see langword="null"/> when the host returned none.</summary>
    [JsonPropertyName("results")]
    public IReadOnlyList<SpaceWriteOpResult>? Results { get; init; }
}

// ── com.atproto.space.clearRecords / removeWriter ────────────

internal sealed record SpaceRepoRequest(
    [property: JsonPropertyName("space")] SpaceUri Space,
    [property: JsonPropertyName("repo")] Did Repo);

// ── com.atproto.space.createSpace / updateSpace / deleteSpace / getSpace ──

/// <summary>Request body for <c>createSpace</c>.</summary>
public sealed class CreateSpaceRequest
{
    /// <summary>The NSID of the space type, describing the modality of the space.</summary>
    [JsonPropertyName("spaceType")]
    public required Nsid SpaceType { get; init; }

    /// <summary>The space key, distinguishing spaces of the same type under the same authority. A TID is generated when omitted.</summary>
    [JsonPropertyName("skey")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RecordKey? Skey { get; init; }

    /// <summary>Who may read the space, and whose writes are part of it.</summary>
    [JsonPropertyName("policy")]
    public required SpacePolicy Policy { get; init; }
}

/// <summary>Request body for <c>updateSpace</c>.</summary>
public sealed class UpdateSpaceRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The policy that replaces the current one wholesale.</summary>
    [JsonPropertyName("policy")]
    public required SpacePolicy Policy { get; init; }
}

/// <summary>A body that names a space and nothing else: the response from <c>createSpace</c> and the request for <c>deleteSpace</c>.</summary>
/// <param name="Space">The space.</param>
public sealed record SpaceReference([property: JsonPropertyName("space")] SpaceUri Space);

/// <summary>Response from <c>getSpace</c>: a space and its current policy.</summary>
public sealed class GetSpaceResponse
{
    /// <summary>The space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The space's current policy.</summary>
    [JsonPropertyName("policy")]
    public required SpacePolicy Policy { get; init; }
}

// ── Policies ─────────────────────────────────────────────────

/// <summary>A space's policy: how its authority decides who may read it, and whose writes it tracks.</summary>
/// <remarks>
/// <para>Every PDS supports three: <see cref="PersonalspacePolicy"/>, <see cref="MemberspacePolicy"/>
/// and <see cref="ManagedspacePolicy"/>. Under each, the authority's own account may always read and
/// write. Write access decides whose repos are in the writer set; it cannot stop anyone writing
/// into their own repo.</para>
/// <para>A group host (Atmosphere Groups) serves one more, <see cref="Org.Atgrp.GroupSpacePolicy"/>, which
/// decides access by the group's roles.</para>
/// <para>The union is open: a policy this SDK version does not model reads as an
/// <see cref="UnknownSpacePolicy"/>. A host refuses one it does not implement with
/// <see cref="SpaceErrors.UnsupportedPolicy"/>.</para>
/// </remarks>
[AtProtoUnion(typeof(UnknownSpacePolicy))]
[JsonDerivedType(typeof(PersonalspacePolicy), "com.atproto.personalspace.policy")]
[JsonDerivedType(typeof(MemberspacePolicy), "com.atproto.memberspace.policy")]
[JsonDerivedType(typeof(ManagedspacePolicy), "com.atproto.managedspace.policy")]
[JsonDerivedType(typeof(Org.Atgrp.GroupSpacePolicy), "org.atgrp.policy")]
public abstract class SpacePolicy : LexObject;

/// <summary>A space policy whose <c>$type</c> this SDK version does not model. It keeps the raw object and writes it back unchanged; see <see cref="IUnknownUnionVariant"/>.</summary>
/// <param name="type">The object's <c>$type</c>.</param>
/// <param name="raw">The complete JSON object, including <c>$type</c>.</param>
public sealed class UnknownSpacePolicy(string type, JsonElement raw) : SpacePolicy, IUnknownUnionVariant
{
    /// <inheritdoc/>
    public string Type { get; } = UnknownUnionVariant.RequireType(type);

    /// <inheritdoc/>
    public JsonElement Raw { get; } = UnknownUnionVariant.RequireObject(raw);
}

/// <summary>Personal data, such as bookmarks or drafts: only the authority's own account may read and write.</summary>
public sealed class PersonalspacePolicy : SpacePolicy;

/// <summary>Access by a member list, managed through <c>com.atproto.memberspace</c>.</summary>
/// <remarks>Changing this configuration keeps the member list; moving to another kind of policy discards it.</remarks>
public sealed class MemberspacePolicy : SpacePolicy
{
    /// <summary>Anyone may read, without a delegation token, rather than only members. <see cref="AllowedApps"/> still applies.</summary>
    [JsonPropertyName("publicRead")]
    public bool PublicRead { get; init; }

    /// <summary>Anyone's writes are tracked, rather than only members'. A member without write access stays excluded.</summary>
    [JsonPropertyName("publicWrite")]
    public bool PublicWrite { get; init; }

    /// <summary>The OAuth client IDs of the apps that may read the space, each proven by a client attestation. Any app may when omitted.</summary>
    [JsonPropertyName("allowedApps")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AllowedApps { get; init; }

    /// <summary>Publish this policy to readers, as a <c>com.atproto.space.policy</c> record in the authority's repo.</summary>
    [JsonPropertyName("publishPolicy")]
    public bool PublishPolicy { get; init; }

    /// <summary>Publish the member list to readers, as <c>com.atproto.memberspace.member</c> records in the authority's repo, each keyed by the member's DID.</summary>
    [JsonPropertyName("publishMembers")]
    public bool PublishMembers { get; init; }
}

/// <summary>Access decided by an external managing app, which the authority asks through <c>com.atproto.managedspace.checkAccess</c>.</summary>
public sealed class ManagedspacePolicy : SpacePolicy
{
    /// <summary>The managing app, as a DID with a service fragment (e.g. <c>did:web:example.com#atproto_forum</c>).</summary>
    [JsonPropertyName("managingApp")]
    public required string ManagingApp { get; init; }

    /// <summary>Publish this policy to readers, as a <c>com.atproto.space.policy</c> record in the authority's repo.</summary>
    [JsonPropertyName("publishPolicy")]
    public bool PublishPolicy { get; init; }
}

// ── Notifications between services ───────────────────────────

/// <summary>Request body for <c>notifyRepoUpdate</c>, which a repo host sends to the space host.</summary>
public sealed class NotifyRepoUpdateRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The DID of the account whose repo advanced.</summary>
    [JsonPropertyName("repo")]
    public required Did Repo { get; init; }

    /// <summary>The repo's revision after the write.</summary>
    [JsonPropertyName("repoRev")]
    public required Tid RepoRev { get; init; }

    /// <summary>The repo's commit digest (<see cref="SpaceCommit.Data"/>) after the write.</summary>
    [JsonPropertyName("data")]
    [JsonConverter(typeof(LexBytesJsonConverter))]
    public required byte[] Data { get; init; }
}

/// <summary>Request body for <c>notifySpaceUpdate</c>, which a space host sends to a registered syncer.</summary>
public sealed class NotifySpaceUpdateRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The token the syncer registered with, which is all that authenticates the call.</summary>
    [JsonPropertyName("token")]
    public required string Token { get; init; }

    /// <summary>The update.</summary>
    [JsonPropertyName("update")]
    public required SpaceUpdate Update { get; init; }
}

/// <summary>Request body for <c>confirmRegistration</c>, which a space host sends to an endpoint before registering it.</summary>
public sealed class ConfirmSpaceRegistrationRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The token the registration names. The syncer checks that it issued it for this space.</summary>
    [JsonPropertyName("token")]
    public required string Token { get; init; }

    /// <summary>A random string to echo back.</summary>
    [JsonPropertyName("challenge")]
    public required string Challenge { get; init; }
}

/// <summary>Response from <c>confirmRegistration</c>.</summary>
/// <param name="Challenge">The challenge from the request.</param>
public sealed record ConfirmSpaceRegistrationResponse([property: JsonPropertyName("challenge")] string Challenge);

internal sealed record NotifyCredentialsRevokedRequest(
    [property: JsonPropertyName("space")] SpaceUri Space,
    [property: JsonPropertyName("credentials")] IReadOnlyList<string> Credentials)
{
    // The Lexicon's bound on the credentials a single call revokes.
    public const int MaxCredentials = 100;
}

// ── Errors ───────────────────────────────────────────────────

/// <summary>The named errors the <c>com.atproto.space.*</c> and <c>com.atproto.memberspace.*</c> endpoints return.</summary>
/// <remarks>
/// <para><see cref="RepoNotFound"/> deliberately does not distinguish a member that has never
/// written from an account that is not a member at all — the protocol carries no reader set, so
/// a repo host has nothing else to say.</para>
/// <para>An authority may answer <see cref="NotAuthorized"/> in place of
/// <see cref="AccountNotAuthorized"/> or <see cref="AppNotAuthorized"/> when it does not wish to
/// disclose which perimeter failed, and <see cref="SpaceNotFound"/> in place of the first, which is
/// what a PDS answers an account without access.</para>
/// </remarks>
public static class SpaceErrors
{
    /// <summary>The space does not exist, or the caller may not learn that it does.</summary>
    public const string SpaceNotFound = "SpaceNotFound";

    /// <summary>The space was deleted; a syncer holding a copy should drop it.</summary>
    public const string SpaceDeleted = "SpaceDeleted";

    /// <summary>The account holds no repo in the space.</summary>
    public const string RepoNotFound = "RepoNotFound";

    /// <summary>The account has been taken down.</summary>
    public const string RepoTakendown = "RepoTakendown";

    /// <summary>The account has been suspended.</summary>
    public const string RepoSuspended = "RepoSuspended";

    /// <summary>The account has been deactivated.</summary>
    public const string RepoDeactivated = "RepoDeactivated";

    /// <summary>No record exists at the requested collection and record key.</summary>
    public const string RecordNotFound = "RecordNotFound";

    /// <summary>A record already exists at the requested collection and record key.</summary>
    public const string RecordAlreadyExists = "RecordAlreadyExists";

    /// <summary>The credential request was refused on the basis of the requesting account.</summary>
    public const string AccountNotAuthorized = "AccountNotAuthorized";

    /// <summary>The credential request was refused on the basis of the requesting app.</summary>
    public const string AppNotAuthorized = "AppNotAuthorized";

    /// <summary>Refused without saying on what basis, or the caller is not the space's authority.</summary>
    public const string NotAuthorized = "NotAuthorized";

    /// <summary>The presented delegation token was malformed, expired, or not verifiable.</summary>
    public const string InvalidDelegationToken = "InvalidDelegationToken";

    /// <summary>The presented client attestation was malformed, expired, or not verifiable.</summary>
    public const string InvalidClientAttestation = "InvalidClientAttestation";

    /// <summary>The HTTP message signature of a space request was missing, malformed, or did not verify against the credential's key.</summary>
    public const string BadSpaceSignature = "BadSpaceSignature";

    /// <summary>The audience a space request was signed for is not the party the request is addressed to.</summary>
    public const string BadSpaceAudience = "BadSpaceAudience";

    /// <summary>The presented space credential was revoked by its authority before it expired. Do not retry it; ask the authority for a new one.</summary>
    public const string CredentialRevoked = "CredentialRevoked";

    /// <summary>The blob is not held by the repo in this space.</summary>
    public const string BlobNotFound = "BlobNotFound";

    /// <summary>A repo revision is further in the future than the permitted clock skew (five minutes).</summary>
    public const string FutureRev = "FutureRev";

    /// <summary>A space with this authority, type and key already exists.</summary>
    public const string SpaceAlreadyExists = "SpaceAlreadyExists";

    /// <summary>The host does not implement the requested policy.</summary>
    public const string UnsupportedPolicy = "UnsupportedPolicy";

    /// <summary>The method belongs to another policy than the space's: the member list, in a space that is not a memberspace.</summary>
    public const string PolicyMismatch = "PolicyMismatch";

    /// <summary>The notification endpoint did not confirm the registration.</summary>
    public const string RegistrationNotConfirmed = "RegistrationNotConfirmed";

    /// <summary>The request asked for no MAC, or for one the host cannot compute.</summary>
    public const string InvalidSpaceMac = "InvalidSpaceMac";

    /// <summary>The cursor is not one this method gave out.</summary>
    public const string InvalidCursor = "InvalidCursor";

    /// <summary>An imported repo archive is malformed, or its records do not match its commit.</summary>
    public const string InvalidRepoFile = "InvalidRepoFile";

    /// <summary>An imported repo archive is another account's.</summary>
    public const string RepoMismatch = "RepoMismatch";

    /// <summary>An imported space meta archive is malformed.</summary>
    public const string InvalidSpaceMeta = "InvalidSpaceMeta";
}

// ── com.atproto.space.getRepo ────────────────────────────────

/// <summary>A permissioned repo being downloaded as a STAR archive. Dispose it once read.</summary>
public sealed class SpaceRepoResponse : IAsyncDisposable, IDisposable
{
    private readonly XrpcStreamResponse _response;
    private readonly SpaceUri _space;
    private readonly Did _repo;

    internal SpaceRepoResponse(XrpcStreamResponse response, SpaceUri space, Did repo, SpaceCommit? commit)
    {
        _response = response;
        _space = space;
        _repo = repo;
        Commit = commit;
    }

    /// <summary>The raw archive, for passing on as it is: to <c>importRepo</c> on another host, say. Read either this or <see cref="ReadAsync"/>, not both.</summary>
    public Stream Content => _response.Content;

    /// <summary>The archive's length, when the host declared one.</summary>
    public long? ContentLength => _response.ContentLength;

    /// <summary>The repo's commit, authenticated by the response's MAC. <see langword="null"/> when the account read its own repo with its session, which asks for no MAC.</summary>
    public SpaceCommit? Commit { get; }

    /// <summary>Reads the archive, checking that it is the repo asked for, that its commit is <see cref="Commit"/> and that its records match it.</summary>
    /// <param name="maxBytes">The largest archive to accept.</param>
    /// <exception cref="SpaceRepoVerificationException">Thrown at the first thing that does not check out.</exception>
    public async Task<VerifiedSpaceRepo> ReadAsync(long maxBytes = SpaceRepoStar.DefaultMaxBytes, CancellationToken cancellationToken = default)
    {
        if (ContentLength > maxBytes)
            throw new SpaceRepoVerificationException($"The repo download declares {ContentLength} bytes, over the {maxBytes}-byte limit.");

        return await SpaceRepoStar.ReadAsync(Content, _space, _repo, Commit, maxBytes, cancellationToken).ConfigureAwait(false);
    }

    internal SpaceRepoResponse WithCommit(SpaceCommit commit) => new(_response, _space, _repo, commit);

    /// <inheritdoc/>
    public void Dispose() => _response.Dispose();

    /// <inheritdoc/>
    public ValueTask DisposeAsync() => _response.DisposeAsync();
}
