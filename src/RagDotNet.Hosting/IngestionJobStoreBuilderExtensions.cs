using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RagDotNet.Configuration;

namespace RagDotNet.Hosting;

/// <summary>Registers a durable job store for background ingestion.</summary>
public static class IngestionJobStoreBuilderExtensions
{
    /// <summary>
    /// Keeps ingestion jobs in <paramref name="factory"/>'s store, so they survive restarts and can be shared by several app instances.
    /// It replaces the in-memory queue that <c>AddIngestionQueue</c> registers, and may be called before or after it; call
    /// <c>AddIngestionQueue</c> too, which adds the worker and the options. Registering your own <see cref="IIngestionJobQueue"/> as
    /// well makes the host fail to start.
    /// </summary>
    /// <param name="builder">The RagDotNet builder.</param>
    /// <param name="factory">Creates the store (one per container).</param>
    /// <returns>The builder.</returns>
    public static IRagBuilder UseIngestionJobStore(this IRagBuilder builder, Func<IServiceProvider, IIngestionJobStore> factory)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(factory);
        var services = builder.Services;

        services.RemoveAll<IIngestionJobStore>();
        services.AddSingleton(factory);

        var defaultQueue = ((Func<IServiceProvider, IIngestionJobQueue>)IngestionQueueBuilderExtensions.CreateInMemoryQueue).Method;
        var durableQueue = ((Func<IServiceProvider, IIngestionJobQueue>)CreateDurableQueue).Method;
        for (var i = services.Count - 1; i >= 0; i--)
        {
            var d = services[i];
            if (d.ServiceType == typeof(IIngestionJobQueue) && (d.ImplementationFactory?.Method == defaultQueue || d.ImplementationFactory?.Method == durableQueue))
                services.RemoveAt(i);
        }

        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IngestionJobRunner>();
        services.AddSingleton<IIngestionJobQueue>(CreateDurableQueue);
        return builder;
    }

    private static IIngestionJobQueue CreateDurableQueue(IServiceProvider sp) => new DurableIngestionJobQueue(
        sp.GetRequiredService<IIngestionJobStore>(),
        sp.GetRequiredService<IngestionJobRunner>(),
        sp.GetRequiredService<IOptions<IngestionQueueOptions>>(),
        sp.GetRequiredService<TimeProvider>(),
        sp.GetService<ILoggerFactory>()?.CreateLogger<DurableIngestionJobQueue>() ?? NullLogger<DurableIngestionJobQueue>.Instance);
}
