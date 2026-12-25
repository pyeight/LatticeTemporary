namespace Lattice.Packets.System;

internal enum SystemChannel : byte
{
    Session = 0,

    Acknowledge = 1,

    Heartbeat = 2,

    ChunkSize = 3
}