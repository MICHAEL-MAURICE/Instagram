using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace Instagram.LoadGenerator;

public static class Sys
{
    public static async Task<string> RunAsync(string file, string args, int timeoutMs = 60_000)
    {
        var psi = new ProcessStartInfo(file, args) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } throw new TimeoutException($"{file} {args} timed out"); }
        return (await stdout) + (p.ExitCode != 0 ? $"\n[exit {p.ExitCode}] " + await stderr : "");
    }

    public static async Task<string?> ContainerIpAsync(string container)
    {
        var ip = (await RunAsync("docker", $"inspect -f \"{{{{range .NetworkSettings.Networks}}}}{{{{.IPAddress}}}}{{{{end}}}}\" {container}")).Trim();
        return ip.Length > 0 && !ip.Contains("exit") ? ip : null;
    }

    /// <summary>IPs of every running replica of a compose service (e.g. "fanout-worker").</summary>
    public static async Task<IReadOnlyList<string>> ServiceIpsAsync(string service)
    {
        var names = (await RunAsync("docker", $"ps --filter label=com.docker.compose.service={service} --format {{{{.Names}}}}")).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var ips = new List<string>();
        foreach (var n in names) if (await ContainerIpAsync(n.Trim()) is { } ip) ips.Add(ip);
        return ips;
    }

    /// <summary>Hardware/software description recorded with every result (results without it are not comparable).</summary>
    public static async Task<Dictionary<string, object?>> EnvironmentAsync()
    {
        string? cpu = null;
        try { cpu = File.ReadLines("/proc/cpuinfo").FirstOrDefault(l => l.StartsWith("model name"))?.Split(':', 2)[1].Trim(); } catch { }
        string? mem = null;
        try { mem = File.ReadLines("/proc/meminfo").FirstOrDefault(l => l.StartsWith("MemTotal"))?.Split(':', 2)[1].Trim(); } catch { }
        var git = (await SafeAsync("git", "rev-parse --short HEAD")).Trim();
        var docker = (await SafeAsync("docker", "version --format {{.Server.Version}}")).Trim();
        var images = (await SafeAsync("docker", "compose images --format json")).Trim();
        return new()
        {
            ["timestampUtc"] = DateTimeOffset.UtcNow, ["host"] = "single VM (all services, datastores and the load generator share it)",
            ["logicalCpus"] = Environment.ProcessorCount, ["cpuModel"] = cpu, ["memory"] = mem, ["os"] = RuntimeInformation.OSDescription,
            ["dotnet"] = RuntimeInformation.FrameworkDescription, ["docker"] = docker, ["gitCommit"] = git,
            ["serverGc"] = System.Runtime.GCSettings.IsServerGC, ["composeImages"] = TryParse(images)
        };
    }

    private static object? TryParse(string s) { try { return JsonNode.Parse(s); } catch { return s.Length > 2000 ? s[..2000] : s; } }
    private static async Task<string> SafeAsync(string f, string a) { try { return await RunAsync(f, a, 20_000); } catch (Exception e) { return e.Message; } }
}

/// <summary>Samples `docker stats` while a run is active so saturation (CPU/memory per container) is recorded alongside latency.</summary>
public sealed class DockerStatsSampler : IAsyncDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly Task _loop;
    public List<(double T, Dictionary<string, (double Cpu, string Mem)> Stats)> Samples { get; } = [];

    public DockerStatsSampler(TimeSpan every)
    {
        var sw = Stopwatch.StartNew();
        _loop = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var text = await Sys.RunAsync("docker", "stats --no-stream --format \"{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}\"", 30_000);
                    var d = new Dictionary<string, (double, string)>();
                    foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = line.Split('|');
                        if (parts.Length < 3) continue;
                        double.TryParse(parts[1].TrimEnd('%'), System.Globalization.CultureInfo.InvariantCulture, out var cpu);
                        d[parts[0].Replace("instagram-", "").Replace("-1", "")] = (cpu, parts[2].Split('/')[0].Trim());
                    }
                    lock (Samples) Samples.Add((Math.Round(sw.Elapsed.TotalSeconds, 1), d));
                }
                catch { }
                try { await Task.Delay(every, _cts.Token); } catch { }
            }
        });
    }

    /// <summary>Mean and peak CPU% per container (100% = one core).</summary>
    public object Summary()
    {
        lock (Samples)
        {
            var names = Samples.SelectMany(s => s.Stats.Keys).Distinct();
            return names.Select(n =>
            {
                var cpus = Samples.Where(s => s.Stats.ContainsKey(n)).Select(s => s.Stats[n].Cpu).ToList();
                return new { container = n, meanCpuPct = Math.Round(cpus.Average(), 1), peakCpuPct = Math.Round(cpus.Max(), 1), lastMem = Samples.Last(s => s.Stats.ContainsKey(n)).Stats[n].Mem };
            }).OrderByDescending(x => x.meanCpuPct).ToList();
        }
    }

    public async ValueTask DisposeAsync() { _cts.Cancel(); try { await _loop; } catch { } }
}
