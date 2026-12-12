using System.Collections.Concurrent;
using System.Diagnostics;
using HdrHistogram;

namespace Instagram.LoadGenerator;

/// <summary>One unit of offered load. Returns the HTTP status (or a negative code for client-side failures).</summary>
public delegate Task<int> Operation(CancellationToken ct);

public interface IScenario
{
    string Name { get; }
    /// <summary>Picks the next operation (called on the scheduler thread; must be cheap).</summary>
    (string Op, Operation Run) Next(Random rng);
}

public sealed record Phase(double Rate, TimeSpan Duration, string Label = "steady");

public sealed record Percentiles(double P50, double P90, double P95, double P99, double P999, double Max, double Mean, long Count)
{
    public static Percentiles From(HistogramBase h) => h.TotalCount == 0 ? new(0, 0, 0, 0, 0, 0, 0, 0) : new(
        Ms(h.GetValueAtPercentile(50)), Ms(h.GetValueAtPercentile(90)), Ms(h.GetValueAtPercentile(95)), Ms(h.GetValueAtPercentile(99)),
        Ms(h.GetValueAtPercentile(99.9)), Ms(h.GetMaxValue()), h.GetMean() / 1000.0, h.TotalCount);
    private static double Ms(long us) => Math.Round(us / 1000.0, 2);
}

public sealed record WindowStat(double T, string Phase, double TargetRate, long Ok, long Errors, double P50, double P99);

public sealed record RunResult(
    string Scenario, string Label, IReadOnlyList<Phase> Phases, double DurationSeconds,
    long Offered, long Completed, long Ok, long Errors, long DroppedByGenerator, double TargetRps, double AchievedRps, double OkRps, double ErrorRate,
    Percentiles Latency, Percentiles ServiceTime, IReadOnlyDictionary<string, long> StatusCodes,
    IReadOnlyDictionary<string, Percentiles> PerOperation, IReadOnlyList<WindowStat> Timeline, Dictionary<string, object> Extra);

/// <summary>
/// Open-model (constant arrival rate) load runner. Arrivals are scheduled on a fixed timetable that does
/// not wait for responses, so a slow system cannot slow the offered load down ("coordinated omission").
/// Latency is measured from the INTENDED start time (includes any queueing inside the generator);
/// service time is measured from the actual send. If in-flight requests exceed the cap the arrival is
/// counted as dropped-by-generator and reported, never silently skipped.
/// </summary>
public sealed class OpenModelRunner(IScenario scenario, int maxInFlight = 20_000, double windowSeconds = 1)
{
    public Dictionary<string, object> Extra { get; } = [];

