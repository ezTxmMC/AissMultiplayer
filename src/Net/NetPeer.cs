using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace AissMultiplayer.Net;

/// <summary>
/// One framed TCP connection. Reads and writes run on background threads; received frames
/// are queued and drained on the Unity main thread, so game code never runs off-thread.
/// </summary>
internal sealed class NetPeer : IDisposable
{
    private const int MaxFrameBytes = 64 * 1024 * 1024;
    private const int MaxQueuedSends = 4096;

    /// <summary>Bytes queued for sending before the peer counts as stalled and is closed (frames can be up to 64 MB).</summary>
    private const long MaxQueuedBytes = 256L * 1024 * 1024;

    /// <summary>A write blocked this long on a peer that stopped reading fails and closes the connection.</summary>
    private const int SendTimeoutMs = 30_000;

    /// <summary>A peer closed with <see cref="CloseAfterSend"/> is closed hard after this long, drained or not.</summary>
    private const int CloseAfterSendMs = 5_000;

    private long _queuedBytes;

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private readonly BlockingCollection<byte[]> _outgoing = new(MaxQueuedSends);
    private readonly ConcurrentQueue<byte[]> _incoming = new();
    private readonly Thread _reader;
    private readonly Thread _writer;
    private readonly object _closeLock = new();
    private readonly long _openedTimestamp = Stopwatch.GetTimestamp();
    private volatile bool _closed;
    private volatile int _frameLimit;
    private long _lastReceiveTimestamp = Stopwatch.GetTimestamp();

    public int Id { get; }
    public string RemoteAddress { get; }

    /// <summary>Remote IP without port; IPv4-mapped IPv6 addresses are reported as IPv4.</summary>
    public string RemoteIp { get; }

    public bool IsOpen => !_closed;

    /// <summary>Seconds since the last complete frame arrived (pings arrive every 2 s on a healthy link).</summary>
    public double SecondsSinceReceive => (Stopwatch.GetTimestamp() - Interlocked.Read(ref _lastReceiveTimestamp)) / (double)Stopwatch.Frequency;
    /// <summary>Seconds since the connection was accepted or opened.</summary>
    public double SecondsOpen => (Stopwatch.GetTimestamp() - _openedTimestamp) / (double)Stopwatch.Frequency;

    /// <summary>Written before the peer is marked closed, so a reader that sees <see cref="IsOpen"/> false also sees the reason.</summary>
    public string CloseReason { get; private set; } = string.Empty;

    /// <param name="frameLimit">Largest frame accepted until <see cref="LiftFrameLimit"/> (a host keeps unjoined peers small).</param>
    public NetPeer(int id, TcpClient client, int frameLimit = MaxFrameBytes)
    {
        Id = id;
        _frameLimit = Math.Min(frameLimit, MaxFrameBytes);
        _client = client;
        _client.NoDelay = true;
        _client.ReceiveBufferSize = 1 << 20;
        _client.SendBufferSize = 1 << 20;
        _client.SendTimeout = SendTimeoutMs;
        _stream = client.GetStream();
        RemoteAddress = client.Client.RemoteEndPoint?.ToString() ?? "?";
        RemoteIp = IpOf(client.Client.RemoteEndPoint);
        _reader = new Thread(ReadLoop) { IsBackground = true, Name = $"aiss-mp-read-{id}" };
        _writer = new Thread(WriteLoop) { IsBackground = true, Name = $"aiss-mp-write-{id}" };
        _reader.Start();
        _writer.Start();
    }

    public void Send(byte[] frame)
    {
        if (_closed)
        {
            return;
        }

        if (Interlocked.Add(ref _queuedBytes, frame.Length) > MaxQueuedBytes)
        {
            Close("send queue overflow (the other side stopped reading)");
            return;
        }

        try
        {
            if (!_outgoing.TryAdd(frame))
            {
                Close("send queue overflow");
            }
        }
        catch (InvalidOperationException)
        {
            // The reader or writer thread closed the peer between the check and the add.
        }
    }

    public void Send(PacketWriter packet) => Send(packet.ToArray());

    public bool TryReceive(out byte[] frame) => _incoming.TryDequeue(out frame!);

    /// <summary>The handshake is done: frames up to the full limit are accepted.</summary>
    public void LiftFrameLimit() => _frameLimit = MaxFrameBytes;

    /// <summary>Closes the socket now, also after <see cref="CloseAfterSend"/> (a writer blocked on a peer that never reads is released).</summary>
    public void Close(string reason)
    {
        MarkClosed(reason);
        try
        {
            _client.Close();
        }
        catch (Exception)
        {
            // Socket teardown races with the reader thread; the peer is closed either way.
        }
    }

    /// <summary>
    /// Stops accepting new frames, lets queued ones (e.g. a rejection reason) go out, then closes. The caller may
    /// forget the peer: if the remote never reads, the socket is closed hard after <see cref="CloseAfterSendMs"/>,
    /// which also releases the writer thread.
    /// </summary>
    public void CloseAfterSend(string reason)
    {
        MarkClosed(reason);
        System.Threading.Tasks.Task.Delay(CloseAfterSendMs).ContinueWith(_ => Close(reason), System.Threading.Tasks.TaskScheduler.Default);
    }

    private void MarkClosed(string reason)
    {
        lock (_closeLock)
        {
            if (_closed)
            {
                return;
            }

            CloseReason = reason;
            _closed = true;
        }

        _outgoing.CompleteAdding();
    }

    public void Dispose() => Close("disposed");

    private void ReadLoop()
    {
        try
        {
            var header = new byte[4];
            while (!_closed)
            {
                ReadExactly(header);
                var length = BitConverter.ToInt32(header, 0);
                if (length <= 0 || length > _frameLimit)
                {
                    throw new InvalidDataException($"invalid frame length {length}");
                }

                var frame = new byte[length];
                ReadExactly(frame);
                _incoming.Enqueue(frame);
                Interlocked.Exchange(ref _lastReceiveTimestamp, Stopwatch.GetTimestamp());
            }
        }
        catch (Exception ex)
        {
            Close(_closed ? CloseReason : $"connection lost ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private void WriteLoop()
    {
        try
        {
            foreach (var frame in _outgoing.GetConsumingEnumerable())
            {
                _stream.Write(BitConverter.GetBytes(frame.Length), 0, 4);
                _stream.Write(frame, 0, frame.Length);
                Interlocked.Add(ref _queuedBytes, -frame.Length);
            }

            _stream.Flush();
            _client.Close();
        }
        catch (Exception ex)
        {
            Close(_closed ? CloseReason : $"send failed ({ex.GetType().Name}: {ex.Message})");
        }
    }

    private static string IpOf(EndPoint? endPoint)
    {
        if (endPoint is not IPEndPoint ip)
        {
            return "?";
        }

        return (ip.Address.IsIPv4MappedToIPv6 ? ip.Address.MapToIPv4() : ip.Address).ToString();
    }

    private void ReadExactly(byte[] buffer)
    {
        var offset = 0;
        while (offset < buffer.Length)
        {
            var read = _stream.Read(buffer, offset, buffer.Length - offset);
            if (read <= 0)
            {
                throw new EndOfStreamException("remote closed the connection");
            }

            offset += read;
        }
    }
}
