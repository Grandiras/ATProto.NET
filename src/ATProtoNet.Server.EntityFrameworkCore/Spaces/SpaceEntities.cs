using System.ComponentModel.DataAnnotations;
using ATProtoNet.Server.Spaces;

namespace ATProtoNet.Server.EntityFrameworkCore;

/// <summary>A space this authority gates, and whether it has been deleted.</summary>
/// <remarks>
/// A row here is what makes a space <em>exist</em> as far as the authority endpoints are
/// concerned, unless an <see cref="ISpaceManagementStore"/> says so. Deletion is a flag rather than a removal, because a deleted
/// space must keep answering <c>SpaceDeleted</c> — that is how a syncer that missed the
/// notification learns to drop its copy.
/// </remarks>
public sealed class SpaceEntity
{
    /// <summary>The space URI. Primary key.</summary>
    [Key]
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>Whether the space has been deleted.</summary>
    public bool Deleted { get; set; }

    /// <summary>The last space revision (a TID) assigned in the space, or <see langword="null"/> before the first.</summary>
    /// <remarks>
    /// The sequencer: a new revision is claimed by an update conditioned on this value, so concurrent
    /// writers of one space are serialized and revisions commit in increasing order.
    /// </remarks>
    [MaxLength(64)]
    public string? LastSpaceRev { get; set; }
}

/// <summary>One account's entry in a space's writer set, as last reported to the authority.</summary>
/// <remarks>
/// The writer set is the sync boundary, not an access-control list. Each entry carries the
/// repo revision and commit digest from the last <c>notifyRepoUpdate</c> and the space revision it was
/// sequenced at, which is what lets a syncer resume from a checkpoint and re-sync only the repos
/// that advanced.
/// </remarks>
public sealed class SpaceWriterEntity
{
    /// <summary>The space URI. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>The writer's DID. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Did { get; set; }

    /// <summary>The repo's revision (a TID) as last reported.</summary>
    [MaxLength(64)]
    public required string RepoRev { get; set; }

    /// <summary>The space revision (a TID) this entry was last sequenced at.</summary>
    /// <remarks>Ordered and compared as a string, so the column needs an ordinal (binary) collation; SQLite's default is one.</remarks>
    [MaxLength(64)]
    public required string SpaceRev { get; set; }

    /// <summary>The repo's commit digest as last reported.</summary>
    public required byte[] Data { get; set; }

    /// <summary>Whether the repo was removed from the writer set. The row stays so that syncers can be told; it may be deleted after 72 hours.</summary>
    public bool Removed { get; set; }
}

/// <summary>A syncer registered for a space's notifications.</summary>
public sealed class SpaceNotifyRegistrationEntity
{
    /// <summary>The space URI. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>The SHA-256 hash, in hex, of the endpoint and token that together identify the registration. Part of the composite primary key, which the two themselves are too long for.</summary>
    [MaxLength(64)]
    public required string Id { get; set; }

    /// <summary>The base URL the syncer is called at.</summary>
    public required string Endpoint { get; set; }

    /// <summary>The token the syncer is called with.</summary>
    [MaxLength(512)]
    public required string Token { get; set; }

    /// <summary>When the registration lapses. Stored as Unix milliseconds, and so read back as UTC.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>The <c>jti</c> of the credential from the syncer's latest authorization.</summary>
    public string? CredentialId { get; set; }

    /// <summary>Whether the syncer has been told that it lapsed.</summary>
    public bool ExpiryNotified { get; set; }
}

/// <summary>A space as its authority configured it.</summary>
public sealed class SpaceConfigurationEntity
{
    /// <summary>The space URI. Primary key.</summary>
    [Key]
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>The policy, as the JSON of its Lexicon union variant (carrying its <c>$type</c>), so that a policy added to the union later needs no schema change.</summary>
    public required string Policy { get; set; }

    /// <summary>Whether the space has been deleted.</summary>
    public bool Deleted { get; set; }
}

/// <summary>One DID on a space's member list, and its access.</summary>
/// <remarks>
/// Unlike the writer set, this is never published to the network and cannot be rebuilt from
/// anything on it — which is why an authority that means to survive a restart must keep it here
/// rather than in memory.
/// </remarks>
public sealed class SpaceMemberEntity
{
    /// <summary>The space URI. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>The member's DID. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Did { get; set; }

    /// <summary>Whether the member may read the space.</summary>
    public bool Read { get; set; }

    /// <summary>Whether the member's writes are part of the space.</summary>
    public bool Write { get; set; }
}

/// <summary>A space credential its authority revoked, kept until it could no longer verify anyway.</summary>
/// <remarks>Keyed on the space as well as the <c>jti</c>: an authority chooses its own identifiers and revokes only for its own spaces.</remarks>
public sealed class SpaceCredentialRevocationEntity
{
    /// <summary>The space URI the credential grants access to. Part of the composite primary key.</summary>
    [MaxLength(512)]
    public required string Space { get; set; }

    /// <summary>The credential's <c>jti</c>. Part of the composite primary key.</summary>
    [MaxLength(255)]
    public required string CredentialId { get; set; }

    /// <summary>The first instant, as Unix milliseconds, at which this row may be deleted: the revocation is in force until then.</summary>
    public long RetainUntil { get; set; }
}
