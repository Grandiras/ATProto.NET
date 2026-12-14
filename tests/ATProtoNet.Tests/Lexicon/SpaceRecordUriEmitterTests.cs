using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using ATProtoNet.LexiconGenerator.CodeGen;
using ATProtoNet.LexiconGenerator.Schema;
using Microsoft.CodeAnalysis;

namespace ATProtoNet.Tests.Lexicon;

/// <summary>
/// An at-uri in a record that a space type lists is an <c>at:space/</c> address, so the emitter types it
/// <c>SpaceRecordUri</c> — and the same for every object such a record is made of, unless an object
/// outside of the space shares it.
/// </summary>
public partial class SpaceRecordUriEmitterTests
{
    private const string SpaceNsid = "com.example.sp.space";

    private static readonly JsonSerializerOptions s_options = new() { PropertyNameCaseInsensitive = true };

    private static string Doc(string id, string defs) => $$"""{ "lexicon": 1, "id": "{{id}}", "defs": { {{defs}} } }""";

    private static string Obj(string props) => $$"""{ "type": "object", "properties": { {{props}} } }""";

    private static string Ref(string r) => $$"""{ "type": "ref", "ref": "{{r}}" }""";

    private const string AtUri = """{ "type": "string", "format": "at-uri" }""";

    private static string Record(string props) => $$"""{ "type": "record", "key": "tid", "record": {{Obj(props)}} }""";

    private static readonly string Space =
        Doc(SpaceNsid, """ "main": { "type": "space", "key": "any", "title": "Sp", "collections": ["com.example.sp.post", "com.example.sp.cyc"] } """);

    // Every at-uri property is named for the route that reaches its object from a listed record.
    private static readonly string[] s_documents =
    [
        Doc("com.example.sp.post", $$"""
            "main": {{Record($$"""
                "uriDirect": {{AtUri}},
                "uriList": { "type": "array", "items": {{AtUri}} },
                "local": {{Ref("#local")}},
                "cross": {{Ref("com.example.sp.shared#cross")}},
                "union": { "type": "union", "refs": ["#unionLocal", "com.example.sp.shared#unionCross"] },
                "items": { "type": "array", "items": {{Ref("#item")}} },
                "inline": {{Obj($$""" "deeper": {{Obj($$""" "uriInline": {{AtUri}} """)}} """)}},
                "hop": {{Ref("#hop1")}},
                "shared": {{Ref("#both")}},
                "free": {{Ref("#none")}}
                """)}},
            "local": {{Obj($$""" "uriLocal": {{AtUri}} """)}},
            "unionLocal": {{Obj($$""" "uriUnionLocal": {{AtUri}} """)}},
            "item": {{Obj($$""" "uriItem": {{AtUri}} """)}},
            "hop1": {{Obj($$""" "next": {{Ref("#hop2")}} """)}},
            "hop2": {{Obj($$""" "uriHop": {{AtUri}} """)}},
            "both": {{Obj($$""" "uriBoth": {{AtUri}} """)}},
            "none": {{Obj(""" "label": { "type": "string" } """)}}
            """),
        Doc("com.example.sp.shared", $$"""
            "cross": {{Obj($$""" "uriCross": {{AtUri}} """)}},
            "unionCross": {{Obj($$""" "uriUnionCross": {{AtUri}} """)}}
            """),
        Doc("com.example.sp.cyc", $$"""
            "main": {{Record($$""" "a": {{Ref("#a")}} """)}},
            "a": {{Obj($$""" "uriCycA": {{AtUri}}, "b": {{Ref("#b")}} """)}},
            "b": {{Obj($$""" "uriCycB": {{AtUri}}, "a": {{Ref("#a")}} """)}}
            """),
        Doc("com.example.sp.note", $$"""
            "main": {{Record($$"""
                "uriNote": {{AtUri}},
                "shared": {{Ref("com.example.sp.post#both")}},
                "free": {{Ref("com.example.sp.post#none")}}
                """)}}
            """),
    ];

