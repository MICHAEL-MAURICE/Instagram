using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Instagram.BuildingBlocks.Messaging;
using Instagram.Contracts;
using NetArchTest.Rules;

namespace Instagram.ArchitectureTests;

public class DependencyRules
{
    private static readonly Assembly Contracts = typeof(IIntegrationEvent).Assembly;
    private static readonly Assembly FeedCore = typeof(Instagram.Feed.Core.FeedMerger).Assembly;
    private static readonly Assembly MediaProcessing = typeof(Instagram.Media.Processing.ImagePipeline).Assembly;

    [Fact]
    public void ContractsHaveNoInfrastructureDependencies()
    {
        var r = Types.InAssembly(Contracts).ShouldNot()
            .HaveDependencyOnAny("Cassandra", "StackExchange.Redis", "RabbitMQ", "Amazon", "Microsoft.EntityFrameworkCore", "Microsoft.AspNetCore", "Instagram.BuildingBlocks")
            .GetResult();
        Assert.True(r.IsSuccessful, Describe(r));
    }

    [Fact]
    public void FeedCoreAlgorithmsArePureDomainLogic()
    {
        var r = Types.InAssembly(FeedCore).ShouldNot()
            .HaveDependencyOnAny("Cassandra", "StackExchange.Redis", "RabbitMQ", "Microsoft.AspNetCore", "Grpc")
            .GetResult();
        Assert.True(r.IsSuccessful, Describe(r));
    }

    [Fact]
    public void MediaProcessingLibraryHasNoTransportOrStorageDependencies()
    {
        var r = Types.InAssembly(MediaProcessing).ShouldNot()
            .HaveDependencyOnAny("RabbitMQ", "Cassandra", "Amazon", "StackExchange.Redis", "Microsoft.AspNetCore")
            .GetResult();
        Assert.True(r.IsSuccessful, Describe(r));
    }

    [Fact]
    public void DeployablesNeverReferenceEachOther()
    {
        // Services communicate through events, gRPC and HTTP only — never by referencing another deployable.
        var root = RepoRoot();
        var deployables = Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)
            .Where(p => XDocument.Load(p).Root!.Attribute("Sdk")?.Value is "Microsoft.NET.Sdk.Web" or "Microsoft.NET.Sdk.Worker")
            .Select(Path.GetFileNameWithoutExtension).ToHashSet();
        Assert.True(deployables.Count >= 9);
        foreach (var proj in Directory.GetFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories))
        {
            var refs = XDocument.Load(proj).Descendants("ProjectReference").Select(e => Path.GetFileNameWithoutExtension(e.Attribute("Include")!.Value.Replace('\\', '/')));
            var bad = refs.Where(deployables.Contains).ToList();
            Assert.True(bad.Count == 0, $"{Path.GetFileName(proj)} references deployable(s) {string.Join(", ", bad)}");
        }
    }

    [Fact]
    public void EventHandlersLiveInDeployablesNotInSharedLibraries()
    {
        var r = Types.InAssembly(typeof(IEventPublisher).Assembly).That().ImplementInterface(typeof(IEventHandler<>)).GetTypes();
        Assert.Empty(r);
    }

    [Fact]
    public void EveryIntegrationEventIsAnImmutableRecordWithTypeAttribute()
    {
        foreach (var t in Contracts.GetTypes().Where(t => typeof(IIntegrationEvent).IsAssignableFrom(t) && !t.IsInterface))
        {
            Assert.NotNull(t.GetCustomAttribute<EventTypeAttribute>());
            Assert.NotNull(t.GetMethod("<Clone>$")); // compiler-generated for records
            Assert.All(t.GetProperties(), p => Assert.True(p.SetMethod is null || p.SetMethod.ReturnParameter.GetRequiredCustomModifiers().Any(m => m.Name == "IsExternalInit"), $"{t.Name}.{p.Name} must be init-only"));
        }
    }

    internal static string RepoRoot()
    {
        var d = new DirectoryInfo(AppContext.BaseDirectory);
        while (d is not null && !File.Exists(Path.Combine(d.FullName, "Instagram.slnx"))) d = d.Parent;
        return d?.FullName ?? throw new InvalidOperationException("repo root not found");
    }

    private static string Describe(TestResult r) => r.IsSuccessful ? "" : "Violations: " + string.Join(", ", r.FailingTypeNames ?? []);
}

