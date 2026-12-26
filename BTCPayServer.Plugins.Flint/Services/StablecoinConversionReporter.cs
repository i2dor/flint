using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Payments;
using BTCPayServer.Plugins.Flint.Data;
using BTCPayServer.Plugins.Flint.Sdk;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// Observes a cross-chain conversion's terminal states on the receive-settlement path and, once per status
/// transition, surfaces them: a signed event to the incarca-service collector (relayed to Telegram) and a line in
/// the invoice's own history. It never throws and never blocks settlement - every outward call is wrapped, and a
/// collector that is down or unconfigured only costs the Telegram copy, not the invoice-log record and not the credit.
/// </summary>
public interface IStablecoinConversionReporter
{
    /// <summary>
    /// Records and reports a conversion's status if it is a terminal non-delivery state and has not been alerted on
    /// this transition yet. Safe to call on every polling pass: the persisted last-alerted status makes it fire once.
    /// </summary>
    Task ObserveAsync(string storeId, StablecoinQuote quote, SparkConversionState conversion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a signed <c>stablecoin_test</c> info event so an operator can confirm the collector secret and Telegram
    /// without a failed conversion. False when alerting is not configured or the send failed.
    /// </summary>
    Task<bool> SendTestAlertAsync(string storeId, CancellationToken cancellationToken = default);

    /// <summary>
    /// One pass of the payment alerts. A payment credited below its ask because it was valued rather than measured
    /// is sent once as critical. A payment still on no invoice <see cref="StablecoinPaymentService.UncreditedNoticeAfter"/>
    /// after it settled is sent once as critical, and closed once: when it is credited, when a person settles or
    /// removes its invoice, or when the retry gives up after its horizon. Returns how many messages the collector took.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The first pass after alerting is set up sends one message counting the payments already waiting, and alerts
    /// none of them one by one; the moment it was acknowledged is kept (<see cref="IStablecoinAlertState"/>), so a
    /// restart does not count them again.
    /// </para>
    /// <para>
    /// Run by <see cref="StablecoinUncreditedAlertTask"/>, its own periodic task, and never from the credit path. At
    /// most <see cref="StablecoinConversionReporter.MaxAlertsPerPass"/> messages a pass, and the first failed send
    /// ends it, so a collector that is down costs one timeout a pass; what was not sent goes on a later pass. What
    /// was sent is recorded in the quote table, so a restart sends nothing twice. Never throws unless
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </para>
    /// </remarks>
    Task<int> ReportUncreditedPaymentsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Once per UTC day, the previous day's payments that settled after their quote's life
    /// (<see cref="IStablecoinLateQuoteLog"/>) as one info event: how many, how many each rule credited, and per payment
    /// the sats delivered against the estimate and how bitcoin moved since the invoice was created. Nothing is sent
    /// for a day without one. The day is recorded only once the collector took it, so a collector that is down gets
    /// it on a later pass. Returns whether a summary was sent. Never throws unless
    /// <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    Task<bool> ReportLateQuoteDailyAsync(CancellationToken cancellationToken = default);
}

/// <summary>The real reporter, over the incarca-service collector and BTCPay's invoice log.</summary>
public sealed class StablecoinConversionReporter : IStablecoinConversionReporter
{
    /// <summary>The named <see cref="HttpClient"/> configured with the collector's short timeout.</summary>
    public const string HttpClientName = "FlintCollector";

    private readonly Func<CancellationToken, Task<SparkServerSettings?>> _settings;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IStablecoinInvoiceGateway _invoices;
    private readonly IStablecoinQuoteStore _quotes;
    private readonly IStablecoinAlertState _alertState;
    private readonly IStablecoinLateQuoteLog? _lateQuotes;
    private readonly TimeProvider _time;
    private readonly ILogger<StablecoinConversionReporter> _logger;

    public StablecoinConversionReporter(
        Func<CancellationToken, Task<SparkServerSettings?>> settings,
        IHttpClientFactory httpClientFactory,
        IStablecoinInvoiceGateway invoices,
        IStablecoinQuoteStore quotes,
        IStablecoinAlertState alertState,
        TimeProvider time,
        ILogger<StablecoinConversionReporter> logger,
        IStablecoinLateQuoteLog? lateQuotes = null)
    {
        _lateQuotes = lateQuotes;
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _invoices = invoices;
        _quotes = quotes;
        _alertState = alertState;
        _time = time;
        _logger = logger;
    }

