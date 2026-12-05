using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Services;
using BTCPayServer.Services.Stores;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// Reads and writes the plugin's server-level settings (<see cref="SparkServerSettings"/>) through BTCPay's
/// standard settings store, and lists the server's stores for the site-map form.
/// </summary>
/// <remarks>
/// A thin seam over <see cref="SettingsRepository"/> and <see cref="StoreRepository"/> so the server-settings
/// form on the status page is testable without a database, and so the controller does not depend on those two
/// concrete BTCPay services directly. The settings are read elsewhere (the alert reporter) through the same
/// <see cref="SettingsRepository"/> key, so a save here is seen there on the next read.
/// </remarks>
public interface ISparkServerSettingsService
{
    /// <summary>The stored settings, or a fresh empty instance when none have been saved.</summary>
    Task<SparkServerSettings> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Persists the settings via BTCPay's settings store.</summary>
    Task SaveAsync(SparkServerSettings settings, CancellationToken cancellationToken = default);

    /// <summary>Every store on the server, for the site-map form.</summary>
    Task<IReadOnlyList<SparkStoreRef>> ListStoresAsync(CancellationToken cancellationToken = default);
}

/// <summary>A store's id and display name, for the site-map form.</summary>
public readonly record struct SparkStoreRef(string StoreId, string StoreName);

public sealed class SparkServerSettingsService : ISparkServerSettingsService
{
    private readonly SettingsRepository _settings;
    private readonly StoreRepository _stores;

    public SparkServerSettingsService(SettingsRepository settings, StoreRepository stores)
    {
        _settings = settings;
        _stores = stores;
    }

    public async Task<SparkServerSettings> GetAsync(CancellationToken cancellationToken = default) =>
        await _settings.GetSettingAsync<SparkServerSettings>().ConfigureAwait(false) ?? new SparkServerSettings();

    public Task SaveAsync(SparkServerSettings settings, CancellationToken cancellationToken = default) =>
        _settings.UpdateSetting(settings);

    public async Task<IReadOnlyList<SparkStoreRef>> ListStoresAsync(CancellationToken cancellationToken = default)
    {
        var stores = await _stores.GetStores().ConfigureAwait(false);
        return stores
            .Select(s => new SparkStoreRef(s.Id, string.IsNullOrWhiteSpace(s.StoreName) ? s.Id : s.StoreName))
            .ToList();
    }
}
