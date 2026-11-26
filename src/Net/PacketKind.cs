namespace AissMultiplayer.Net;

internal enum PacketKind : byte
{
    Hello = 1,
    Welcome = 2,
    Reject = 3,
    PlayerJoined = 4,
    PlayerLeft = 5,
    PlayerPose = 6,
    WorldPatch = 7,
    WorldUpdate = 8,
    WorldResync = 9,
    Live = 10,
    Chat = 11,
    Ping = 12,
    Pong = 13,
    NpcFrame = 14,
    InventoryStore = 15,
    WorldHash = 16,
    ResyncRequest = 17,
    TestSignal = 18,
    Command = 19,
    CommandResult = 20,
    PatchRefused = 21,

    /// <summary>Host to guest: a command waits on the host (seq, reason); its result follows later.</summary>
    CommandQueued = 22,

    /// <summary>Host to guests before it closes the session: the reason, shown to the guest.</summary>
    Goodbye = 23,

    /// <summary>Host to one guest: fields of its patch lost a race and kept the host's value (seq, field names).</summary>
    PatchConflict = 24,
}
