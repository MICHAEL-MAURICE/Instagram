using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Instagram.BuildingBlocks.Storage;

public static class StorageExtensions
{
    public static IServiceCollection AddObjectStorage(this IServiceCollection services, IConfiguration cfg)
    {
        services.Configure<StorageOptions>(cfg.GetSection("Storage"));
        services.AddSingleton<IObjectStorage, S3ObjectStorage>();
        return services;
    }
}
