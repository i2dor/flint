using System;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Services;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// When the payment alerts started: payments settled before it were counted once, in the first pass, and are
/// never alerted one by one (<see cref="IStablecoinConversionReporter.ReportUncreditedPaymentsAsync"/>).
/// </summary>
/// <remarks>
/// Kept outside the process so a restart neither counts the backlog again nor mistakes a new payment for an old
/// one. Null until the first pass has been acknowledged by the collector.
/// </remarks>
public interface IStablecoinAlertState
{
    Task<DateTimeOffset?> GetAlertsSinceAsync(CancellationToken cancellationToken = default);

    Task SetAlertsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default);
}

/// <summary>The one row <see cref="BTCPayStablecoinAlertState"/> keeps in BTCPay's settings table.</summary>
public sealed class StablecoinAlertStateData
{
    public DateTimeOffset? AlertsSince { get; set; }
}

/// <summary>
/// <see cref="IStablecoinAlertState"/> as one row of BTCPay's settings table, under its own name: no migration, and
/// nothing an older build of the plugin reads.
/// </summary>
public sealed class BTCPayStablecoinAlertState : IStablecoinAlertState
{
    internal const string SettingName = "BTCPayServer.Plugins.Flint.StablecoinAlertState";

    private readonly Func<SettingsRepository> _settings;

    public BTCPayStablecoinAlertState(Func<SettingsRepository> settings)
    {
        _settings = settings;
    }

    public async Task<DateTimeOffset?> GetAlertsSinceAsync(CancellationToken cancellationToken = default) =>
        (await _settings().GetSettingAsync<StablecoinAlertStateData>(SettingName).ConfigureAwait(false))?.AlertsSince;

    public Task SetAlertsSinceAsync(DateTimeOffset since, CancellationToken cancellationToken = default) =>
        _settings().UpdateSetting(new StablecoinAlertStateData { AlertsSince = since }, SettingName);
}
