using System.Text.Json.Serialization;
using ATProtoNet.Identity;
using ATProtoNet.Lexicon.Com.AtProto.Space;
using ATProtoNet.Models;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Org.Atgrp;

// ── Records ──────────────────────────────────────────────────

/// <summary>A group role and its group-wide grants (<c>org.atgrp.role</c>), keyed by its role ID in the group's members space.</summary>
/// <remarks>
/// <para>The group writes it, as itself, in the members space (<see cref="AtmosphereGroupSpaces.Members"/>).
/// What a role may do within one space is not here but in that space's <see cref="GroupSpacePolicy"/>;
/// <see cref="Permissions"/> holds what is not tied to a space, such as <c>manage=create</c>.</para>
/// <para>A role in use cannot be deleted (<c>RoleInUse</c>), and a policy cannot name a role the group
/// does not have.</para>
/// </remarks>
public sealed class GroupRoleRecord : LexObject, IAtProtoRecord
{
    /// <summary>The collection records of this type are stored in (<c>org.atgrp.role</c>).</summary>
    public static Nsid Collection { get; } = Nsid.Parse("org.atgrp.role");

    /// <summary>The Lexicon type discriminator (<c>org.atgrp.role</c>).</summary>
    [JsonPropertyName("$type")]
    public string Type => Collection;

    /// <summary>The role's name, at most 64 graphemes. The role ID stands in when it is absent.</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    /// <summary>What the role is for, at most 2,000 graphemes.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>Whether members admitted through <c>requestJoin</c> get the role.</summary>
    [JsonPropertyName("default")]
    public bool Default { get; init; }

