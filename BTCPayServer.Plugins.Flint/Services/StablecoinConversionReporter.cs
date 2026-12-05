using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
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
    private readonly TimeProvider _time;
    private readonly ILogger<StablecoinConversionReporter> _logger;

    public StablecoinConversionReporter(
        Func<CancellationToken, Task<SparkServerSettings?>> settings,
        IHttpClientFactory httpClientFactory,
        IStablecoinInvoiceGateway invoices,
        IStablecoinQuoteStore quotes,
        TimeProvider time,
        ILogger<StablecoinConversionReporter> logger)
    {
        _settings = settings;
        _httpClientFactory = httpClientFactory;
        _invoices = invoices;
        _quotes = quotes;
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
            catch (Exception ex) when (ex is not OperationCanceledException)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Store {StoreId}: Flint test alert to the collector failed", storeId);
            return false;
        }
    }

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
        catch (Exception ex) when (ex is not OperationCanceledException)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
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
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the Flint server settings for alerting");
            return null;
        }

        return string.IsNullOrWhiteSpace(settings?.SecurityCollectorUrl) || string.IsNullOrWhiteSpace(settings?.SecurityEventSecret)
            ? null
            : settings;
    }

    /// <summary>The WordPress site this store maps to, carried in the alert body so one Flint secret covers every store.</summary>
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
