using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace AissMultiplayer.Net;

/// <summary>Builds one framed packet: kind byte followed by a binary payload.</summary>
internal sealed class PacketWriter
{
    private readonly MemoryStream _stream = new();
    private readonly BinaryWriter _writer;

    public PacketWriter(PacketKind kind)
    {
        _writer = new BinaryWriter(_stream, Encoding.UTF8);
        _writer.Write((byte)kind);
    }

    public PacketWriter Int(int value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Long(long value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Float(float value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Double(double value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Bool(bool value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Byte(byte value)
    {
        _writer.Write(value);
        return this;
    }

    public PacketWriter Str(string? value)
    {
        _writer.Write(value ?? string.Empty);
        return this;
    }

    public PacketWriter Vec(Vector3 value)
    {
        return Float(value.x).Float(value.y).Float(value.z);
    }

    /// <summary>Large JSON documents are gzip-compressed; snapshots shrink about tenfold.</summary>
    public PacketWriter Blob(string value)
    {
        var raw = Encoding.UTF8.GetBytes(value);
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        var bytes = packed.ToArray();
        _writer.Write(bytes.Length);
        _writer.Write(bytes);
        return this;
    }

    public byte[] ToArray()
    {
        _writer.Flush();
        return _stream.ToArray();
    }
}