    public async Task ObserveAsync(string storeId, StablecoinQuote quote, SparkConversionState conversion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(quote);
        ArgumentNullException.ThrowIfNull(conversion);
        if (!StablecoinConversionAlert.IsAlertable(conversion.Status))
            return;

        var status = conversion.Status.ToString();
        var refundTx = conversion.Status is SparkConversionStatus.Refunded ? conversion.RefundTxHash : null;

        var detail = StablecoinConversionAlert.Detail(
            conversion.Status,
            conversion.ProviderQuoteId ?? quote.ProviderQuoteId ?? quote.Id,
            quote.InvoiceId,
            quote.Chain,
            quote.Asset,
            quote.DueAmount.ToString(CultureInfo.InvariantCulture),
            quote.RefundAddress,
            refundTx,
            conversion.ExternalTxHash);

        // Step 1 - record the transition once. The compare-and-set makes exactly one polling pass the transition, so
        // the invoice log and the refund note are each written a single time, even if two passes race.
        if (!string.Equals(quote.LastAlertedStatus, status, StringComparison.Ordinal))
        {
            bool firstObservation;
            try
            {
                firstObservation = await _quotes.TryMarkConversionAlertedAsync(quote.Id, status, refundTx, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogWarning(ex, "Store {StoreId}: could not record conversion status {Status} for quote {QuoteId}", storeId, status, quote.Id);
                firstObservation = false;
            }

            if (firstObservation)
            {
                await SafeLogAsync(quote.InvoiceId, InvoiceLine(status, detail), cancellationToken).ConfigureAwait(false);
                if (conversion.Status is SparkConversionStatus.Refunded)
                    await SafeLogAsync(quote.InvoiceId, StablecoinConversionAlert.RefundNote(refundTx), cancellationToken).ConfigureAwait(false);
            }
        }

        // Step 2 - deliver to the collector, retried on later polls until it acknowledges (2xx). A collector that was
        // down when the status changed keeps its invoice-log record and gets its Telegram copy on a later pass; the
        // collector dedups, so a retry is not a duplicate. LastSentStatus is advanced only on a 2xx.
        if (!string.Equals(quote.LastSentStatus, status, StringComparison.Ordinal))
            await SafeSendAsync(storeId, quote.Id, status, conversion.Status, detail, cancellationToken).ConfigureAwait(false);
    }

    public async Task<bool> SendTestAlertAsync(string storeId, CancellationToken cancellationToken = default)
    {
        var settings = await SafeSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings is null)
            return false;

        var site = SiteFor(settings, storeId);
        var detail = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["note"] = "Flint test alert: the collector secret and Telegram relay are reachable."
        };
        try
        {
            await PostAsync(settings, "stablecoin_test", "info", $"flint:test:{_time.GetUtcNow().ToUnixTimeSeconds()}", site, detail, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Store {StoreId}: Flint test alert to the collector failed", storeId);
            return false;
        }
    }

    /// <summary>The most payments one pass reads per store or per kind; the oldest come first.</summary>
    internal const int AlertPageSize = 100;

    /// <summary>The most messages one pass sends; the rest go on the next pass, a minute later.</summary>
    internal const int MaxAlertsPerPass = 10;

    public async Task<int> ReportUncreditedPaymentsAsync(CancellationToken cancellationToken = default)
    {
        var settings = await SafeSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings is null)
            return 0;

