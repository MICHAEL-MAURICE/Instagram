using System.Diagnostics;
using Cassandra;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.EndToEndTests;
using Instagram.Social.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Instagram.ResilienceTests;

/// <summary>
/// S14 on a real 3-node, RF=3 cluster (docker-compose.cassandra-cluster.yml, separate compose project):
/// the application's own repositories run their production consistency levels while nodes are stopped.
/// Opt-in (IG_E2E_CASSANDRA_CLUSTER=1) because the cluster needs ~3 GB RAM and several minutes to bootstrap.
/// </summary>
[Collection("stack")]
public sealed class CassandraClusterScenario(Stack stack)
{
    private const string Project = "ig-cassandra-cluster";
    private string ComposeArgs => $"compose -p {Project} -f {stack.Repo}/docker-compose.cassandra-cluster.yml";

    private sealed class Env : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "s14";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private sealed record Ops(long Ok, long Failed, double P50Ms, double MaxMs, IReadOnlyDictionary<string, int> Errors);

    [SkippableFact(DisplayName = "S14 stop Cassandra nodes in a 3-node RF=3 cluster: LOCAL_QUORUM survives one node, degrades predictably with two")]
    public Task StopCassandraNode() => Scenario.RunAsync(stack, "S14", "Stop a Cassandra node in a supported multi-node environment", async s =>
    {
        Skip.IfNot(Environment.GetEnvironmentVariable("IG_E2E_CASSANDRA_CLUSTER") == "1",
            "opt-in: set IG_E2E_CASSANDRA_CLUSTER=1 (starts a 3-node cluster, ~3 GB RAM, ~5 min bootstrap)");
        var sw = Stopwatch.StartNew();
        try
        {
            await Stack.Docker($"{ComposeArgs} up -d --wait --wait-timeout 900", 1_000_000);
            s.Measure("clusterBootstrapSeconds", Math.Round(sw.Elapsed.TotalSeconds));
            var ips = new List<string>();
            foreach (var n in new[] { "cass1", "cass2", "cass3" }) ips.Add((await Stack.Docker($"inspect -f \"{{{{range .NetworkSettings.Networks}}}}{{{{.IPAddress}}}}{{{{end}}}}\" {Project}-{n}-1")).Trim());
            s.Measure("nodetoolStatus", (await Stack.Docker($"exec {Project}-cass1-1 nodetool status")).Split('\n').Where(l => l.StartsWith("UN") || l.StartsWith("DN")).ToList());

            var cfg = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Cassandra:ContactPoints:0"] = ips[0], ["Cassandra:ContactPoints:1"] = ips[1], ["Cassandra:ContactPoints:2"] = ips[2],
                ["Cassandra:LocalDatacenter"] = "dc1", ["Cassandra:Keyspace"] = "instagram",
                ["Cassandra:Replication"] = "{'class':'NetworkTopologyStrategy','dc1':3}", ["Cassandra:ApplySchema"] = "true", ["Cassandra:ReadTimeoutMs"] = "5000"
            }).Build();
            var services = new ServiceCollection().AddLogging(l => l.SetMinimumLevel(LogLevel.Warning)).AddSingleton<IConfiguration>(cfg).AddSingleton<IHostEnvironment>(new Env());
            services.AddSocialData(cfg);
            await using var sp = services.BuildServiceProvider();
            var users = sp.GetRequiredService<UserRepository>();
            var graph = sp.GetRequiredService<GraphRepository>();
            var feed = sp.GetRequiredService<FeedRepository>();
            var author = Guid.CreateVersion7();
            await users.CreateAsync(author, "s14author", "s14", DateTimeOffset.UtcNow);

            async Task<Ops> RunOps(string phase, int n)
            {
                long ok = 0, failed = 0;
                var lat = new List<double>();
                var errors = new Dictionary<string, int>();
                for (var i = 0; i < n; i++)
                {
                    var t = Stopwatch.StartNew();
                    try
                    {
                        var u = Guid.CreateVersion7();
                        await users.CreateAsync(u, $"s14{phase}{i}{Random.Shared.Next()}", "x", DateTimeOffset.UtcNow);   // LWT (SERIAL + LOCAL_QUORUM)
                        await graph.FollowAsync(u, author, 1);                                                            // logged batch + outbox, LOCAL_QUORUM
                        var following = await graph.GetFollowingAsync(u);                                                 // LOCAL_QUORUM read
                        if (!following.Contains(author)) throw new InvalidOperationException("read-your-write violated");
                        await feed.InsertAsync(u, Buckets.NewTimeUuid(), author, ConsistencyLevel.LocalOne);
                        _ = await feed.ReadAsync(u, null, 10, 1);
                        ok++;
                    }
                    catch (Exception e)
                    {
                        failed++;
                        var k = e.GetType().Name;
                        errors[k] = errors.GetValueOrDefault(k) + 1;
                    }
                    lat.Add(t.Elapsed.TotalMilliseconds);
                }
                lat.Sort();
                return new Ops(ok, failed, Math.Round(lat[lat.Count / 2], 1), Math.Round(lat[^1], 1), errors);
            }

            var all = await RunOps("all", 100);
            s.Measure("threeNodesUp", all);
            Assert.Equal(0, all.Failed);

            await Stack.Docker($"stop {Project}-cass3-1");
            await Task.Delay(5000);
            var one = await RunOps("one", 100);
            s.Measure("oneNodeDown", one);
            Assert.Equal(0, one.Failed);   // QUORUM of RF=3 is 2: every operation must still succeed

            await Stack.Docker($"stop {Project}-cass2-1");
            await Task.Delay(5000);
            var two = await RunOps("two", 30);
            var lowRead = 0;
            for (var i = 0; i < 30; i++) { try { _ = await feed.ReadAsync(author, null, 10, 1); lowRead++; } catch { } }
            s.Measure("twoNodesDown", two); s.Measure("twoNodesDown.localOneFeedReadsOk", lowRead);
            Assert.Equal(30, two.Failed);  // quorum operations must FAIL (unavailable) rather than silently weaken
            Assert.Equal(30, lowRead);     // feed reads (LOCAL_ONE, re-derivable data) stay available

            var rec = Stopwatch.StartNew();
            await Stack.Docker($"start {Project}-cass2-1 {Project}-cass3-1");
            await Stack.Eventually(async () => (await Stack.Docker($"exec {Project}-cass1-1 nodetool status")).Split('\n').Count(l => l.StartsWith("UN")) == 3, TimeSpan.FromMinutes(5), "3 nodes UN");
            s.Measure("secondsUntilAllNodesUpAgain", Math.Round(rec.Elapsed.TotalSeconds));
            await Task.Delay(5000);
            var after = await RunOps("after", 50);
            s.Measure("afterRecovery", after);
            Assert.Equal(0, after.Failed);
            var repair = await Stack.Docker($"exec {Project}-cass3-1 nodetool repair -pr instagram", 600_000);
            s.Measure("repairOnRestartedNode", repair.Contains("exit") ? repair : "completed");
            s.Note("Writes made while cass3 was down are delivered by hinted handoff (not separately measured); the repair above makes the restarted replica consistent.");
        }
        finally
        {
            try { await Stack.Docker($"{ComposeArgs} down -v", 300_000); } catch { }
        }
    });
}