    private static readonly string[] s_spaceProps =
    [
        "uriDirect", "uriList", "uriLocal", "uriCross", "uriUnionLocal", "uriUnionCross", "uriItem", "uriInline", "uriHop", "uriCycA", "uriCycB",
    ];

    private static readonly string[] s_publicProps = ["uriBoth", "uriNote"];

    private static (List<(string Path, string Content)> Files, IReadOnlyList<string> Warnings) Emit(IEnumerable<string> documents)
    {
        var emitter = new CSharpEmitter("Sp.Lexicon");
        var files = emitter.EmitAll(documents.Select(d => JsonSerializer.Deserialize<LexiconDocument>(d, s_options)!)).ToList();
        return (files.Select(f => (f.Path, f.Content.ReplaceLineEndings("\n"))).ToList(), emitter.Warnings);
    }

    private static string TypeOf(List<(string Path, string Content)> files, string property)
    {
        var matches = files.Select(f => PropertyPattern(property).Match(f.Content)).Where(m => m.Success).ToList();
        Assert.True(matches.Count == 1, $"expected exactly one property {property}, found {matches.Count}");
        return matches[0].Groups["t"].Value;
    }

    private static Regex PropertyPattern(string property) =>
        new($@"public (?:required )?(?<t>[^\n]+?) {property} \{{", RegexOptions.IgnoreCase);

    public static TheoryData<bool, bool, int> Runs()
    {
        var data = new TheoryData<bool, bool, int>();
        foreach (var withSpace in new[] { true, false })
            foreach (var reverse in new[] { false, true })
                for (var rotate = 0; rotate < 3; rotate++)
                    data.Add(withSpace, reverse, rotate);
        return data;
    }

    [Theory]
    [MemberData(nameof(Runs))]
    public void Emit_AtUriFields_AreSpaceRecordUrisOnlyForRecordsOfASpaceInAnyDocumentOrder(bool withSpace, bool reverse, int rotate)
    {
        var documents = s_documents.Prepend(Space).Skip(withSpace ? 0 : 1).ToList();
        if (reverse) documents.Reverse();
        documents = documents.Skip(rotate).Concat(documents.Take(rotate)).ToList();

        var (files, warnings) = Emit(documents);

        foreach (var property in s_spaceProps)
            Assert.Equal(withSpace ? "SpaceRecordUri" : "AtUri", TypeOf(files, property).Replace("IReadOnlyList<", "").TrimEnd('>', '?'));
        foreach (var property in s_publicProps)
            Assert.Equal("AtUri", TypeOf(files, property).TrimEnd('?'));

        var spaceFiles = files.Where(f => f.Content.Contains("SpaceRecordUri")).ToList();
        Assert.Equal(withSpace, spaceFiles.Count > 0);
        Assert.All(spaceFiles, f => Assert.Contains("using ATProtoNet.Spaces;", f.Content));
        Assert.Equal(withSpace ? 1 : 0, warnings.Count);
        if (withSpace)
        {
            Assert.Contains("com.example.sp.post#both", warnings[0]);
            Assert.DoesNotContain("#none", warnings[0]);
        }
    }

    [Fact]
    public void Emit_SpaceRecords_CompileAndRoundTripASpaceUri()
    {
        var (files, _) = Emit(s_documents.Prepend(Space));
        var compilation = CSharpEmitterCompileTests.Compile(files);
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        Assert.True(result.Success, string.Join("\n", result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));

        var type = Assembly.Load(stream.ToArray()).GetTypes().Single(t => t.IsClass && t.Name.StartsWith("Post") && t.GetProperty("UriDirect") is not null);
        const string uri = "at:space/did:plc:abcdefghijklmnopqrstuvwx/com.example.sp.space/main/did:plc:zyxwvutsrqponmlkjihgfedc/com.example.sp.post/3kabc";
        var json = $$"""{ "uriDirect": "{{uri}}", "uriList": ["{{uri}}"], "local": { "uriLocal": "{{uri}}" } }""";

        var record = JsonSerializer.Deserialize(json, type, s_options)!;
        var again = JsonSerializer.Serialize(record, type, s_options);

        Assert.Equal(3, Regex.Matches(again, Regex.Escape(uri)).Count);
    }
}
