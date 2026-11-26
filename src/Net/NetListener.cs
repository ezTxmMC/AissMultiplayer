using System;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace AissMultiplayer.Net;

/// <summary>Accepts TCP connections on a background thread and hands them to the main thread.</summary>
internal sealed class NetListener : IDisposable
{
    private readonly TcpListener _listener;
    private readonly ConcurrentQueue<TcpClient> _accepted = new();
    private readonly Thread _thread;
    private volatile bool _stopped;

    public int Port { get; }

    public NetListener(int port)
    {
        Port = port;
        _listener = Listen(port);
        _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "aiss-mp-accept" };
        _thread.Start();
    }

    /// <summary>Dual-stack when the system allows it; IPv4 only when IPv6 is disabled or refused (e.g. under Wine).</summary>
    private static TcpListener Listen(int port)
    {
        try
        {
            var dual = new TcpListener(IPAddress.IPv6Any, port);
            dual.Server.DualMode = true;
            dual.Start();
            return dual;
        }
        catch (Exception ex) when (ex is SocketException or NotSupportedException)
        {
            Plugin.Log.LogWarning($"IPv6 listener unavailable ({ex.Message}); listening on IPv4 only");
            var v4 = new TcpListener(IPAddress.Any, port);
            v4.Start();
            return v4;
        }
    }

    public bool TryAccept(out TcpClient client) => _accepted.TryDequeue(out client!);

    public void Dispose()
    {
        _stopped = true;
        _listener.Stop();
        while (_accepted.TryDequeue(out var pending))
        {
            pending.Close();
        }
    }

    private void AcceptLoop()
    {
        while (!_stopped)
        {
            try
            {
                _accepted.Enqueue(_listener.AcceptTcpClient());
            }
            catch (Exception) when (_stopped)
            {
                return;
            }
            catch (SocketException ex)
            {
                Plugin.Log.LogWarning($"accept failed: {ex.Message}");
            }
        }
    }
}
