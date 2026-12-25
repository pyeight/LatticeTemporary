namespace Lattice.Packets.System;

internal enum SystemPacketType : byte
{
    None = 0,

    Connect = 1,

    ConnectApprove = 2,

    ConnectDeny = 3,

    KeyExchange = 4,

    KeyExchangeAck = 5,

    Disconnect = 6,

    Kick = 7,

    ServerClose = 8,

    Heartbeat = 9,

    HeartbeatAck = 10,

    Probe = 11,

    ProbeReply = 12,

    ClientJoined = 13,

    ClientLeft = 14,

    Acknowledge = 15,

    ConnectChallenge = 16,

    ChunkTest = 17,

    ChunkTestAck = 18,

    ChunkAcknowledge = 19
}