using System.Text.Json;
using System.Text.Json.Serialization;

namespace ATProtoNet.LexiconGenerator.Schema;

/// <summary>
/// A Lexicon schema document — the top-level JSON object in a <c>.json</c> schema file.
/// See: https://atproto.com/specs/lexicon
/// </summary>
public sealed class LexiconDocument
{
    [JsonPropertyName("lexicon")]
    public int Lexicon { get; set; } = 1;

    /// <summary>The fully-qualified NSID for this schema (e.g., "app.bsky.feed.post").</summary>
    [JsonPropertyName("id")]
    public string Id { get; set; } = "";

    [JsonPropertyName("revision")]
    public int? Revision { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary>Named definitions within this document. The "main" key is the primary definition.</summary>
    [JsonPropertyName("defs")]
    public Dictionary<string, LexiconSchema> Defs { get; set; } = new();
}

/// <summary>
/// A single schema node in a Lexicon document. The <see cref="Type"/> field determines
/// which other properties are meaningful (flat union — mirrors the JSON representation).
/// 
/// Definition types: record, space, query, procedure, subscription, permission-set, object, string, token, boolean, integer, blob, array, ref, union.
/// Property types: string, integer, boolean, blob, bytes, array, ref, union, object, unknown, cid-link.
/// </summary>
public sealed class LexiconSchema
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    // ── record / space ───────────────────────────────────────
    [JsonPropertyName("key")]
    public string? Key { get; set; }

    [JsonPropertyName("record")]
    public LexiconSchema? Record { get; set; }

    // ── space ────────────────────────────────────────────────
    /// <summary>
    /// The collections a space of this type is expected to hold — also the default
    /// collection set for a bare <c>space:</c> grant of this type.
    /// </summary>
    [JsonPropertyName("collections")]
    public List<string>? Collections { get; set; }

    // ── space / permission-set ───────────────────────────────
    /// <summary>A short name for the space type or permission set, shown to users.</summary>
    [JsonPropertyName("title")]
    public string? Title { get; set; }

    /// <summary>Localized <see cref="Title"/> values, keyed by language code.</summary>
    [JsonPropertyName("title:lang")]
    public Dictionary<string, string>? LocalizedTitles { get; set; }

    /// <summary>What the permission set grants, shown to users.</summary>
    [JsonPropertyName("detail")]
    public string? Detail { get; set; }

    /// <summary>Localized <see cref="Detail"/> values, keyed by language code.</summary>
    [JsonPropertyName("detail:lang")]
    public Dictionary<string, string>? LocalizedDetails { get; set; }

    /// <summary>The permissions a permission set grants.</summary>
    [JsonPropertyName("permissions")]
    public List<LexiconPermission>? Permissions { get; set; }

    // ── object ───────────────────────────────────────────────
    [JsonPropertyName("required")]
    public List<string>? Required { get; set; }

    [JsonPropertyName("nullable")]
    public List<string>? Nullable { get; set; }

    [JsonPropertyName("properties")]
    public Dictionary<string, LexiconSchema>? Properties { get; set; }

    // ── query / procedure ────────────────────────────────────
    [JsonPropertyName("parameters")]
    public LexiconSchema? Parameters { get; set; }

    [JsonPropertyName("input")]
    public LexiconBody? Input { get; set; }

    [JsonPropertyName("output")]
    public LexiconBody? Output { get; set; }

    [JsonPropertyName("errors")]
    public List<LexiconError>? Errors { get; set; }

    // ── subscription ─────────────────────────────────────────
    [JsonPropertyName("message")]
    public LexiconBody? Message { get; set; }

    // ── string constraints ───────────────────────────────────
    [JsonPropertyName("format")]
    public string? Format { get; set; }

    [JsonPropertyName("minLength")]
    public int? MinLength { get; set; }

    [JsonPropertyName("maxLength")]
    public int? MaxLength { get; set; }

    [JsonPropertyName("minGraphemes")]
    public int? MinGraphemes { get; set; }

    [JsonPropertyName("maxGraphemes")]
    public int? MaxGraphemes { get; set; }

