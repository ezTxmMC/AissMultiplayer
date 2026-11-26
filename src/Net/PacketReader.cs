using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEngine;

namespace AissMultiplayer.Net;

internal sealed class PacketReader
{
    private const int MaxBlobBytes = 64 * 1024 * 1024;

    private readonly BinaryReader _reader;

    public PacketKind Kind { get; }

    public PacketReader(byte[] frame)
    {
        _reader = new BinaryReader(new MemoryStream(frame), Encoding.UTF8);
        Kind = (PacketKind)_reader.ReadByte();
    }

    public int Int() => _reader.ReadInt32();
    public long Long() => _reader.ReadInt64();
    public float Float() => _reader.ReadSingle();
    public double Double() => _reader.ReadDouble();
    public bool Bool() => _reader.ReadBoolean();
    public byte Byte() => _reader.ReadByte();
    public string Str() => _reader.ReadString();
    public Vector3 Vec() => new(Float(), Float(), Float());

    public string Blob()
    {
        var length = _reader.ReadInt32();
        if (length < 0 || length > MaxBlobBytes)
        {
            throw new InvalidDataException($"blob length {length} out of range");
        }

        var packed = _reader.ReadBytes(length);
        using var gzip = new GZipStream(new MemoryStream(packed), CompressionMode.Decompress);
        using var text = new StreamReader(gzip, Encoding.UTF8);
        return text.ReadToEnd();
    }

    public static bool IsFinite(Vector3 value) =>
        !float.IsNaN(value.x) && !float.IsNaN(value.y) && !float.IsNaN(value.z)
        && !float.IsInfinity(value.x) && !float.IsInfinity(value.y) && !float.IsInfinity(value.z);

    public static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidDataException(message);
        }
    }
}
