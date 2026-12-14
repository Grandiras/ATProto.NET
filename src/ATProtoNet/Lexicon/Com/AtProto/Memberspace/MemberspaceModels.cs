using System.Text.Json.Serialization;
using ATProtoNet.Identity;
using ATProtoNet.Models;
using ATProtoNet.Spaces;

namespace ATProtoNet.Lexicon.Com.AtProto.Memberspace;

/// <summary>A member of a space, and their access (<c>com.atproto.memberspace.defs#member</c>).</summary>
/// <remarks>The two flags are independent: a member may be read-only, write-only, both, or on the list but admitted to neither.</remarks>
public sealed class SpaceMember : LexObject
{
    /// <summary>The member's DID.</summary>
    [JsonPropertyName("did")]
    public required Did Did { get; init; }

    /// <summary>Whether the member may read the space.</summary>
    [JsonPropertyName("read")]
    public required bool Read { get; init; }

    /// <summary>Whether the member's writes are part of the space. Without it they stay excluded even under <c>publicWrite</c>.</summary>
    [JsonPropertyName("write")]
    public required bool Write { get; init; }
}

/// <summary>Request body for <c>putMembers</c>.</summary>
public sealed class PutSpaceMembersRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The members to add or replace, at most 100.</summary>
    [JsonPropertyName("members")]
    public required IReadOnlyList<SpaceMember> Members { get; init; }
}

/// <summary>Request body for <c>removeMembers</c>.</summary>
public sealed class RemoveSpaceMembersRequest
{
    /// <summary>Reference to the space.</summary>
    [JsonPropertyName("space")]
    public required SpaceUri Space { get; init; }

    /// <summary>The DIDs of the members to remove, at most 100.</summary>
    [JsonPropertyName("dids")]
    public required IReadOnlyList<Did> Dids { get; init; }
}

/// <summary>Response from <c>listMembers</c>.</summary>
public sealed record ListSpaceMembersResponse : CursorPage<SpaceMember>
{
    /// <summary>This page's members.</summary>
    [JsonPropertyName("members")]
    public required IReadOnlyList<SpaceMember> Members { get; init; }

    /// <inheritdoc />
    [JsonIgnore]
    public override IReadOnlyList<SpaceMember> Items => Members;
}