        var now = _time.GetUtcNow();
        var horizon = now - StablecoinPaymentService.CreditRetryHorizon;
        var sent = 0;
        try
        {
            if (await _alertState.GetAlertsSinceAsync(cancellationToken).ConfigureAwait(false) is not { } since)
                return await StartAlertsAsync(settings, now, horizon, cancellationToken).ConfigureAwait(false);

            // Part-paid credits first: an order that will not complete is the most urgent thing here.
            foreach (var quote in await _quotes
                         .ListWithSentStatusPrefixAsync(StablecoinConversionAlert.PartialDuePrefix, AlertPageSize, cancellationToken)
                         .ConfigureAwait(false))
            {
                var bps = quote.LastSentStatus![StablecoinConversionAlert.PartialDuePrefix.Length..];
                if (sent >= MaxAlertsPerPass || !await SendPaymentAlertAsync(settings, quote,
                        StablecoinConversionAlert.TypePartialCredit, "critical", StablecoinConversionAlert.PartialSentPrefix + bps,
                        ("credited_pct", Percent(bps)), now, cancellationToken).ConfigureAwait(false))
                {
                    return sent;
                }
                sent++;
            }

            // Then closings, so an alert that is over does not stay open behind new ones.
            foreach (var quote in await _quotes
                         .ListWithSentStatusPrefixAsync(StablecoinConversionAlert.UncreditedStatus, AlertPageSize, cancellationToken)
                         .ConfigureAwait(false))
            {
                if (await ClosingReasonAsync(quote, horizon, cancellationToken).ConfigureAwait(false) is not { } reason)
                    continue;
                if (sent >= MaxAlertsPerPass || !await SendPaymentAlertAsync(settings, quote,
                        StablecoinConversionAlert.TypeUncreditedClosed, "warning", StablecoinConversionAlert.ClosedPrefix + reason,
                        ("closed", reason), now, cancellationToken).ConfigureAwait(false))
                {
                    return sent;
                }
                sent++;
            }

            foreach (var storeId in await _quotes.ListStoresAwaitingCreditAsync(horizon, cancellationToken).ConfigureAwait(false))
            {
                var uncredited = await _quotes
                    .ListUncreditedAsync(storeId, horizon, AlertPageSize, cancellationToken)
                    .ConfigureAwait(false);
                foreach (var quote in uncredited)
                {
                    if (quote.SettledAt is not { } settledAt
                        || settledAt < since
                        || now - settledAt < StablecoinPaymentService.UncreditedNoticeAfter
                        || StablecoinConversionAlert.IsPaymentAlertStatus(quote.LastSentStatus))
                    {
                        continue;
                    }

                    if (sent >= MaxAlertsPerPass || !await SendPaymentAlertAsync(settings, quote,
                            StablecoinConversionAlert.TypeUncredited, "critical", StablecoinConversionAlert.UncreditedStatus,
                            ("status", "in_wallet_not_on_invoice"), now, cancellationToken).ConfigureAwait(false))
                    {
                        return sent;
                    }
                    sent++;
                }
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The USDC/USDT payment alerts could not be read or marked; retrying on the next pass");
        }

        return sent;
    }

    public async Task<bool> ReportLateQuoteDailyAsync(CancellationToken cancellationToken = default)
    {
        if (_lateQuotes is null)
            return false;
        var settings = await SafeSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings is null)
            return false;

        var today = new DateTimeOffset(_time.GetUtcNow().UtcDateTime.Date, TimeSpan.Zero);
        var day = today.AddDays(-1);
        try
        {
            if (await _lateQuotes.GetLastSummaryDayAsync(cancellationToken).ConfigureAwait(false) is { } last && last >= day)
                return false;

            var entries = await _lateQuotes.ListAsync(day, today, cancellationToken).ConfigureAwait(false);
            if (entries.Count > 0)
            {
                static string Pct(decimal? v, string format) => v?.ToString(format, CultureInfo.InvariantCulture) ?? "n/a";
                var detail = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["day"] = day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    ["late"] = entries.Count.ToString(CultureInfo.InvariantCulture),
                    ["middle"] = entries.Count(e => e.Rule == StablecoinLateQuoteRule.Middle).ToString(CultureInfo.InvariantCulture),
                    ["value"] = entries.Count(e => e.Rule == StablecoinLateQuoteRule.Value).ToString(CultureInfo.InvariantCulture),
                    ["delivery"] = entries.Count(e => e.Rule == StablecoinLateQuoteRule.Delivery).ToString(CultureInfo.InvariantCulture),
                    ["measured"] = entries.Count(e => e.Rule == StablecoinLateQuoteRule.Measured).ToString(CultureInfo.InvariantCulture),
                    ["unreported"] = entries.Count(e => e.Rule == StablecoinLateQuoteRule.Unreported).ToString(CultureInfo.InvariantCulture),
                    ["after_invoice_expiry"] = entries.Count(e => !e.InvoiceOpen).ToString(CultureInfo.InvariantCulture),
                    // One value per payment, in the order they settled, so the pairs line up.
                    ["btc_move_pct"] = string.Join(",", entries.Select(e => Pct(e.BtcMovePercent, "+0.00;-0.00;0.00"))),
                    ["delivered_pct"] = string.Join(",", entries.Select(e => Pct(e.DeliveredPercent, "0.00"))),
                    ["rules"] = string.Join(",", entries.Select(e => e.Rule)),
                    ["by_store"] = string.Join(",", entries.GroupBy(e => StoreLabel(settings, e.StoreId))
                        .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => $"{g.Key}:{g.Count()}"))
                };
                await PostAsync(settings, StablecoinConversionAlert.TypeLateQuoteDaily, "info",
                    $"{StablecoinConversionAlert.SourceSite}:late-quote-daily:{detail["day"]}",
                    StablecoinConversionAlert.SourceSite, detail, cancellationToken).ConfigureAwait(false);
            }

