using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Lattice.Logging;

namespace Lattice.Transport;

internal static class WireOverhead
{
    internal const int Udp  = 8;
    internal const int IPv4 = 20;
    internal const int IPv6 = 40;

    internal const int LinkLimit = 1500;

    internal static int LargestChunkFor(AddressFamily family)
        => LinkLimit - Udp - (family == AddressFamily.InterNetworkV6 ? IPv6 : IPv4);
}

internal sealed class ChunkSizeFinder
{
    internal const int Safe = 512;

    private const int Granularity = 8;

    private const int MaxAttempts = 3;

    private sealed class Path
    {
        internal int InUse;
        internal int Floor;
        internal int Ceiling;
        internal int Testing;
        internal int Attempts;
        internal DateTime NextAt;
        internal DateTime MeasureAgainAt;
        internal bool Settled;
    }

    private readonly ConcurrentDictionary<IPEndPoint, Path> paths = new();
    private readonly TimeSpan interval;
    private readonly TimeSpan remeasure;
    private readonly int configured;
    private readonly bool enabled;

    internal ChunkSizeFinder(int configuredChunkSize, bool enabled, TimeSpan interval, TimeSpan remeasure)
    {
        configured     = configuredChunkSize;
        this.enabled   = enabled;
        this.interval  = interval;
        this.remeasure = remeasure;
    }

    internal int For(IPEndPoint endPoint)
    {
        if (!enabled) return configured;

        return paths.TryGetValue(endPoint, out var path) ? path.InUse : Math.Min(configured, Safe);
    }

    internal void Begin(IPEndPoint endPoint)
    {
        if (!enabled) return;

        var path = new Path { InUse = Math.Min(configured, Safe) };

        Restart(path, endPoint, DateTime.UtcNow);

        paths[endPoint] = path;
    }

    internal void Forget(IPEndPoint endPoint) => paths.TryRemove(endPoint, out _);

    internal void Clear() => paths.Clear();

    internal void OnAccepted(IPEndPoint endPoint, int size)
    {
        if (!paths.TryGetValue(endPoint, out var path) || size <= path.Floor) return;

        path.Floor = size;

        if (size >= path.Testing)
        {
            path.Testing  = 0;
            path.Attempts = 0;
        }

        if (path.Ceiling - path.Floor < Granularity)
            Settle(path, endPoint);

        path.NextAt = DateTime.UtcNow;
    }

    internal void Tick(DateTime now, Action<IPEndPoint, int> sendTest)
    {
        if (!enabled) return;

        foreach (var (endPoint, path) in paths)
        {
            if (path.Settled)
            {
                if (remeasure > TimeSpan.Zero && now >= path.MeasureAgainAt)
                    Restart(path, endPoint, now);

                continue;
            }

            if (now < path.NextAt) continue;

            if (path.Testing != 0 && path.Attempts >= MaxAttempts)
            {
                path.Ceiling  = path.Testing - 1;
                path.Testing  = 0;
                path.Attempts = 0;
            }

            if (path.Testing == 0)
            {
                if (path.Ceiling - path.Floor < Granularity)
                {
                    Settle(path, endPoint);
                    continue;
                }

                path.Testing  = path.Floor + ((path.Ceiling - path.Floor + 1) / 2);
                path.Attempts = 0;
            }

            path.Attempts++;
            path.NextAt = now + interval;

            sendTest(endPoint, path.Testing);
        }
    }

    private void Restart(Path path, IPEndPoint endPoint, DateTime now)
    {
        var ceiling = Math.Min(configured, WireOverhead.LargestChunkFor(endPoint.AddressFamily));
        var floor   = Math.Min(configured, Safe);

        path.Floor    = floor;
        path.Ceiling  = ceiling;
        path.Attempts = 0;
        path.NextAt   = now + interval;

        path.Testing = ceiling - floor < Granularity ? 0 : ceiling;
        path.Settled = ceiling - floor < Granularity;

        if (path.Settled)
        {
            path.InUse = floor;
            path.MeasureAgainAt = now + remeasure;
        }
    }

    private void Settle(Path path, IPEndPoint endPoint)
    {
        var was = path.InUse;

        path.InUse          = path.Floor;
        path.Testing        = 0;
        path.Attempts       = 0;
        path.Settled        = true;
        path.MeasureAgainAt = DateTime.UtcNow + remeasure;

        if (was != path.InUse)
            Log.Debug($"Path to {endPoint} carries {path.InUse} byte chunks, was {was}.");
    }
}