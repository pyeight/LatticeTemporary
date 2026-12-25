namespace Lattice.Packets;

public readonly struct NetworkChannel : IEquatable<NetworkChannel>
{
    public byte Value { get; }

    public NetworkChannel(byte value) => Value = value;

    public static NetworkChannel Default => new(0);

    public static implicit operator NetworkChannel(byte value) => new(value);

    public bool Equals(NetworkChannel other) => Value == other.Value;

    public override bool Equals(object? obj) => obj is NetworkChannel other && Equals(other);

    public override int GetHashCode() => Value;

    public override string ToString() => $"channel {Value}";

    public static bool operator ==(NetworkChannel left, NetworkChannel right) => left.Equals(right);

    public static bool operator !=(NetworkChannel left, NetworkChannel right) => !left.Equals(right);
}