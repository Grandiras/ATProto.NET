using System.Text.Json;
using ATProtoNet.Repo;

namespace ATProtoNet.Spaces;

// Reads and writes STAR archives (https://dasl.ing/star.html): the magic bytes, a DRISL metadata map, then
// key/value pairs each preceded by 0x01, and a final 0x00. Every length is an unsigned varint in its
// shortest form. What keys and values mean is the profile's, named by the metadata's $type.
internal static class StarArchive
{
    public const string ContentType = "application/vnd.dasl.star";

    // The limits both of the protocol's profiles observe.
    public const int MaxMetadataLength = 64 * 1024;
    public const int MaxKeyLength = 4 * 1024;
    public const int MaxValueLength = 1024 * 1024;

    private static readonly byte[] Magic = [0x2A, 0x6C, 0x01, 0x00];

    public static void Write(Stream output, byte[] metadata, IEnumerable<(byte[] Key, byte[] Value)> pairs)
    {
        output.Write(Magic);
        WriteFrame(output, metadata);
        foreach (var (key, value) in pairs)
        {
            output.WriteByte(1);
            WriteFrame(output, key);
            WriteFrame(output, value);
        }

        output.WriteByte(0);
    }

    private static void WriteFrame(Stream output, byte[] bytes)
    {
        var length = (uint)bytes.Length;
        for (; length >= 0x80; length >>= 7)
            output.WriteByte((byte)(length | 0x80));
        output.WriteByte((byte)length);
        output.Write(bytes);
    }

    // Reads an archive's header. The pairs follow through ReadPairAsync, on the same reader.
    //
    // maxBytes: The most the whole archive may take.
    //
    // Throws FormatException: The archive is malformed, or over a limit.
    public static async Task<(byte[] Metadata, Reader Pairs)> OpenAsync(Stream input, long maxBytes, CancellationToken cancellationToken)
    {
        var reader = new Reader(input, maxBytes);
        if (!(await reader.ReadAsync(Magic.Length, cancellationToken).ConfigureAwait(false)).AsSpan().SequenceEqual(Magic))
            throw new FormatException("this is not a STAR archive.");

        var metadata = await reader.ReadFrameAsync(MaxMetadataLength, cancellationToken).ConfigureAwait(false);
        if (!SpaceRecordCbor.TryValidateRecord(metadata, out var error))
            throw new FormatException($"the metadata is not a canonical DRISL map: {error}");
        if (!DagCborDecoder.Decode(metadata).TryGetProperty("$type", out var type) || type.ValueKind != JsonValueKind.String)
            throw new FormatException("the metadata names no $type.");
        return (metadata, reader);
    }

    internal sealed class Reader(Stream input, long remaining)
    {
        private readonly byte[] _byte = new byte[1];

        // The next pair, or null at the end of the archive, which must also be the end of the stream.
        public async Task<(byte[] Key, byte[] Value)?> ReadPairAsync(CancellationToken cancellationToken)
        {
            switch (await ReadByteAsync(cancellationToken).ConfigureAwait(false))
            {
                case 1:
                    var key = await ReadFrameAsync(MaxKeyLength, cancellationToken).ConfigureAwait(false);
                    return (key, await ReadFrameAsync(MaxValueLength, cancellationToken).ConfigureAwait(false));
                case 0 when await input.ReadAsync(_byte, cancellationToken).ConfigureAwait(false) == 0:
                    return null;
                case 0:
                    throw new FormatException("there are bytes after the end of the archive.");
                case var control:
                    throw new FormatException($"0x{control:X2} is not a control byte.");
            }
        }

        // Reads a length and that many bytes. The length is checked before anything is allocated for it.
        public async Task<byte[]> ReadFrameAsync(int maxLength, CancellationToken cancellationToken)
        {
            ulong length = 0;
            for (var shift = 0; ; shift += 7)
            {
                var b = await ReadByteAsync(cancellationToken).ConfigureAwait(false);
                length |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80)
                {
                    if (b == 0 && shift > 0)
                        throw new FormatException("a length is not in its shortest form.");
                    break;
                }

                // Nine bytes are the most a varint may take.
                if (shift == 56)
                    throw new FormatException("a length is too long.");
            }

            return length <= (ulong)maxLength
                ? await ReadAsync((int)length, cancellationToken).ConfigureAwait(false)
                : throw new FormatException($"a length of {length} exceeds the limit of {maxLength}.");
        }

        public async Task<byte[]> ReadAsync(int length, CancellationToken cancellationToken)
        {
            Take(length);
            var bytes = new byte[length];
            return await input.ReadAtLeastAsync(bytes, length, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false) == length
                ? bytes
                : throw new FormatException("the archive ends early.");
        }

        private async ValueTask<byte> ReadByteAsync(CancellationToken cancellationToken)
        {
            Take(1);
            return await input.ReadAsync(_byte, cancellationToken).ConfigureAwait(false) == 1
                ? _byte[0]
                : throw new FormatException("the archive ends early.");
        }

        private void Take(int length)
        {
            if ((remaining -= length) < 0)
                throw new FormatException("the archive is over the size limit.");
        }
    }
}
