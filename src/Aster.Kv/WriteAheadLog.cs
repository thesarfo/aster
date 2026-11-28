using System.Buffers.Binary;
using System.Text;

namespace Aster.Kv;

/// <summary>
/// An append-only file of puts and deletes for one partition. Replaying it from the start
/// rebuilds the partition's data.
/// </summary>
/// <remarks>
/// <para>
/// Each record is <c>[payload length: int32][CRC32 of payload: uint32][payload]</c>, and the
/// payload is <c>[op: byte][key length: int32][key: UTF-8]</c>, plus
/// <c>[value length: int32][value]</c> for a put. Little-endian throughout.
/// </para>
/// <para>
/// A crash can leave the last record half written. Replay stops at the first record that is
/// short or fails its checksum, and cuts the file there, so new records never follow garbage.
/// Only records that were never acknowledged can be lost this way, because a write is only
/// acknowledged after <see cref="Flush"/>.
/// </para>
/// </remarks>
internal sealed class WriteAheadLog : IDisposable
{
    private const byte PutOp = 1;
    private const byte DeleteOp = 2;
    private const int HeaderSize = 8;

    private readonly FileStream _file;
    private readonly bool _syncToDisk;
    private byte[] _buffer = new byte[256];
    private long _flushes;

    private WriteAheadLog(FileStream file, bool syncToDisk)
    {
        _file = file;
        _syncToDisk = syncToDisk;
    }

    /// <summary>Bytes past the last good record that replay cut off.</summary>
    public long DiscardedBytes { get; private init; }

    /// <summary>Opens or creates the log at <paramref name="path"/> and replays it into <paramref name="data"/>.</summary>
    public static WriteAheadLog Open(string path, Dictionary<string, byte[]> data, bool syncToDisk)
    {
        var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read, bufferSize: 64 * 1024);
        try
        {
            var validEnd = Replay(file, data);
            var discarded = file.Length - validEnd;
            file.SetLength(validEnd);
            file.Seek(validEnd, SeekOrigin.Begin);
            return new WriteAheadLog(file, syncToDisk) { DiscardedBytes = discarded };
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    public void AppendPut(string key, byte[] value)
    {
        var keyBytes = Encoding.UTF8.GetByteCount(key);
        var payload = 1 + 4 + keyBytes + 4 + value.Length;
        var span = Reserve(payload);
        span[0] = PutOp;
        BinaryPrimitives.WriteInt32LittleEndian(span[1..], keyBytes);
        Encoding.UTF8.GetBytes(key, span[5..]);
        BinaryPrimitives.WriteInt32LittleEndian(span[(5 + keyBytes)..], value.Length);
        value.CopyTo(span[(9 + keyBytes)..]);
        Write(payload);
    }

    public void AppendDelete(string key)
    {
        var keyBytes = Encoding.UTF8.GetByteCount(key);
        var payload = 1 + 4 + keyBytes;
        var span = Reserve(payload);
        span[0] = DeleteOp;
        BinaryPrimitives.WriteInt32LittleEndian(span[1..], keyBytes);
        Encoding.UTF8.GetBytes(key, span[5..]);
        Write(payload);
    }

    public long Flushes => Volatile.Read(ref _flushes);

    /// <summary>Size of the log, including anything appended but not yet flushed.</summary>
    public long Length => _file.Length;

    /// <summary>Empties the log. Only safe once a snapshot holds everything it recorded.</summary>
    public void Reset()
    {
        _file.Flush();
        _file.SetLength(0);
        _file.Seek(0, SeekOrigin.Begin);
        _file.Flush(flushToDisk: _syncToDisk);
    }

    /// <summary>Pushes everything appended so far to the OS, and to the disk if asked to sync.</summary>
    public void Flush()
    {
        _file.Flush(flushToDisk: _syncToDisk);
        Volatile.Write(ref _flushes, _flushes + 1);
    }

    public void Dispose() => _file.Dispose();

    private Span<byte> Reserve(int payload)
    {
        if (_buffer.Length < HeaderSize + payload)
        {
            _buffer = new byte[Math.Max(HeaderSize + payload, _buffer.Length * 2)];
        }

        return _buffer.AsSpan(HeaderSize, payload);
    }

    private void Write(int payload)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_buffer, payload);
        BinaryPrimitives.WriteUInt32LittleEndian(_buffer.AsSpan(4), Crc32.Compute(_buffer.AsSpan(HeaderSize, payload)));
        _file.Write(_buffer, 0, HeaderSize + payload);
    }

    // Returns the offset just past the last good record.
    private static long Replay(FileStream file, Dictionary<string, byte[]> data)
    {
        var header = new byte[HeaderSize];
        var payload = Array.Empty<byte>();
        long validEnd = 0;
        while (true)
        {
            if (file.ReadAtLeast(header, HeaderSize, throwOnEndOfStream: false) < HeaderSize)
            {
                return validEnd;
            }

            var length = BinaryPrimitives.ReadInt32LittleEndian(header);
            var crc = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4));
            if (length <= 0 || length > file.Length - file.Position)
            {
                return validEnd;
            }

            if (payload.Length < length)
            {
                payload = new byte[length];
            }

            file.ReadExactly(payload, 0, length);
            var record = payload.AsSpan(0, length);
            if (Crc32.Compute(record) != crc || !TryApply(record, data))
            {
                return validEnd;
            }

            validEnd = file.Position;
        }
    }

    private static bool TryApply(ReadOnlySpan<byte> record, Dictionary<string, byte[]> data)
    {
        if (record.Length < 5)
        {
            return false;
        }

        var keyBytes = BinaryPrimitives.ReadInt32LittleEndian(record[1..]);
        if (keyBytes < 0 || 5 + keyBytes > record.Length)
        {
            return false;
        }

        var key = Encoding.UTF8.GetString(record.Slice(5, keyBytes));
        var rest = record[(5 + keyBytes)..];
        switch (record[0])
        {
            case PutOp when rest.Length >= 4 && BinaryPrimitives.ReadInt32LittleEndian(rest) == rest.Length - 4:
                data[key] = rest[4..].ToArray();
                return true;
            case DeleteOp when rest.IsEmpty:
                data.Remove(key);
                return true;
            default:
                return false;
        }
    }
}

internal static class Crc32
{
    private static readonly uint[] Table = BuildTable();

    public const uint Initial = 0xFFFFFFFFu;

    public static uint Compute(ReadOnlySpan<byte> bytes) => Finish(Update(Initial, bytes));

    public static uint Update(uint crc, ReadOnlySpan<byte> bytes)
    {
        foreach (var b in bytes)
        {
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    public static uint Finish(uint crc) => ~crc;

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            var c = i;
            for (var k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }

            table[i] = c;
        }

        return table;
    }
}
