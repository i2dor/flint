using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Services;
using Newtonsoft.Json;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>Which rule decided the credit of a payment that settled after its quote's life.</summary>
public static class StablecoinLateQuoteRule
{
    /// <summary>The invoice was still open and at least 99% of the estimated sats arrived: credited as asked.</summary>
    public const string Middle = "middle";

    /// <summary>Valued at the live price of a bitcoin (upstream's worth check).</summary>
    public const string Value = "value";

    /// <summary>No live price within its wait: credited in proportion to the sats that arrived.</summary>
    public const string Delivery = "delivery";

    /// <summary>The provider reported the deposit it measured: credited at that.</summary>
    public const string Measured = "measured";

    /// <summary>The provider reported no delivery or no estimate to judge it by: credited as asked, as upstream does.</summary>
    public const string Unreported = "unreported";
}

/// <summary>
/// One payment that settled after its USDC/USDT quote's life, as it was credited: the record that will tell, after
/// a few weeks of them, whether the conversion service delivers the sats it estimated or reprices a late deposit.
/// </summary>
/// <remarks>
/// Prices in USD (the coin, priced at par) per bitcoin. No invoice id, address, transaction or payer detail: the
/// store id is kept to name the store, and only by its label when sent.
/// </remarks>
public sealed class StablecoinLateQuoteEntry
{
    public DateTimeOffset SettledAt { get; set; }
    public string StoreId { get; set; } = "";
    public string Asset { get; set; } = "";

    /// <summary>One of <see cref="StablecoinLateQuoteRule"/>.</summary>
    public string Rule { get; set; } = "";

    /// <summary>Whether the BTCPay invoice was still open when the payment settled.</summary>
    public bool InvoiceOpen { get; set; }

    /// <summary>How long after the quote's life the payment settled.</summary>
    public decimal MinutesAfterQuote { get; set; }

    /// <summary>The sats that arrived over the quote's estimate, in percent. Null when either was not reported.</summary>
    public decimal? DeliveredPercent { get; set; }

    /// <summary>The live price read when the payment was first credited. Null when it could not be read.</summary>
    public decimal? ArrivalUsdPerBtc { get; set; }

    /// <summary>The invoice's own price when it was created (<see cref="StablecoinInvoice.UsdPerBtcAtCreation"/>).</summary>
    public decimal? InvoiceUsdPerBtc { get; set; }

    /// <summary>The price the quote implied: its due over its estimated sats, the provider's fee included.</summary>
    public decimal? QuoteUsdPerBtc { get; set; }

    /// <summary>How bitcoin moved from the invoice's creation to the payment's arrival, in percent; null without both prices.</summary>
    [JsonIgnore]
    public decimal? BtcMovePercent =>
        ArrivalUsdPerBtc is { } arrival && InvoiceUsdPerBtc is > 0m and var created
            ? Math.Round((arrival / created - 1m) * 100m, 2)
            : null;
}

/// <summary>
/// The payments that settled after their quote's life (<see cref="StablecoinLateQuoteEntry"/>), and the last day whose
/// summary the collector took, as the UTC midnight that starts it.
/// </summary>
public interface IStablecoinLateQuoteLog
{
    Task AppendAsync(StablecoinLateQuoteEntry entry, CancellationToken cancellationToken = default);

    /// <summary>The entries that settled in [<paramref name="from"/>, <paramref name="to"/>), oldest first.</summary>
    Task<IReadOnlyList<StablecoinLateQuoteEntry>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default);

    Task<DateTimeOffset?> GetLastSummaryDayAsync(CancellationToken cancellationToken = default);

    Task SetLastSummaryDayAsync(DateTimeOffset day, CancellationToken cancellationToken = default);
}

/// <summary>The one row <see cref="BTCPayStablecoinLateQuoteLog"/> keeps in BTCPay's settings table.</summary>
public sealed class StablecoinLateQuoteLogData
{
    public List<StablecoinLateQuoteEntry> Entries { get; set; } = [];
    public DateTimeOffset? LastSummaryDay { get; set; }
}

/// <summary>
/// <see cref="IStablecoinLateQuoteLog"/> as one row of BTCPay's settings table, under its own name: no migration, and
/// nothing an older build of the plugin reads. Keeps <see cref="Retention"/> of entries, at most <see cref="MaxEntries"/>.
/// </summary>
/// <remarks>
/// Late payments are a handful a month, so the whole row is read and written each time; one lock in the process
/// keeps two credits finishing together from losing an entry.
/// </remarks>
public sealed class BTCPayStablecoinLateQuoteLog : IStablecoinLateQuoteLog
{
    internal const string SettingName = "BTCPayServer.Plugins.Flint.StablecoinLateQuoteLog";
    internal static readonly TimeSpan Retention = TimeSpan.FromDays(120);
    internal const int MaxEntries = 2000;

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private readonly Func<SettingsRepository> _settings;
    private readonly TimeProvider _time;

    public BTCPayStablecoinLateQuoteLog(Func<SettingsRepository> settings, TimeProvider time)
    {
        _settings = settings;
        _time = time;
    }

    public async Task AppendAsync(StablecoinLateQuoteEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = await ReadAsync().ConfigureAwait(false);
            var keepFrom = _time.GetUtcNow() - Retention;
            data.Entries = data.Entries.Where(e => e.SettledAt >= keepFrom).Append(entry)
                .OrderBy(e => e.SettledAt).TakeLast(MaxEntries).ToList();
            await _settings().UpdateSetting(data, SettingName).ConfigureAwait(false);
        }
        finally
        {
            Lock.Release();
        }
    }

    public async Task<IReadOnlyList<StablecoinLateQuoteEntry>> ListAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
        (await ReadAsync().ConfigureAwait(false)).Entries
        .Where(e => e.SettledAt >= from && e.SettledAt < to)
        .OrderBy(e => e.SettledAt)
        .ToList();

    public async Task<DateTimeOffset?> GetLastSummaryDayAsync(CancellationToken cancellationToken = default) =>
        (await ReadAsync().ConfigureAwait(false)).LastSummaryDay;

    public async Task SetLastSummaryDayAsync(DateTimeOffset day, CancellationToken cancellationToken = default)
    {
        await Lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var data = await ReadAsync().ConfigureAwait(false);
            data.LastSummaryDay = day;
            await _settings().UpdateSetting(data, SettingName).ConfigureAwait(false);
        }
        finally
        {
            Lock.Release();
        }
    }

    private async Task<StablecoinLateQuoteLogData> ReadAsync() =>
        await _settings().GetSettingAsync<StablecoinLateQuoteLogData>(SettingName).ConfigureAwait(false)
        ?? new StablecoinLateQuoteLogData();
}
