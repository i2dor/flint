using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Plugins.Flint;
using BTCPayServer.Plugins.Flint.Services;

namespace BTCPayServer.Plugins.Flint.Tests.Fakes;

/// <summary>In-memory stand-in for <see cref="ISparkServerSettingsService"/>.</summary>
public sealed class FakeServerSettingsService : ISparkServerSettingsService
{
    public SparkServerSettings Settings { get; set; } = new();
    public List<SparkStoreRef> Stores { get; } = new();
    public int Saves { get; private set; }

    public Task<SparkServerSettings> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(Settings);

    public Task SaveAsync(SparkServerSettings settings, CancellationToken cancellationToken = default)
    {
        Settings = settings;
        Saves++;
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SparkStoreRef>> ListStoresAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<SparkStoreRef>>(Stores);
}