    [JsonPropertyName("enum")]
    public List<string>? Enum { get; set; }

    [JsonPropertyName("knownValues")]
    public List<string>? KnownValues { get; set; }

    [JsonPropertyName("default")]
    public JsonElement? Default { get; set; }

    [JsonPropertyName("const")]
    public JsonElement? Const { get; set; }

    // ── integer constraints ──────────────────────────────────
    [JsonPropertyName("minimum")]
    public long? Minimum { get; set; }

    [JsonPropertyName("maximum")]
    public long? Maximum { get; set; }

    // ── array ────────────────────────────────────────────────
    [JsonPropertyName("items")]
    public LexiconSchema? Items { get; set; }

    // ── ref ──────────────────────────────────────────────────
    [JsonPropertyName("ref")]
    public string? Ref { get; set; }

    // ── union ────────────────────────────────────────────────
    [JsonPropertyName("refs")]
    public List<string>? Refs { get; set; }

    [JsonPropertyName("closed")]
    public bool? Closed { get; set; }

    // ── blob ─────────────────────────────────────────────────
    [JsonPropertyName("accept")]
    public List<string>? Accept { get; set; }

    [JsonPropertyName("maxSize")]
    public long? MaxSize { get; set; }
}

/// <summary>
/// One permission of a <c>permission-set</c> definition. Which fields apply depends on
/// <see cref="Resource"/>; see https://atproto.com/specs/permission.
/// </summary>
public sealed class LexiconPermission
{
    [JsonPropertyName("type")]
    public string Type { get; set; } = "";

    [JsonPropertyName("resource")]
    public string Resource { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }

    /// <summary><c>repo</c> and <c>space</c>: the record collections (NSIDs).</summary>
    [JsonPropertyName("collection")]
    public List<string>? Collection { get; set; }

    /// <summary><c>repo</c> and <c>space</c>: the record operations allowed; for <c>repo</c> all of them when absent.</summary>
    [JsonPropertyName("action")]
    public List<string>? Action { get; set; }

    /// <summary><c>space</c>: the space type (an NSID).</summary>
    [JsonPropertyName("spaceType")]
    public string? SpaceType { get; set; }

    /// <summary><c>space</c>: whose spaces — <c>*</c>, <c>self</c> (the default) or a DID.</summary>
    [JsonPropertyName("authority")]
    public string? Authority { get; set; }

    /// <summary><c>space</c>: one space key, or <c>*</c> (the default).</summary>
    [JsonPropertyName("skey")]
    public string? Skey { get; set; }

    /// <summary><c>space</c>: the operations on the space itself (<c>create</c>, <c>update</c>, <c>delete</c>).</summary>
    [JsonPropertyName("manage")]
    public List<string>? Manage { get; set; }

    /// <summary><c>rpc</c>: the XRPC methods (NSIDs).</summary>
    [JsonPropertyName("lxm")]
    public List<string>? Lxm { get; set; }

    /// <summary><c>rpc</c>: the audience; in a permission set only <c>*</c>.</summary>
    [JsonPropertyName("aud")]
    public string? Aud { get; set; }

    /// <summary><c>rpc</c>: take the audience from the <c>include:</c> scope instead.</summary>
    [JsonPropertyName("inheritAud")]
    public bool? InheritAud { get; set; }

    /// <summary>Parameters this model does not name — a linter finding, since servers ignore such a permission.</summary>
    [JsonExtensionData]
    public Dictionary<string, JsonElement>? OtherParameters { get; set; }
}

/// <summary>
/// An input/output/message body definition in a query, procedure, or subscription.
/// </summary>
public sealed class LexiconBody
{
    [JsonPropertyName("encoding")]
    public string? Encoding { get; set; }

    [JsonPropertyName("schema")]
    public LexiconSchema? Schema { get; set; }

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}

/// <summary>
/// An error definition returned by a query or procedure.
/// </summary>
public sealed class LexiconError
{
    [JsonPropertyName("name")]
    public string Name { get; set; } = "";

    [JsonPropertyName("description")]
    public string? Description { get; set; }
}
