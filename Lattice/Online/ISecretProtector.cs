namespace Lattice.Online;

public interface ISecretProtector
{
    byte[] Protect(byte[] secret);

    byte[]? Unprotect(byte[] wrapped);
}