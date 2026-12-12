using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Instagram.BuildingBlocks.Caching;
using Instagram.BuildingBlocks.Cassandra;
using Instagram.BuildingBlocks.Messaging;
using Instagram.BuildingBlocks.Storage;
using Instagram.Social.Data;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.Cassandra;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using Testcontainers.Redis;

namespace Instagram.IntegrationTests;

/// <summary>
/// Real dependencies in containers (no in-memory substitutes). Ryuk is disabled because the
/// reaper image may be unavailable (registry rate limits); fixtures dispose their containers.
/// </summary>
public sealed class Infrastructure : IAsyncLifetime
{
    static Infrastructure() => Environment.SetEnvironmentVariable("TESTCONTAINERS_RYUK_DISABLED", "true");

    public CassandraContainer Cassandra { get; } = new CassandraBuilder().WithImage("cassandra:5.0")
        .WithEnvironment("MAX_HEAP_SIZE", "1G").WithEnvironment("HEAP_NEWSIZE", "200M").WithEnvironment("CASSANDRA_NUM_TOKENS", "4").Build();
    public RedisContainer Redis { get; } = new RedisBuilder().WithImage("redis:7-alpine").Build();
    public RabbitMqContainer Rabbit { get; } = new RabbitMqBuilder().WithImage("rabbitmq:4-management-alpine").WithUsername("test").WithPassword("test-password").Build();
    public PostgreSqlContainer Postgres { get; } = new PostgreSqlBuilder().WithImage("postgres:17-alpine").WithPassword("test-password").Build();
    public IContainer ObjectStore { get; } = new ContainerBuilder().WithImage("rustfs/rustfs:latest")
        .WithEnvironment("RUSTFS_ACCESS_KEY", "testaccess").WithEnvironment("RUSTFS_SECRET_KEY", "testsecret-testsecret")
        .WithPortBinding(9000, true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(9000))
        .Build();

    public ServiceProvider Services { get; private set; } = null!;
    public string ObjectStoreUrl => $"http://{ObjectStore.Hostname}:{ObjectStore.GetMappedPublicPort(9000)}";

    public async Task InitializeAsync()
    {
        await Task.WhenAll(Cassandra.StartAsync(), Redis.StartAsync(), Rabbit.StartAsync(), Postgres.StartAsync(), ObjectStore.StartAsync());
        Services = BuildServices(Redis.GetConnectionString());
        // Applies schema.cql (the same script production uses) on first connect.
        await Services.GetRequiredService<CassandraSessionProvider>().GetSessionAsync();
    }

    public ServiceProvider BuildServices(string redis, Action<Dictionary<string, string?>>? tweak = null)
    {
        var settings = new Dictionary<string, string?>
        {
            // Connect to the container IP on 9042: the driver uses node-advertised addresses, not mapped ports.
            ["Cassandra:ContactPoints:0"] = Cassandra.IpAddress,
            ["Cassandra:Port"] = "9042",
            ["Cassandra:ApplySchema"] = "true",
            ["Cassandra:LocalDatacenter"] = "dc1", // Testcontainers.Cassandra configures dc1
            ["Cassandra:Replication"] = "{'class':'NetworkTopologyStrategy','dc1':1}",
            ["Redis:Configuration"] = redis + ",abortConnect=false,connectTimeout=1000,syncTimeout=1000,asyncTimeout=1000",
            ["RabbitMq:Host"] = Rabbit.Hostname,
            ["RabbitMq:Port"] = Rabbit.GetMappedPublicPort(5672).ToString(),
            ["RabbitMq:Username"] = "test",
            ["RabbitMq:Password"] = "test-password",
            ["RabbitMq:RetryDelays"] = "1,1",
            ["Storage:ServiceUrl"] = ObjectStoreUrl,
            ["Storage:AccessKey"] = "testaccess",
            ["Storage:SecretKey"] = "testsecret-testsecret",
        };
        tweak?.Invoke(settings);
        var cfg = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddSimpleConsole().SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton<IConfiguration>(cfg);
        services.AddSingleton<Microsoft.Extensions.Hosting.IHostEnvironment>(new TestHostEnvironment());
        services.AddSocialData(cfg);
        services.AddTieredCaching(cfg);
        services.AddRabbitMqMessaging(cfg);
        services.AddObjectStorage(cfg);
        return services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await Services.DisposeAsync();
        await Task.WhenAll(Cassandra.DisposeAsync().AsTask(), Redis.DisposeAsync().AsTask(), Rabbit.DisposeAsync().AsTask(),
            Postgres.DisposeAsync().AsTask(), ObjectStore.DisposeAsync().AsTask());
    }
}

public sealed class TestHostEnvironment : Microsoft.Extensions.Hosting.IHostEnvironment
{
    public string EnvironmentName { get; set; } = "Test";
    public string ApplicationName { get; set; } = "integration-tests";
    public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
    public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
}

[CollectionDefinition("infra")]
public sealed class InfraCollection : ICollectionFixture<Infrastructure>;
