using System.Text.Json;
using ATProtoNet.Repo;
using ATProtoNet.Spaces;

namespace ATProtoNet.Tests.Spaces;

/// <summary>
/// The STAR reader and writer against the format's interop fixtures (<c>Spaces/TestData</c>), and the
/// limits and truncations they do not cover.
/// </summary>
public class StarArchiveTests
{
    public sealed record Fixture(string Comment, string Star_hex, Fixture.Contents? Decoded)
    {
        public sealed record Contents(JsonElement Meta, Pair[] Pairs);

        public sealed record Pair(string Key_hex, string Value_hex);

        public byte[] Star => Convert.FromHexString(Star_hex);
    }

    private static readonly Dictionary<string, Fixture> Valid = ReadFixtures("valid-star-fixtures.json");
    private static readonly Dictionary<string, Fixture> Invalid = ReadFixtures("invalid-star-fixtures.json");

    public static TheoryData<string> ValidFixtures() => new(Valid.Keys);

    public static TheoryData<string> InvalidFixtures() => new(Invalid.Keys);

    private static Dictionary<string, Fixture> ReadFixtures(string file) =>
        JsonSerializer.Deserialize<Fixture[]>(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Spaces", "TestData", file)),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!.ToDictionary(f => f.Comment);

    private static async Task<(byte[] Metadata, List<(byte[] Key, byte[] Value)> Pairs)> ReadAsync(Stream star, long maxBytes = long.MaxValue)
    {
        var (metadata, reader) = await StarArchive.OpenAsync(star, maxBytes, default);
        var pairs = new List<(byte[], byte[])>();
        while (await reader.ReadPairAsync(default) is { } pair)
            pairs.Add(pair);
        return (metadata, pairs);
    }

    // Every archive is read both whole and one byte at a time, for the reads that span chunks.
    private static Stream[] Chunkings(byte[] star) => [new MemoryStream(star), new TrickleStream(star)];

    [Theory]
    [MemberData(nameof(ValidFixtures))]
    public async Task Read_ValidInteropFixture_YieldsItsMetadataAndPairs(string comment)
    {
        var fixture = Valid[comment];
        foreach (var stream in Chunkings(fixture.Star))
        {
            var (metadata, pairs) = await ReadAsync(stream);

            Assert.True(JsonElement.DeepEquals(fixture.Decoded!.Meta, DagCborDecoder.Decode(metadata)));
            Assert.Equal(
                fixture.Decoded.Pairs.Select(p => (p.Key_hex, p.Value_hex)),
                pairs.Select(p => (Convert.ToHexString(p.Key), Convert.ToHexString(p.Value))));
        }
    }

    [Theory]
    [MemberData(nameof(ValidFixtures))]
    public void Write_ValidInteropFixture_YieldsTheSameBytes(string comment)
    {
        var fixture = Valid[comment];
        using var output = new MemoryStream();

        StarArchive.Write(
            output,
            DagCborEncoder.Encode(fixture.Decoded!.Meta),
            fixture.Decoded.Pairs.Select(p => (Convert.FromHexString(p.Key_hex), Convert.FromHexString(p.Value_hex))));

        Assert.Equal(fixture.Star_hex, Convert.ToHexString(output.ToArray()));
    }

    [Theory]
    [MemberData(nameof(InvalidFixtures))]
    public async Task Read_InvalidInteropFixture_Throws(string comment)
    {
        foreach (var stream in Chunkings(Invalid[comment].Star))
            await Assert.ThrowsAsync<FormatException>(() => ReadAsync(stream));
    }

    private static readonly byte[] Metadata = DagCborEncoder.Encode(new Dictionary<string, object> { ["$type"] = "test" });

    private static byte[] Star(byte[] metadata, params (byte[] Key, byte[] Value)[] pairs)
    {
        using var output = new MemoryStream();
        StarArchive.Write(output, metadata, pairs);
        return output.ToArray();
    }

    // A metadata map of exactly this many bytes: {"$type": "x…"} takes 7 bytes and the string's header.
    private static byte[] MetadataOf(int length) =>
        DagCborEncoder.Encode(new Dictionary<string, object> { ["$type"] = new string('x', length - 10) });

    [Fact]
    public async Task Read_EveryPrefixOfAnArchive_Throws()
    {
        var star = Star(Metadata, ([1, 2], [3, 4, 5]), ([6], new byte[200]));

        Assert.Equal(2, (await ReadAsync(new MemoryStream(star))).Pairs.Count);
        for (var length = 0; length < star.Length; length++)
            await Assert.ThrowsAsync<FormatException>(() => ReadAsync(new MemoryStream(star, 0, length)));
    }

    // The limits proposal 0016 names ("Archive limits"), exactly at each and one byte past it.
    [Theory]
    [InlineData(65_536, 0, 0, true)]
    [InlineData(65_537, 0, 0, false)]
    [InlineData(1024, 4096, 0, true)]
    [InlineData(1024, 4097, 0, false)]
    [InlineData(1024, 1, 1_048_576, true)]
    [InlineData(1024, 1, 1_048_577, false)]
    public async Task Read_LengthsAroundTheProfileLimits_AreCapped(int metadata, int key, int value, bool accepted)
    {
        var star = Star(MetadataOf(metadata), (new byte[key], new byte[value]));

        var error = await Record.ExceptionAsync(() => ReadAsync(new MemoryStream(star)));

        if (accepted)
            Assert.Null(error);
        else
            Assert.Contains("exceeds the limit", Assert.IsType<FormatException>(error).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("818040")]             // 1 MiB + 1
    [InlineData("FFFFFFFF07")]         // int.MaxValue
    [InlineData("FFFFFFFFFFFFFFFF7F")] // the largest nine-byte varint
    public async Task Read_AnOversizedLength_IsRefusedBeforeItsBytesAreRead(string varint)
    {
        // The archive ends with the length itself: it alone must refuse it, before any allocation for it.
        byte[] star = [.. Star(Metadata)[..^1], 1, 1, 0xAA, .. Convert.FromHexString(varint)];

        var error = await Assert.ThrowsAsync<FormatException>(() => ReadAsync(new MemoryStream(star)));

        Assert.Contains("exceeds the limit", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Read_ArchiveOverMaxBytes_IsRefused()
    {
        var star = Star(Metadata, ([1], new byte[500]));

        Assert.Single((await ReadAsync(new MemoryStream(star), maxBytes: star.Length)).Pairs);
        await Assert.ThrowsAsync<FormatException>(() => ReadAsync(new MemoryStream(star), maxBytes: star.Length - 1));
    }

    [Fact]
    public async Task Read_WhenCancelled_Throws()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => StarArchive.OpenAsync(new MemoryStream(Star(Metadata)), long.MaxValue, cancelled.Token));
    }

    /// <summary>A stream that hands out one byte per read, as a slow connection might.</summary>
    internal sealed class TrickleStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            base.ReadAsync(buffer[..Math.Min(1, buffer.Length)], cancellationToken);

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            base.ReadAsync(buffer, offset, Math.Min(1, count), cancellationToken);
    }
}