public class DataAccessRules
{
    private static IEnumerable<string> SourceFiles() =>
        Directory.GetFiles(Path.Combine(DependencyRules.RepoRoot(), "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"));

    [Fact]
    public void NoCqlUsesAllowFiltering()
    {
        var root = DependencyRules.RepoRoot();
        var offenders = SourceFiles().Append(Path.Combine(root, "infrastructure", "cassandra", "schema.cql"))
            .Where(f => File.ReadAllLines(f).Where(l => !l.TrimStart().StartsWith("--") && !l.TrimStart().StartsWith("//"))
                .Any(l => l.Contains("ALLOW FILTERING", StringComparison.OrdinalIgnoreCase))).ToList();
        Assert.Empty(offenders);
    }

    [Fact]
    public void NoUnboundedCassandraScans()
    {
        // Every SELECT against a Cassandra table must restrict the partition key (WHERE ...).
        var select = new Regex(@"""SELECT [^""]+ FROM (?<t>[a-z_]+)(?<rest>[^""]*)""", RegexOptions.IgnoreCase);
        var offenders = new List<string>();
        foreach (var f in SourceFiles().Where(f => f.Contains("Social.Data") || f.Contains("Cassandra")))
            foreach (Match m in select.Matches(File.ReadAllText(f)))
                if (!m.Groups["rest"].Value.Contains("WHERE", StringComparison.OrdinalIgnoreCase) && !m.Value.Contains("system."))
                    offenders.Add($"{Path.GetFileName(f)}: {m.Value}");
        Assert.True(offenders.Count == 0, string.Join("\n", offenders));
    }

    [Fact]
    public void SchemaTablesAreDocumentedWithTheirQuery()
    {
        var cql = File.ReadAllLines(Path.Combine(DependencyRules.RepoRoot(), "infrastructure", "cassandra", "schema.cql"));
        for (var i = 0; i < cql.Length; i++)
            if (cql[i].StartsWith("CREATE TABLE", StringComparison.OrdinalIgnoreCase))
                Assert.True(i > 0 && cql[..i].Reverse().TakeWhile(l => !l.StartsWith("CREATE") && !l.TrimEnd().EndsWith(';')).Any(l => l.TrimStart().StartsWith("--")),
                    $"table at line {i + 1} lacks a query comment");
    }
}

public class SecretHygieneRules
{
    private static readonly Regex Secretish = new(@"(?i)(password|secret|signingkey|accesskey|secretkey|apikey|token)""\s*:\s*""(?<v>[^""]+)""");

    [Fact]
    public void NoCommittedSecretsInConfiguration()
    {
        var root = DependencyRules.RepoRoot();
        var files = Directory.GetFiles(Path.Combine(root, "src"), "appsettings*.json", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));
        foreach (var f in files)
            foreach (Match m in Secretish.Matches(File.ReadAllText(f)))
                Assert.True(m.Groups["v"].Value is "" or "dev-only-password" || m.Groups["v"].Value.StartsWith("${"), $"{f}: {m.Value}");
    }

    [Fact]
    public void EnvExampleContainsOnlyPlaceholders()
    {
        var lines = File.ReadAllLines(Path.Combine(DependencyRules.RepoRoot(), ".env.example"));
        foreach (var l in lines.Where(l => Regex.IsMatch(l, "(?i)(PASSWORD|SECRET|KEY)=")))
            Assert.EndsWith("=CHANGE_ME", l.Trim());
    }

    [Fact]
    public void DotEnvIsIgnoredByGit() =>
        Assert.Contains(".env", File.ReadAllLines(Path.Combine(DependencyRules.RepoRoot(), ".gitignore")));
}
