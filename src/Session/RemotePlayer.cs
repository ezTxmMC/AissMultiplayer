using AissMultiplayer.Net;
using AissMultiplayer.Players;

namespace AissMultiplayer.Session;

internal sealed class RemotePlayer
{
    public required int Id { get; init; }
    public required string Name { get; set; }
    public NetPeer? Peer { get; init; }
    public RemoteAvatar? Avatar { get; set; }
    public int LastAppliedSeq { get; set; }
    public float PingMs { get; set; }
    public bool Joined { get; set; }
}
