// Summarize CPU samples from a .nettrace (EventPipe SampleProfiler): top exclusive and inclusive managed frames.
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Etlx;

var path = args[0];
int top = args.Length > 1 ? int.Parse(args[1]) : 40;
string? filter = args.Length > 2 ? args[2] : null;
var etlx = TraceLog.CreateFromEventPipeDataFile(path);
using var log = new TraceLog(etlx);
var excl = new Dictionary<string, int>(); var incl = new Dictionary<string, int>();
var threadSamples = new Dictionary<int, int>();
int total = 0;
foreach (var ev in log.Events)
{
    if (ev.ProviderName != "Microsoft-DotNETCore-SampleProfiler") continue;
    var cs = ev.CallStack();
    if (cs == null) continue;
    threadSamples[ev.ThreadID] = threadSamples.GetValueOrDefault(ev.ThreadID) + 1;
}
int main = threadSamples.MaxBy(kv => kv.Value).Key;
foreach (var ev in log.Events)
{
    if (ev.ProviderName != "Microsoft-DotNETCore-SampleProfiler" || ev.ThreadID != main) continue;
    var cs = ev.CallStack();
    if (cs == null) continue;
    total++;
    var seen = new HashSet<string>();
    bool leaf = true;
    for (var f = cs; f != null; f = f.Caller)
    {
        var name = f.CodeAddress.FullMethodName;
        if (string.IsNullOrEmpty(name)) name = f.CodeAddress.ModuleName + "!?";
        if (leaf) { excl[name] = excl.GetValueOrDefault(name) + 1; leaf = false; }
        if (seen.Add(name)) incl[name] = incl.GetValueOrDefault(name) + 1;
    }
}
Console.WriteLine($"main thread {main}: {total} samples");
Console.WriteLine("--- exclusive ---");
foreach (var (k, v) in excl.OrderByDescending(kv => kv.Value).Take(top)) Console.WriteLine($"{100.0 * v / total,5:F1}% {k[..Math.Min(170, k.Length)]}");
Console.WriteLine("--- inclusive ---");
foreach (var (k, v) in incl.Where(kv => filter == null || kv.Key.Contains(filter)).OrderByDescending(kv => kv.Value).Take(top)) Console.WriteLine($"{100.0 * v / total,5:F1}% {k[..Math.Min(170, k.Length)]}");
