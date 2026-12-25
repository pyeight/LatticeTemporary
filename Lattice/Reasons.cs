namespace Lattice;

public enum DisconnectReason : byte
{
    ClientLeft = 0,

    Kicked = 1,

    ServerClosed = 2,

    Timeout = 3,

    Denied = 4,

    ConnectFailed = 5,

    SocketError = 6,

    Shutdown = 7
}

public enum DenyReason : byte
{
    Rejected = 0,

    ServerFull = 1,

    WrongApplication = 2,

    WrongVersion = 3,

    HandshakeFailed = 4,

    AlreadyConnected = 5,

    NotAccepting = 6,

    WrongGame = 7,

    WrongMod = 8
}