    /// <summary>Group-wide permissions in atproto's permission syntax, one per item, at most 100.</summary>
    [JsonPropertyName("permissions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Permissions { get; init; }

    /// <summary>The role IDs this role's holders may give, take away and eject holders of, or <c>*</c> for every role.</summary>
    [JsonPropertyName("canAssign")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? CanAssign { get; init; }

    /// <summary>Whether holders are bots: accounts that act on their own, not a person. A member is a bot if any of their roles says so.</summary>
    [JsonPropertyName("bot")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bot { get; init; }
}

/// <summary>A member's roles in the group (<c>org.atgrp.membership</c>), keyed by the member's DID in the group's members space.</summary>
/// <remarks>
/// <para>The group writes it as itself. Creating one admits the member (the writer's roles must grant
/// <c>admit</c>), and only someone whose join request is waiting can be admitted that way
/// (<c>JoinRequestNotFound</c>): the person asks first with
/// <see cref="AtmosphereGroupsClient.RequestJoinAsync(AtmosphereGroupHost, Did, string?, CancellationToken)"/>. Changing the roles takes <c>role.assign</c>,
/// and deleting the record ejects them.</para>
/// <para><see cref="Roles"/> always holds <see cref="GroupRoles.Member"/>.</para>
/// </remarks>
public sealed class GroupMembershipRecord : LexObject, IAtProtoRecord
{
    /// <summary>The collection records of this type are stored in (<c>org.atgrp.membership</c>).</summary>
    public static Nsid Collection { get; } = Nsid.Parse("org.atgrp.membership");

    /// <summary>The Lexicon type discriminator (<c>org.atgrp.membership</c>).</summary>
    [JsonPropertyName("$type")]
    public string Type => Collection;

    /// <summary>The member's role IDs, at most 100.</summary>
    [JsonPropertyName("roles")]
    public required IReadOnlyList<string> Roles { get; init; }

    /// <summary>When the membership was written.</summary>
    [JsonPropertyName("createdAt")]
    public required AtDatetime CreatedAt { get; init; }
}

/// <summary>A member's confirmation of their membership (<c>org.atgrp.confirmation</c>), which the member writes in their own repo in the group's members space, at <c>self</c>.</summary>
public sealed class GroupConfirmationRecord : LexObject, IAtProtoRecord
{
    /// <summary>The collection records of this type are stored in (<c>org.atgrp.confirmation</c>).</summary>
    public static Nsid Collection { get; } = Nsid.Parse("org.atgrp.confirmation");

    /// <summary>The record key a confirmation is always stored at (<c>self</c>).</summary>
    public static RecordKey Key { get; } = RecordKey.Parse("self");

    /// <summary>The Lexicon type discriminator (<c>org.atgrp.confirmation</c>).</summary>
    [JsonPropertyName("$type")]
    public string Type => Collection;

    /// <summary>When the member confirmed.</summary>
    [JsonPropertyName("createdAt")]
    public required AtDatetime CreatedAt { get; init; }
}

// ── The space policy ─────────────────────────────────────────

/// <summary>Access to a group's space by the group's roles (<c>org.atgrp.policy</c>), the policy of every space on a group host.</summary>
/// <remarks>
/// <para><see cref="GroupPolicyGrant.Read"/> and <see cref="GroupPolicyGrant.Write"/> are for members acting
/// as themselves: reading the space, and having their own repo in its writer set.
/// <see cref="GroupPolicyGrant.Permissions"/> is for acting <em>as the group</em> in the space, so the
/// group's own records there (written with an app's group session) need a grant whose permissions name
/// their collections, such as
/// <c>space:com.example.board?collection=com.example.board.column</c>, held by the role of the member who
/// signed the app in.</para>
/// <para>The host keeps the policy of the group's <c>members</c> space fixed: <see cref="GroupRoles.Member"/>
/// reads and writes it, and it cannot be public.</para>
/// </remarks>
public sealed class GroupSpacePolicy : SpacePolicy
{
    /// <summary>Each role's grants in the space, at most one entry per role and 100 in all.</summary>
    [JsonPropertyName("grants")]
    public required IReadOnlyList<GroupPolicyGrant> Grants { get; init; }

    /// <summary>Anyone may read the space.</summary>
    [JsonPropertyName("publicRead")]
    public bool PublicRead { get; init; }

    /// <summary>The host leaves the space out of the group's space index, so only those who may read it see it listed (in <c>getGroup</c>). Ignored for the meta and members spaces.</summary>
    [JsonPropertyName("unlisted")]
    public bool Unlisted { get; init; }
}

/// <summary>One role's grants in a space under a <see cref="GroupSpacePolicy"/>.</summary>
public sealed class GroupPolicyGrant : LexObject
{
    /// <summary>The role ID, the key of one of the group's <see cref="GroupRoleRecord"/>s.</summary>
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    /// <summary>The role's members may read the space.</summary>
    [JsonPropertyName("read")]
    public bool Read { get; init; }

    /// <summary>The role's members are in the space's writer set, so their own records sync to readers.</summary>
    [JsonPropertyName("write")]
    public bool Write { get; init; }

    /// <summary>What the role's members may do as the group in this space, in atproto's permission syntax, one per item.</summary>
    [JsonPropertyName("permissions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Permissions { get; init; }
}

// ── Well-known names ─────────────────────────────────────────

/// <summary>The roles every group starts with, and the rules for role IDs.</summary>
public static class GroupRoles
{
    /// <summary>The role that may do everything. The founder and stewards hold it.</summary>
    public const string Admin = "admin";

    /// <summary>The default role, which carries nothing and which every membership holds.</summary>
    public const string Member = "member";

    /// <summary>The shortest role ID a host takes.</summary>
    public const int MinIdLength = 3;

    /// <summary>The longest role ID a host takes.</summary>
    public const int MaxIdLength = 64;

    /// <summary>Whether <paramref name="id"/> is a role ID a host takes: 3 to 64 lowercase ASCII letters and <c>-</c>.</summary>
    /// <remarks>Digits are refused, so an ID derived from a record key (a TID has digits) has to be mapped to letters first.</remarks>
    public static bool IsValidId(string? id)
    {
        if (id is null || id.Length is < MinIdLength or > MaxIdLength)
            return false;

        foreach (var c in id)
            if (c is not (>= 'a' and <= 'z' or '-'))
                return false;

        return true;
    }
}

/// <summary>The join policies a group's config may state.</summary>
public static class GroupJoinPolicy
{
    /// <summary>Anyone who asks is let in.</summary>
    public const string Open = "open";

    /// <summary>A request waits for a member who holds <c>admit</c>. The host's default.</summary>
    public const string Approval = "approval";

    /// <summary>Only an invitation gets new people in.</summary>
    public const string Invite = "invite";
}

/// <summary>The space types every group has, and their URIs.</summary>
public static class AtmosphereGroupSpaces
{
    /// <summary>The space type of a group's public profile and config (<c>org.atgrp.meta</c>).</summary>
    public static Nsid MetaType { get; } = Nsid.Parse("org.atgrp.meta");

    /// <summary>The space type of a group's roster, roles and confirmations (<c>org.atgrp.members</c>).</summary>
    public static Nsid MembersType { get; } = Nsid.Parse("org.atgrp.members");

    /// <summary>The space type of a person's inbox, where groups leave invites (<c>org.atgrp.inbox</c>).</summary>
    public static Nsid InboxType { get; } = Nsid.Parse("org.atgrp.inbox");

    private static readonly RecordKey Self = RecordKey.Parse("self");

    /// <summary>A group's meta space.</summary>
    public static SpaceUri Meta(Did group) => SpaceUri.Create(group, MetaType, Self);

    /// <summary>A group's members space, which holds its <see cref="GroupRoleRecord"/>s and <see cref="GroupMembershipRecord"/>s.</summary>
    public static SpaceUri Members(Did group) => SpaceUri.Create(group, MembersType, Self);

    /// <summary>A person's inbox.</summary>
    public static SpaceUri Inbox(Did person) => SpaceUri.Create(person, InboxType, Self);
}

/// <summary>Error names the group host answers with, as <see cref="Http.XrpcException.Error"/>.</summary>
public static class AtmosphereGroupErrors
{
    /// <summary>The group isn't hosted there.</summary>
    public const string GroupNotFound = "GroupNotFound";

    /// <summary>A membership was written for someone with no waiting join request.</summary>
    public const string JoinRequestNotFound = "JoinRequestNotFound";

    /// <summary>The group is invite-only and the caller holds no invite.</summary>
    public const string JoinClosed = "JoinClosed";

    /// <summary>The invite is expired, revoked, or not addressed to the caller.</summary>
    public const string InvalidInvite = "InvalidInvite";

    /// <summary>The caller isn't a member of the group.</summary>
    public const string NotAMember = "NotAMember";

    /// <summary>The caller is the group's only admin, so may not leave or lose the role.</summary>
    public const string LastConfigurer = "LastConfigurer";

    /// <summary>A role was deleted while someone holds it.</summary>
    public const string RoleInUse = "RoleInUse";

    /// <summary>The host starts groups by invite and the caller is not one of its founders.</summary>
    public const string NotAllowed = "NotAllowed";

    /// <summary>The app is not one the host provisions groups for.</summary>
    public const string UntrustedApp = "UntrustedApp";

    /// <summary>The scope asked for is not one the app's client metadata declares, or lacks <c>atproto</c>.</summary>
    public const string InvalidScope = "InvalidScope";

    /// <summary>Another account has the handle, or it is reserved on the host.</summary>
    public const string HandleTaken = "HandleTaken";
}

// ── Joining and leaving ──────────────────────────────────────

/// <summary>Request body for <c>org.atgrp.requestJoin</c>.</summary>
public sealed class RequestJoinGroupRequest
{
    /// <summary>The group.</summary>
    [JsonPropertyName("group")]
    public required Did Group { get; init; }

    /// <summary>An invite in the caller's inbox to redeem.</summary>
    [JsonPropertyName("invite")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SpaceRecordUri? Invite { get; init; }

    /// <summary>Shown to the group with the request, at most 2,000 graphemes.</summary>
    [JsonPropertyName("message")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Message { get; init; }
}

/// <summary>The outcome of <c>org.atgrp.requestJoin</c>.</summary>
public sealed class RequestJoinGroupResponse : LexObject
{
    /// <summary><see cref="GroupJoinStatus.Admitted"/> or <see cref="GroupJoinStatus.Pending"/>.</summary>
    [JsonPropertyName("status")]
    public required string Status { get; init; }

    /// <summary>The waiting request, when <see cref="Status"/> is <see cref="GroupJoinStatus.Pending"/>.</summary>
    [JsonPropertyName("request")]
    public GroupJoinRequest? Request { get; init; }

    /// <summary>The membership record, when <see cref="Status"/> is <see cref="GroupJoinStatus.Admitted"/>.</summary>
    [JsonPropertyName("membership")]
    public GroupRecordRef? Membership { get; init; }

    /// <summary>Whether the caller is in the group.</summary>
    [JsonIgnore]
    public bool IsAdmitted => Status == GroupJoinStatus.Admitted;
}

/// <summary>The values of <see cref="RequestJoinGroupResponse.Status"/>.</summary>
public static class GroupJoinStatus
{
    /// <summary>The caller is a member.</summary>
    public const string Admitted = "admitted";

    /// <summary>The caller's request waits for an admitter.</summary>
    public const string Pending = "pending";
}

/// <summary>A reference to one version of a record in a space.</summary>
public sealed class GroupRecordRef : LexObject
{
    /// <summary>The record's URI.</summary>
    [JsonPropertyName("uri")]
    public required SpaceRecordUri Uri { get; init; }

    /// <summary>The CID of that version.</summary>
    [JsonPropertyName("cid")]
    public required Cid Cid { get; init; }
}

/// <summary>A waiting join request (<c>org.atgrp.defs#joinRequest</c>).</summary>
public sealed class GroupJoinRequest : LexObject
{
    /// <summary>Who asks.</summary>
    [JsonPropertyName("member")]
    public required Did Member { get; init; }

    /// <summary>When they asked.</summary>
    [JsonPropertyName("createdAt")]
    public required AtDatetime CreatedAt { get; init; }

    /// <summary>Their message, if any.</summary>
    [JsonPropertyName("message")]
    public string? Message { get; init; }

    /// <summary>Who asks, with their handle where it can be read.</summary>
    [JsonPropertyName("actor")]
    public GroupActorView? Actor { get; init; }
}

/// <summary>A request body naming only a group: <c>leaveGroup</c> and <c>cancelJoinRequest</c>.</summary>
internal sealed record GroupRequest([property: JsonPropertyName("group")] Did Group);

/// <summary>Request body for <c>org.atgrp.denyJoinRequest</c>.</summary>
internal sealed record DenyJoinRequestRequest(
    [property: JsonPropertyName("group")] Did Group,
    [property: JsonPropertyName("member")] Did Member);

/// <summary>Request body for <c>org.atgrp.internal.addFounder</c>.</summary>
internal sealed record AddFounderRequest([property: JsonPropertyName("did")] Did Did);

/// <summary>One page of <c>org.atgrp.listJoinRequests</c>.</summary>
public sealed record ListGroupJoinRequestsResponse : CursorPage<GroupJoinRequest>
{
    /// <summary>The requests, newest first.</summary>
    [JsonPropertyName("requests")]
    public required IReadOnlyList<GroupJoinRequest> Requests { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<GroupJoinRequest> Items => Requests;
}

// ── Views ────────────────────────────────────────────────────

/// <summary>A person as the group host names them (<c>org.atgrp.internal.defs#actorView</c>).</summary>
public sealed class GroupActorView : LexObject
{
    /// <summary>Their DID.</summary>
    [JsonPropertyName("did")]
    public required Did Did { get; init; }

    /// <summary>The handle their DID document names, when it can be read.</summary>
    [JsonPropertyName("handle")]
    public Handle? Handle { get; init; }

    /// <summary>On the caller's own view only: whether the host starts groups for them, as an operator or founder, or for anyone when it asks no invite.</summary>
    [JsonPropertyName("canCreateGroup")]
    public bool? CanCreateGroup { get; init; }
}

/// <summary>A member and their roles (<c>org.atgrp.internal.defs#memberView</c>).</summary>
public sealed class GroupMemberView : LexObject
{
    /// <summary>The member.</summary>
    [JsonPropertyName("actor")]
    public required GroupActorView Actor { get; init; }

    /// <summary>Their roles.</summary>
    [JsonPropertyName("roles")]
    public required IReadOnlyList<GroupRoleRef> Roles { get; init; }
}

/// <summary>A role as a view names it (<c>org.atgrp.internal.defs#roleRef</c>).</summary>
public sealed class GroupRoleRef : LexObject
{
    /// <summary>The role ID.</summary>
    [JsonPropertyName("role")]
    public required string Role { get; init; }
}

/// <summary>One of the group's roles as <c>getGroup</c> shows it (<c>org.atgrp.internal.defs#roleView</c>).</summary>
public sealed class GroupRoleView : LexObject
{
    /// <summary>The role ID.</summary>
    [JsonPropertyName("key")]
    public required string Key { get; init; }

    /// <summary>Its name.</summary>
    [JsonPropertyName("name")]
    public string? Name { get; init; }

    /// <summary>What it is for.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>Whether members who join through <c>requestJoin</c> get it.</summary>
    [JsonPropertyName("default")]
    public bool Default { get; init; }

    /// <summary>Whether its holders are bots.</summary>
    [JsonPropertyName("bot")]
    public bool Bot { get; init; }
}

/// <summary>One of the group's spaces as <c>getGroup</c> shows it (<c>org.atgrp.internal.defs#spaceView</c>).</summary>
public sealed class GroupSpaceView : LexObject
{
    /// <summary>The space.</summary>
    [JsonPropertyName("uri")]
    public required SpaceUri Uri { get; init; }

    /// <summary>Its type.</summary>
    [JsonPropertyName("spaceType")]
    public required Nsid SpaceType { get; init; }

    /// <summary>Its policy, when the viewer may read the space.</summary>
    [JsonPropertyName("policy")]
    public GroupSpacePolicy? Policy { get; init; }
}

/// <summary>A group as <c>getGroup</c> shows it to the viewer (<c>org.atgrp.internal.defs#groupViewDetailed</c>).</summary>
/// <remarks>The profile and config fields are present only to a viewer who may read the meta space, and <see cref="MemberCount"/> only to one who may read the members space. Fields this model does not declare are kept in <see cref="LexObject.ExtensionData"/>.</remarks>
public sealed class GroupViewDetailed : LexObject
{
    /// <summary>The group's DID.</summary>
    [JsonPropertyName("did")]
    public required Did Did { get; init; }

    /// <summary>Its handle.</summary>
    [JsonPropertyName("handle")]
    public required Handle Handle { get; init; }

    /// <summary>Its address on the host: one label under the host's handle domain, which is its handle until it takes one of its own.</summary>
    [JsonPropertyName("address")]
    public string? Address { get; init; }

    /// <summary>The group's own domain, when the host serves it there rather than at its address.</summary>
    [JsonPropertyName("domain")]
    public string? Domain { get; init; }

    /// <summary>Its meta space.</summary>
    [JsonPropertyName("meta")]
    public SpaceUri? Meta { get; init; }

    /// <summary>Its members space.</summary>
    [JsonPropertyName("members")]
    public SpaceUri? Members { get; init; }

    /// <summary>Its name.</summary>
    [JsonPropertyName("displayName")]
    public string? DisplayName { get; init; }

    /// <summary>Its description.</summary>
    [JsonPropertyName("description")]
    public string? Description { get; init; }

    /// <summary>Its website, if its about record gives one.</summary>
    [JsonPropertyName("website")]
    public string? Website { get; init; }

    /// <summary>How new members get in; see <see cref="GroupJoinPolicy"/>.</summary>
    [JsonPropertyName("joinPolicy")]
    public string? JoinPolicy { get; init; }

    /// <summary>The CID of its avatar, which the host serves at <c>/img/{did}/{cid}</c> to whoever may read the meta space.</summary>
    [JsonPropertyName("avatar")]
    public string? Avatar { get; init; }

    /// <summary>Set while a steward has the group switched off.</summary>
    [JsonPropertyName("deactivated")]
    public bool Deactivated { get; init; }

    /// <summary>Its rules, in the order they are shown, for a viewer who may read the members space.</summary>
    [JsonPropertyName("rules")]
    public IReadOnlyList<GroupRule>? Rules { get; init; }

    /// <summary>The labels it defines, for a viewer who may read the members space.</summary>
    [JsonPropertyName("labels")]
    public IReadOnlyList<App.Bsky.Labeler.LabelValueDefinition>? Labels { get; init; }

    /// <summary>How many are in it, for a viewer who may read the members space.</summary>
    [JsonPropertyName("memberCount")]
    public int? MemberCount { get; init; }

    /// <summary>The caller's standing in the group, on an authenticated call.</summary>
    [JsonPropertyName("viewer")]
    public GroupViewerState? Viewer { get; init; }
}

/// <summary>One of a group's rules (<c>org.atgrp.internal.defs#groupRule</c>).</summary>
public sealed class GroupRule : LexObject
{
    /// <summary>The key of its <c>org.atgrp.rule</c> record.</summary>
    [JsonPropertyName("rkey")]
    public required RecordKey Rkey { get; init; }

    /// <summary>Its title, at most 100 graphemes.</summary>
    [JsonPropertyName("title")]
    public required string Title { get; init; }

    /// <summary>Its text, at most 2,000 graphemes.</summary>
    [JsonPropertyName("text")]
    public string? Text { get; init; }

    /// <summary>When it was written.</summary>
    [JsonPropertyName("createdAt")]
    public AtDatetime? CreatedAt { get; init; }
}

/// <summary>The caller's standing in a group (<c>org.atgrp.internal.defs#viewerState</c>).</summary>
/// <remarks>For a group that is switched off nothing of their standing is read: <see cref="Member"/> is false, <see cref="Roles"/> and <see cref="Actions"/> are empty, and <see cref="Steward"/> says whether they may switch it back on.</remarks>
public sealed class GroupViewerState : LexObject
{
    /// <summary>Whether they are a member.</summary>
    [JsonPropertyName("member")]
    public required bool Member { get; init; }

    /// <summary>Their roles.</summary>
    [JsonPropertyName("roles")]
    public required IReadOnlyList<GroupRoleRef> Roles { get; init; }

    /// <summary>What their roles let them do, all roles together (<see cref="GroupActions"/>).</summary>
    [JsonPropertyName("actions")]
    public required IReadOnlyList<string> Actions { get; init; }

    /// <summary>For a member: whether their own confirmation is in the members space.</summary>
    [JsonPropertyName("accepted")]
    public bool? Accepted { get; init; }

    /// <summary>Their own waiting join request, when they are not a member and have one.</summary>
    [JsonPropertyName("request")]
    public GroupJoinRequest? Request { get; init; }

    /// <summary>For a group that is switched off: whether they may switch it back on or delete it.</summary>
    [JsonPropertyName("steward")]
    public bool? Steward { get; init; }

    /// <summary>For a member: the spaces where their roles let them write labels as the group.</summary>
    [JsonPropertyName("labelSpaces")]
    public IReadOnlyList<GroupSpaceRef>? LabelSpaces { get; init; }

    /// <summary>For a member: the scopes their roles hold enough of to add to a role.</summary>
    [JsonPropertyName("grantable")]
    public IReadOnlyList<GroupScopeRef>? Grantable { get; init; }
}

/// <summary>What one role may do, as the host reads its grants (<c>org.atgrp.internal.defs#roleBinding</c>).</summary>
public sealed class GroupRoleBinding : LexObject
{
    /// <summary>The role ID.</summary>
    [JsonPropertyName("role")]
    public required string Role { get; init; }

    /// <summary>What its holders may do (<see cref="GroupActions"/>).</summary>
    [JsonPropertyName("actions")]
    public required IReadOnlyList<string> Actions { get; init; }

    /// <summary>The roles its holders may give and take away.</summary>
    [JsonPropertyName("canAssign")]
    public required IReadOnlyList<GroupRoleRef> CanAssign { get; init; }

    /// <summary>The public-repo collections its holders may write as the group; <c>*</c> for any.</summary>
    [JsonPropertyName("repoCollections")]
    public IReadOnlyList<GroupCollectionRef>? RepoCollections { get; init; }

    /// <summary>The role's permissions, as its role record has them.</summary>
    [JsonPropertyName("permissions")]
    public IReadOnlyList<GroupScopeRef>? Permissions { get; init; }
}

/// <summary>A space by its URI (<c>org.atgrp.internal.defs#spaceRef</c>).</summary>
public sealed class GroupSpaceRef : LexObject
{
    /// <summary>The space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }
}

/// <summary>A permission or permission set as an OAuth scope (<c>org.atgrp.internal.defs#scopeRef</c>).</summary>
public sealed class GroupScopeRef : LexObject
{
    /// <summary>The scope.</summary>
    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    /// <summary>In a role's permissions: the actions the host reads the scope as granting.</summary>
    [JsonPropertyName("actions")]
    public IReadOnlyList<string>? Actions { get; init; }
}

/// <summary>A collection by its NSID, or <c>*</c> for any (<c>org.atgrp.internal.defs#collectionRef</c>).</summary>
public sealed class GroupCollectionRef : LexObject
{
    /// <summary>The collection's NSID, or <c>*</c>.</summary>
    [JsonPropertyName("collection")]
    public required string Collection { get; init; }
}

/// <summary>What a role's holders may do, as the host's methods ask (<c>org.atgrp.internal.defs#action</c>); each is granted by a scope in the role's grants.</summary>
public static class GroupActions
{
    /// <summary>See what waits for moderation.</summary>
    public const string ModRead = "mod.read";

    /// <summary>Settle what waits for moderation.</summary>
    public const string ModResolve = "mod.resolve";

    /// <summary>Label a record or an account anywhere in the group, a takedown too.</summary>
    public const string Label = "label";

    /// <summary>Invite people.</summary>
    public const string Invite = "invite";

    /// <summary>Admit people who asked to join.</summary>
    public const string Admit = "admit";

    /// <summary>Remove members.</summary>
    public const string Eject = "eject";

    /// <summary>Change members' roles.</summary>
    public const string RoleAssign = "role.assign";

    /// <summary>Make spaces.</summary>
    public const string SpaceCreate = "space.create";

    /// <summary>Change who reads and writes a space (its policy).</summary>
    public const string SpaceConfigure = "space.configure";

    /// <summary>Delete spaces.</summary>
    public const string SpaceDelete = "space.delete";

    /// <summary>Change the group's settings: its profile, rules, roles, apps and recovery keys.</summary>
    public const string GroupConfigure = "group.configure";
}

/// <summary>The output of <c>org.atgrp.internal.getGroup</c>.</summary>
public sealed class GetGroupResponse : LexObject
{
    /// <summary>The group.</summary>
    [JsonPropertyName("group")]
    public required GroupViewDetailed Group { get; init; }

    /// <summary>Its roles, for a viewer who may read the members space.</summary>
    [JsonPropertyName("roles")]
    public IReadOnlyList<GroupRoleView>? Roles { get; init; }

    /// <summary>What each role may do, as the host reads its grants.</summary>
    [JsonPropertyName("bindings")]
    public IReadOnlyList<GroupRoleBinding>? Bindings { get; init; }

    /// <summary>Its spaces the viewer may see: those in its index, and the unlisted ones they may read.</summary>
    [JsonPropertyName("spaces")]
    public IReadOnlyList<GroupSpaceView>? Spaces { get; init; }

    /// <summary>Waiting join requests, newest first, for a viewer holding <c>admit</c>.</summary>
    [JsonPropertyName("joinRequests")]
    public IReadOnlyList<GroupJoinRequest>? JoinRequests { get; init; }
}

/// <summary>One page of <c>org.atgrp.internal.listMembers</c>.</summary>
public sealed record ListGroupMembersResponse : CursorPage<GroupMemberView>
{
    /// <summary>The members, in DID order.</summary>
    [JsonPropertyName("members")]
    public required IReadOnlyList<GroupMemberView> Members { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<GroupMemberView> Items => Members;
}

// ── Starting a group from an app ─────────────────────────────

/// <summary>What an app asks for when it starts a group with <see cref="Auth.OAuth.OAuthClient.ProvisionGroupAsync"/>.</summary>
public sealed class ProvisionGroupRequest
{
    /// <summary>The group's handle: an address under the host's handle domain, such as <c>hikers.groups.example.com</c>.</summary>
    public required Handle Handle { get; init; }

    /// <summary>The group's name, at most 64 graphemes.</summary>
    public required string DisplayName { get; init; }

    /// <summary>Its description, at most 300 graphemes.</summary>
    public string? Description { get; init; }

    /// <summary>How new members get in (<see cref="GroupJoinPolicy"/>); the host's default, <see cref="GroupJoinPolicy.Approval"/>, when omitted.</summary>
    public string? JoinPolicy { get; init; }

    /// <summary>Whether anyone may read the group's meta space. The host's default, <see langword="true"/>, when omitted. Members read it either way.</summary>
    public bool? MetaPublicRead { get; init; }

    /// <summary>Accounts that run the group alongside the founder; they become admins too.</summary>
    public IReadOnlyList<Did>? Stewards { get; init; }

    /// <summary>The scope the app wants on the group: <c>atproto</c> and only scopes its client metadata declares. The host narrows it to the founder's roles. <see cref="Auth.OAuth.OAuthOptions.Scope"/> when omitted.</summary>
    public string? Scope { get; init; }
}

/// <summary>A group an app started with <see cref="Auth.OAuth.OAuthClient.ProvisionGroupAsync"/>, and the app's session on it.</summary>
/// <param name="Did">The group's DID.</param>
/// <param name="Meta">Its meta space.</param>
/// <param name="Members">Its members space.</param>
/// <param name="Session">The app's session as the group, an ordinary OAuth grant the founder holds: it refreshes, persists and makes an <see cref="AtProtoClient"/> like any other.</param>
public sealed record ProvisionedGroup(Did Did, SpaceUri Meta, SpaceUri Members, Auth.OAuthSession Session);

// The wire shapes of provisionGroup, which OAuthClient sends and reads.

internal sealed class ProvisionGroupInput
{
    [JsonPropertyName("handle")]
    public required Handle Handle { get; init; }

    [JsonPropertyName("displayName")]
    public required string DisplayName { get; init; }

    [JsonPropertyName("description")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }

    [JsonPropertyName("joinPolicy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JoinPolicy { get; init; }

    [JsonPropertyName("metaPublicRead")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MetaPublicRead { get; init; }

    [JsonPropertyName("stewards")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<ProvisionGroupSteward>? Stewards { get; init; }

    [JsonPropertyName("scope")]
    public required string Scope { get; init; }

    [JsonPropertyName("clientId")]
    public required string ClientId { get; init; }

    [JsonPropertyName("clientAssertionType")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientAssertionType { get; init; }

    [JsonPropertyName("clientAssertion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientAssertion { get; init; }
}

// org.atgrp.internal.defs#accountRef.
internal sealed record ProvisionGroupSteward([property: JsonPropertyName("did")] Did Did);

internal sealed class ProvisionGroupOutput
{
    [JsonPropertyName("did")]
    public string? Did { get; init; }

    [JsonPropertyName("meta")]
    public string? Meta { get; init; }

    [JsonPropertyName("members")]
    public string? Members { get; init; }

    [JsonPropertyName("session")]
    public Auth.OAuth.OAuthTokenResponse? Session { get; init; }
}
