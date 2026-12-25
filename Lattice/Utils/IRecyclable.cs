namespace Lattice.Utils;

public interface IRecyclable : IDisposable
{
    bool IsRecycled { get; set; }

    void Recycle();
}