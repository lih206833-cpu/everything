using FastSearch.Core.Abstractions;
using FastSearch.Core.Models;
using FastSearch.Infrastructure.ChangeTracking;
using FastSearch.Infrastructure.Config;
using FastSearch.Infrastructure.Orchestration;
using FastSearch.Infrastructure.Scanning;
using FastSearch.Infrastructure.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace FastSearch.Infrastructure;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddFastSearchInfrastructure(this IServiceCollection services)
    {
        services.AddSingleton<AppDataPaths>();
        services.AddSingleton(new IndexPipelineOptions());
        services.AddSingleton<IRootPathProvider, DriveRootPathProvider>();
        services.AddSingleton<IFileEnumerator, FileSystemFileEnumerator>();
        services.AddSingleton<IChangeFeed, FileWatcherChangeFeed>();
        services.AddSingleton<SqliteIndexStore>();
        services.AddSingleton<IIndexWriter>(sp => sp.GetRequiredService<SqliteIndexStore>());
        services.AddSingleton<ISearchService>(sp => sp.GetRequiredService<SqliteIndexStore>());
        services.AddSingleton<IndexOrchestrator>();
        services.AddSingleton<IIndexOrchestrator>(sp => sp.GetRequiredService<IndexOrchestrator>());
        services.AddSingleton<IIndexMetricsProvider>(sp => sp.GetRequiredService<IndexOrchestrator>());

        return services;
    }
}
