using System.Diagnostics;

namespace Sts2Sim;

/// <summary>Cheap named time accumulators for finding where simulation time goes.</summary>
public static class SimProfile
{
    static readonly Dictionary<string, (long ticks, long count)> Acc = new();

    public static void Add(string name, long ticks)
    {
        Acc.TryGetValue(name, out var v);
        Acc[name] = (v.ticks + ticks, v.count + 1);
    }

    static readonly Dictionary<string, (long total, long n)> Counts = new();
    public static void AddCount(string name, long v)
    {
        Counts.TryGetValue(name, out var c);
        Counts[name] = (c.total + v, c.n + 1);
    }

    public static long Now => Stopwatch.GetTimestamp();
    public static void Since(string name, ref long t0) { long t = Stopwatch.GetTimestamp(); Add(name, t - t0); t0 = t; }

    public static void Reset() { Acc.Clear(); Counts.Clear(); }

    public static string Report()
    {
        double total = Acc.Where(kv => !kv.Key.StartsWith("step.")).Sum(kv => kv.Value.ticks);
        return string.Join("\n", Acc.OrderByDescending(kv => kv.Value.ticks).Select(kv =>
        {
            double ms = kv.Value.ticks * 1000.0 / Stopwatch.Frequency;
            return $"  {kv.Key,-28} {ms,10:F0} ms  {kv.Value.count,8} calls  {ms * 1000 / kv.Value.count,9:F1} µs/call";
        })) + "\n" + string.Join("\n", Counts.OrderBy(kv => kv.Key).Select(kv => $"  {kv.Key,-28} total {kv.Value.total,10}  avg {(double)kv.Value.total / kv.Value.n,8:F1}"));
    }
}