    public async Task<RunResult> RunAsync(IReadOnlyList<Phase> phases, string label, CancellationToken ct)
    {
        var latency = new LongConcurrentHistogram(1, 120_000_000, 3);
        var service = new LongConcurrentHistogram(1, 120_000_000, 3);
        var perOp = new ConcurrentDictionary<string, LongConcurrentHistogram>();
        var codes = new ConcurrentDictionary<string, long>();
        var total = phases.Sum(p => p.Duration.TotalSeconds);
        var windows = (int)Math.Ceiling(total / windowSeconds) + 1;
        var wOk = new long[windows]; var wErr = new long[windows];
        var wHist = Enumerable.Range(0, windows).Select(_ => new LongConcurrentHistogram(1, 120_000_000, 2)).ToArray();
        var wPhase = new string[windows]; var wRate = new double[windows];
        long offered = 0, ok = 0, err = 0, dropped = 0, inFlight = 0;
        var rng = new Random(7);
        var tasks = new ConcurrentDictionary<long, Task>();
        var clock = Stopwatch.StartNew();
        double phaseStart = 0;

        foreach (var phase in phases)
        {
            var interval = 1.0 / phase.Rate;
            var n = (long)(phase.Rate * phase.Duration.TotalSeconds);
            for (long i = 0; i < n && !ct.IsCancellationRequested; i++)
            {
                var intended = phaseStart + i * interval;
                var wait = intended - clock.Elapsed.TotalSeconds;
                if (wait > 0.002) await Task.Delay(TimeSpan.FromSeconds(wait - 0.001), ct).ConfigureAwait(false);
                else if (wait > 0) Thread.SpinWait(50);
                offered++;
                var w = Math.Min(windows - 1, (int)(intended / windowSeconds));
                wPhase[w] = phase.Label; wRate[w] = phase.Rate;
                if (Interlocked.Read(ref inFlight) >= maxInFlight) { dropped++; Interlocked.Increment(ref wErr[w]); codes.AddOrUpdate("dropped_by_generator", 1, (_, c) => c + 1); continue; }
                var (opName, op) = scenario.Next(rng);
                Interlocked.Increment(ref inFlight);
                var id = offered;
                var intendedTicks = intended;
                tasks[id] = Task.Run(async () =>
                {
                    var sent = clock.Elapsed.TotalSeconds;
                    int status;
                    try { status = await op(ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { status = -2; }
                    catch (TaskCanceledException) { status = -1; }       // client timeout
                    catch (HttpRequestException e) { status = e.StatusCode is { } sc ? (int)sc : -3; }
                    catch (Exception) { status = -4; }
                    var done = clock.Elapsed.TotalSeconds;
                    var lat = (long)Math.Max(1, (done - intendedTicks) * 1_000_000);
                    var svc = (long)Math.Max(1, (done - sent) * 1_000_000);
                    var good = status is >= 200 and < 400;
                    if (good)
                    {
                        latency.RecordValue(Math.Min(lat, 120_000_000)); service.RecordValue(Math.Min(svc, 120_000_000));
                        perOp.GetOrAdd(opName, _ => new LongConcurrentHistogram(1, 120_000_000, 3)).RecordValue(Math.Min(lat, 120_000_000));
                        wHist[w].RecordValue(Math.Min(lat, 120_000_000));
                        Interlocked.Increment(ref ok); Interlocked.Increment(ref wOk[w]);
                    }
                    else { Interlocked.Increment(ref err); Interlocked.Increment(ref wErr[w]); }
                    codes.AddOrUpdate(StatusName(status), 1, (_, c) => c + 1);
                    Interlocked.Decrement(ref inFlight);
                    tasks.TryRemove(id, out _);
                }, CancellationToken.None);
            }
            phaseStart += phase.Duration.TotalSeconds;
        }
        var scheduleEnd = clock.Elapsed.TotalSeconds;
        // Drain: give outstanding requests up to 30 s; anything still running counts as an error (timeout).
        var drain = Task.WhenAll(tasks.Values.ToArray());
        await Task.WhenAny(drain, Task.Delay(TimeSpan.FromSeconds(30), CancellationToken.None));
        var stuck = Interlocked.Read(ref inFlight);
        if (stuck > 0) { err += stuck; codes.AddOrUpdate("stuck_after_drain", stuck, (_, c) => c + stuck); }

        var dur = Math.Max(scheduleEnd, 0.001);
        var completed = ok + err - stuck;
        var target = phases.Sum(p => p.Rate * p.Duration.TotalSeconds) / Math.Max(total, 0.001);
        var timeline = Enumerable.Range(0, windows).Where(i => wPhase[i] is not null).Select(i =>
        {
            var p = Percentiles.From(wHist[i]);
            return new WindowStat(i * windowSeconds, wPhase[i], wRate[i], wOk[i], wErr[i], p.P50, p.P99);
        }).ToList();
        return new RunResult(scenario.Name, label, phases, Math.Round(dur, 2), offered, completed, ok, err + dropped, dropped,
            Math.Round(target, 1), Math.Round(completed / dur, 1), Math.Round(ok / dur, 1), offered == 0 ? 0 : Math.Round((double)(err + dropped) / offered, 5),
            Percentiles.From(latency), Percentiles.From(service), new SortedDictionary<string, long>(codes),
            perOp.ToDictionary(kv => kv.Key, kv => Percentiles.From(kv.Value)), timeline, new Dictionary<string, object>(Extra));
    }

    private static string StatusName(int s) => s switch { -1 => "client_timeout", -2 => "cancelled", -3 => "connection_error", -4 => "client_exception", _ => s.ToString() };
}