            await _lateQuotes.SetLastSummaryDayAsync(day, cancellationToken).ConfigureAwait(false);
            return entries.Count > 0;
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The daily summary of late USDC/USDT payments was not sent; retrying on the next pass");
            return false;
        }
    }

    /// <summary>
    /// The first pass: counts what is already waiting, sends that count once, and records the moment, so none of
    /// those payments raises its own alert. Nothing is recorded unless the collector took the message.
    /// </summary>
    private async Task<int> StartAlertsAsync(
        SparkServerSettings settings,
        DateTimeOffset now,
        DateTimeOffset horizon,
        CancellationToken cancellationToken)
    {
        var bySite = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var storeId in await _quotes.ListStoresAwaitingCreditAsync(horizon, cancellationToken).ConfigureAwait(false))
        {
            var waiting = (await _quotes
                    .ListUncreditedAsync(storeId, horizon, AlertPageSize, cancellationToken)
                    .ConfigureAwait(false))
                .Count(q => q.SettledAt < now);
            if (waiting > 0)
                bySite[StoreLabel(settings, storeId)] = bySite.GetValueOrDefault(StoreLabel(settings, storeId)) + waiting;
        }

        var detail = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["waiting"] = bySite.Values.Sum().ToString(CultureInfo.InvariantCulture),
            ["by_store"] = bySite.Count == 0 ? "none" : string.Join(",", bySite.Select(kv => $"{kv.Key}:{kv.Value}")),
            ["note"] = "payments on no invoice before alerts started, counted once, not alerted one by one"
        };
        try
        {
            await PostAsync(settings, StablecoinConversionAlert.TypeAlertsStarted, "warning",
                $"{StablecoinConversionAlert.SourceSite}:alerts-started:{now.ToUnixTimeSeconds()}",
                StablecoinConversionAlert.SourceSite, detail, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "The collector did not take the start of the USDC/USDT payment alerts; retrying on the next pass");
            return 0;
        }

        await _alertState.SetAlertsSinceAsync(now, cancellationToken).ConfigureAwait(false);
        return 1;
    }

    /// <summary>
    /// Why an open uncredited alert is over, or null while it is not: credited; the invoice settled or removed by a
    /// person; or the retry gave up, the payment still in the wallet and on no invoice.
    /// </summary>
    private async Task<string?> ClosingReasonAsync(StablecoinQuote quote, DateTimeOffset horizon, CancellationToken cancellationToken)
    {
        if (quote.CreditedAt is not null)
            return "credited";
        if (quote.SettledAt is { } settledAt && settledAt < horizon)
            return "retry_stopped";

        StablecoinInvoice? invoice;
        try
        {
            invoice = await _invoices
                .GetInvoiceAsync(quote.InvoiceId, PaymentMethodId.Parse(quote.PaymentMethodId), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Store {StoreId}: could not read an alerted invoice's state; checking again on the next pass", quote.StoreId);
            return null;
        }

        return invoice is null ? "invoice_removed" : invoice.Settled ? "invoice_settled" : null;
    }

    /// <summary>
    /// Sends one payment alert, then records <paramref name="sentStatus"/>. False when the collector did not take it.
    /// </summary>
    /// <remarks>
    /// The body names the store (as its site), the amount asked, how long ago the payment arrived and the invoice id
    /// cut to <see cref="StablecoinConversionAlert.ShortRef"/>, in the first six detail fields, which are what the
    /// collector shows: no address, whole id or payer detail. Recorded only after a 2xx, so an alert is never lost;
    /// a crash between the two is the one way it is sent twice.
    /// </remarks>
    private async Task<bool> SendPaymentAlertAsync(
        SparkServerSettings settings,
        StablecoinQuote quote,
        string type,
        string severity,
        string sentStatus,
        (string Key, string Value) what,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var site = StoreLabel(settings, quote.StoreId);
        var detail = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["store"] = site,
            [what.Key] = what.Value,
            ["amount"] = $"{quote.DueAmount.ToString(CultureInfo.InvariantCulture)} {quote.Asset}",
            ["age_min"] = ((long)Math.Max(0, (now - (quote.SettledAt ?? now)).TotalMinutes)).ToString(CultureInfo.InvariantCulture),
            ["ref"] = StablecoinConversionAlert.ShortRef(quote.InvoiceId)
        };

        try
        {
            await PostAsync(settings, type, severity, StablecoinConversionAlert.PaymentAlertDedup(quote.Id, sentStatus), site, detail, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Store {StoreId}: the collector did not take a USDC/USDT payment alert ({Type}); retrying on the next pass",
                quote.StoreId, type);
            return false;
        }

        await _quotes.MarkConversionSentAsync(quote.Id, sentStatus, cancellationToken).ConfigureAwait(false);
        return true;
    }

    /// <summary>Basis points as a percentage with two decimals, the way the alert shows a part-paid credit.</summary>
    private static string Percent(string bps) =>
        int.TryParse(bps, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? (value / 100m).ToString("0.00", CultureInfo.InvariantCulture)
            : "unknown";

    private static string InvoiceLine(string status, IReadOnlyDictionary<string, string> detail)
    {
        var funds = detail.TryGetValue("funds", out var f) ? f : "unknown";
        var line = $"Stablecoin conversion {status}: funds {funds}";
        if (detail.TryGetValue("refund_tx", out var rtx))
            line += $", refund tx {rtx}";
        else if (detail.TryGetValue("external_tx", out var etx))
            line += $", payer tx {etx}";
        return line;
    }

    private async Task SafeLogAsync(string invoiceId, string message, CancellationToken cancellationToken)
    {
        try
        {
            await _invoices.AddInvoiceLogAsync(invoiceId, message, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not write the stablecoin conversion log to invoice {InvoiceId}", invoiceId);
        }
    }

    private async Task SafeSendAsync(string storeId, string quoteId, string status, SparkConversionStatus conversionStatus, IReadOnlyDictionary<string, string> detail, CancellationToken cancellationToken)
    {
        var settings = await SafeSettingsAsync(cancellationToken).ConfigureAwait(false);
        if (settings is null)
        {
            _logger.LogDebug("Store {StoreId}: stablecoin alerting is not configured; the collector send is skipped", storeId);
            return;
        }

        try
        {
            await PostAsync(
                settings,
                StablecoinConversionAlert.TypeFor(conversionStatus),
                StablecoinConversionAlert.SeverityFor(conversionStatus),
                StablecoinConversionAlert.Dedup(quoteId, status),
                SiteFor(settings, storeId),
                detail,
                cancellationToken).ConfigureAwait(false);
            // Only reached after a 2xx (PostAsync throws otherwise): record it sent so later polls stop retrying.
            await _quotes.MarkConversionSentAsync(quoteId, status, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Store {StoreId}: the stablecoin alert to the collector failed (the invoice log has it; retrying on the next poll)", storeId);
        }
    }

    private async Task<SparkServerSettings?> SafeSettingsAsync(CancellationToken cancellationToken)
    {
        SparkServerSettings? settings;
        try
        {
            settings = await _settings(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Could not read the Flint server settings for alerting");
            return null;
        }

        return string.IsNullOrWhiteSpace(settings?.SecurityCollectorUrl) || string.IsNullOrWhiteSpace(settings?.SecurityEventSecret)
            ? null
            : settings;
    }

    /// <summary>The WordPress site this store maps to, carried in the alert body so one Flint secret covers every store.</summary>
    /// <summary>
    /// The store as the payment alerts name it: its site from the site map, or its id cut to
    /// <see cref="StablecoinConversionAlert.ShortRef"/> when the map does not name it, so no whole id is sent.
    /// </summary>
    private static string StoreLabel(SparkServerSettings settings, string storeId) =>
        settings.SecuritySiteMap is { } map && map.TryGetValue(storeId, out var site) && !string.IsNullOrWhiteSpace(site)
            ? site
            : StablecoinConversionAlert.ShortRef(storeId);

    private static string SiteFor(SparkServerSettings settings, string storeId) =>
        settings.SecuritySiteMap is { } map && map.TryGetValue(storeId, out var site) && !string.IsNullOrWhiteSpace(site)
            ? site
            : storeId;

    private async Task PostAsync(SparkServerSettings settings, string type, string severity, string dedup, string site, IReadOnlyDictionary<string, string> detail, CancellationToken cancellationToken)
    {
        var signed = StablecoinConversionAlert.Build(
            settings.SecurityEventSecret!, type, severity, site, dedup, detail, _time.GetUtcNow(), Guid.NewGuid());

        var url = settings.SecurityCollectorUrl!.TrimEnd('/') + StablecoinConversionAlert.CollectorPath;
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(signed.Body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("X-Site", signed.Site);
        request.Headers.TryAddWithoutValidation("X-Timestamp", signed.Timestamp);
        request.Headers.TryAddWithoutValidation("X-Nonce", signed.Nonce);
        request.Headers.TryAddWithoutValidation("X-Signature", signed.Signature);

        var client = _httpClientFactory.CreateClient(HttpClientName);
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
    }
}
