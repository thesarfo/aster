using System.Buffers.Binary;
using System.Text;

namespace Aster.Kv;

/// <summary>
/// A partition's whole dictionary in one file, so recovery can start from it instead of
/// replaying the log from the beginning of time.
/// </summary>
/// <remarks>
/// <para>
/// Format: <c>[magic "ASNP"][version: int32][count: int64]</c>, then per entry
/// <c>[key length: int32][key: UTF-8][value length: int32][value]</c>, then a CRC32 of
/// everything before it. Little-endian throughout.
/// </para>
/// <para>
/// A snapshot is written to a temp file, synced, and renamed over the old one, so a crash leaves
/// either the old snapshot or the new one, never half of one. A snapshot that fails its checksum
/// anyway means the disk lost data, and opening the store fails rather than carrying on without it.
/// </para>
/// </remarks>
internal static class Snapshot
{
    private const uint Magic = 0x504E5341; // "ASNP"
    private const int Version = 1;

    public static void Write(string path, Dictionary<string, byte[]> data)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None, bufferSize: 64 * 1024))
        {
            var crc = Crc32.Initial;
            var buffer = new byte[256];

            void Put(ReadOnlySpan<byte> bytes)
            {
                crc = Crc32.Update(crc, bytes);
                file.Write(bytes);
            }

            Span<byte> header = stackalloc byte[16];
            BinaryPrimitives.WriteUInt32LittleEndian(header, Magic);
            BinaryPrimitives.WriteInt32LittleEndian(header[4..], Version);
            BinaryPrimitives.WriteInt64LittleEndian(header[8..], data.Count);
            Put(header);

            foreach (var (key, value) in data)
            {
                var keyBytes = Encoding.UTF8.GetByteCount(key);
                var size = 4 + keyBytes + 4 + value.Length;
                if (buffer.Length < size)
                {
                    buffer = new byte[Math.Max(size, buffer.Length * 2)];
                }

                var span = buffer.AsSpan(0, size);
                BinaryPrimitives.WriteInt32LittleEndian(span, keyBytes);
                Encoding.UTF8.GetBytes(key, span[4..]);
                BinaryPrimitives.WriteInt32LittleEndian(span[(4 + keyBytes)..], value.Length);
                value.CopyTo(span[(8 + keyBytes)..]);
                Put(span);
            }

            Span<byte> trailer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32LittleEndian(trailer, Crc32.Finish(crc));
            file.Write(trailer);
            file.Flush(flushToDisk: true);
        }

        File.Move(temp, path, overwrite: true);
    }

    /// <summary>Loads the snapshot at <paramref name="path"/> into <paramref name="data"/>, if there is one.</summary>
    public static void Load(string path, Dictionary<string, byte[]> data)
    {
        File.Delete(path + ".tmp");
        if (!File.Exists(path))
        {
            return;
        }

        ReadOnlySpan<byte> bytes = File.ReadAllBytes(path);
        if (bytes.Length < 20
            || BinaryPrimitives.ReadUInt32LittleEndian(bytes) != Magic
            || BinaryPrimitives.ReadInt32LittleEndian(bytes[4..]) != Version
            || Crc32.Compute(bytes[..^4]) != BinaryPrimitives.ReadUInt32LittleEndian(bytes[^4..]))
        {
            throw new InvalidDataException($"Snapshot {path} is damaged.");
        }

        var count = BinaryPrimitives.ReadInt64LittleEndian(bytes[8..]);
        var rest = bytes[16..^4];
        for (long i = 0; i < count; i++)
        {
            var keyBytes = BinaryPrimitives.ReadInt32LittleEndian(rest);
            var key = Encoding.UTF8.GetString(rest.Slice(4, keyBytes));
            rest = rest[(4 + keyBytes)..];
            var valueLength = BinaryPrimitives.ReadInt32LittleEndian(rest);
            data[key] = rest.Slice(4, valueLength).ToArray();
            rest = rest[(4 + valueLength)..];
        }
    }
}
