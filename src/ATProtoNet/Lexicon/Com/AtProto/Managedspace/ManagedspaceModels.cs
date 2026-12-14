using System.Text.Json.Serialization;

namespace ATProtoNet.Lexicon.Com.AtProto.Managedspace;

/// <summary>Response from <c>checkAccess</c>, served by a space's managing app.</summary>
public sealed class CheckSpaceAccessResponse
{
    /// <summary>Whether the account may read the space.</summary>
    [JsonPropertyName("read")]
    public required bool Read { get; init; }

    /// <summary>Whether the account's writes are part of the space.</summary>
    [JsonPropertyName("write")]
    public required bool Write { get; init; }
}
