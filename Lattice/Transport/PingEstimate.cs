namespace Lattice.Transport;

internal sealed class PingEstimate
{
    private const double SmoothingWeight = 0.125;
    private const double DeviationWeight = 0.25;

    private readonly TimeSpan floor;
    private readonly TimeSpan ceiling;
    private readonly object gate = new();

    private double smoothed;
    private double deviation;
    private bool sampled;

    internal PingEstimate(TimeSpan initial, TimeSpan floor, TimeSpan ceiling)
    {
        this.floor   = floor;
        this.ceiling = ceiling;

        Timeout = Clamp(initial);
    }

    internal TimeSpan Timeout { get; private set; }

    internal void Sample(TimeSpan rtt)
    {
        var measured = rtt.TotalMilliseconds;

        if (measured < 0 || double.IsNaN(measured)) return;

        lock (gate)
        {
            if (!sampled)
            {
                smoothed  = measured;
                deviation = measured / 2;
                sampled   = true;
            }
            else
            {
                deviation = ((1 - DeviationWeight) * deviation) + (DeviationWeight * Math.Abs(smoothed - measured));
                smoothed  = ((1 - SmoothingWeight) * smoothed) + (SmoothingWeight * measured);
            }

            Timeout = Clamp(TimeSpan.FromMilliseconds(smoothed + (4 * deviation)));
        }
    }

    private TimeSpan Clamp(TimeSpan value)
    {
        if (value < floor) return floor;
        if (value > ceiling) return ceiling;

        return value;
    }
}