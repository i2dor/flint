using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Plugins.Flint.Sdk;

namespace BTCPayServer.Plugins.Flint.Services;

/// <summary>
/// A monitoring event this plugin sends to the incarca-service collector (the same one the WordPress sites'
/// <c>dp_security_event</c> bridge posts to), which relays it to Telegram. Used to surface a stablecoin conversion
/// that failed or needs a refund, so a merchant sees it the same moment the rest of the estate's alerts arrive.
/// </summary>
/// <remarks>
/// <para>
/// <b>Authentication matches the existing collector contract exactly</b> (dp-security-events.php): the body is
/// signed with <c>HMAC-SHA256</c> over the string <c>"{timestamp}.{nonce}.{body}"</c> using a shared secret, and
/// the signature travels in <c>X-Signature</c> beside <c>X-Site</c>, <c>X-Timestamp</c> and <c>X-Nonce</c>. The
/// signature is lowercase hex, as PHP's <c>hash_hmac</c> returns it. The collector re-reads the raw body and
/// recomputes the HMAC, so the bytes signed here must be the bytes sent, verbatim.
/// </para>
/// <para>
/// <b>X-Site is the fixed source tag <c>flint</c></b> — a new secret, separate from each WordPress site's own. The
/// WordPress site a store maps to (btcfactura/ppay/reonline/cartela) travels as the body field <c>site</c>, so one
/// Flint secret covers every store. <see cref="Dedup"/> is <c>flint:{quoteId}:{status}</c> so a condition
/// rediscovered on every polling pass is alerted once per transition.
/// </para>
/// <para>
/// The secret is never logged and appears only in the signature. The plugin reads it and the collector URL from its
/// server settings; nothing is hard-coded.
/// </para>
/// </remarks>
public static class StablecoinConversionAlert
{
    /// <summary>The fixed source tag for the X-Site header: this plugin, not any one WordPress site.</summary>
    public const string SourceSite = "flint";

    /// <summary>The collector path appended to the service base URL, as the WordPress bridge uses.</summary>
    public const string CollectorPath = "/api/v1/security-events";

    private static readonly JsonSerializerOptions BodyJson = new()
    {
        // No indentation and invariant culture so the serialized body is stable and compact; the exact string is
        // what gets signed and sent.
        WriteIndented = false
    };

    /// <summary>A signed request ready to post: the exact body bytes that were signed, and the four headers.</summary>
    public sealed record Signed(string Body, string Site, string Timestamp, string Nonce, string Signature);

    /// <summary><c>flint:{quoteId}:{status}</c>: one alert per quote per status transition.</summary>
    public static string Dedup(string quoteId, string status) =>
        $"{SourceSite}:{quoteId}:{status}";

    /// <summary>
    /// Builds and signs the collector request. Pure: given the same inputs it produces the same body and signature,
    /// which is what the unit test pins against a hand-computed HMAC. <paramref name="nonce"/> and
    /// <paramref name="occurredAt"/> are passed in rather than generated so the result is deterministic.
    /// </summary>
    public static Signed Build(
        string secret,
        string type,
        string severity,
        string site,
        string dedup,
        IReadOnlyDictionary<string, string> detail,
        DateTimeOffset occurredAt,
        Guid nonce)
    {
        // Ordered so the body is deterministic for a given input (the test reads it back); the collector verifies
        // against the raw body regardless of key order, so this is for the test's benefit, not the protocol's.
        var payload = new SortedDictionary<string, object>(StringComparer.Ordinal)
        {
            ["type"] = type,
            ["severity"] = severity,
            ["occurred_at"] = occurredAt.ToUnixTimeSeconds(),
            ["site"] = site,
            ["dedup"] = dedup,
            ["detail"] = detail.ToDictionary(kv => kv.Key, kv => kv.Value)
        };

        var body = JsonSerializer.Serialize(payload, BodyJson);
        var ts = occurredAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var nonceStr = nonce.ToString("D");
        var signature = Sign(secret, ts, nonceStr, body);
        return new Signed(body, SourceSite, ts, nonceStr, signature);
    }

    /// <summary>
    /// <c>HMAC-SHA256("{ts}.{nonce}.{body}", secret)</c> as lowercase hex, matching PHP's
    /// <c>hash_hmac('sha256', ..., $secret)</c>.
    /// </summary>
    public static string Sign(string secret, string timestamp, string nonce, string body)
    {
        var signed = string.Concat(timestamp, ".", nonce, ".", body);
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(signed));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    /// <summary>The collector event type for a conversion that failed or is holding funds that need a refund.</summary>
    public const string TypeFailed = "stablecoin_conversion_failed";

    /// <summary>The collector event type for a conversion the provider has refunded to the payer.</summary>
    public const string TypeRefunded = "stablecoin_conversion_refunded";

    /// <summary>
    /// The collector event type for a USDC/USDT payment that reached the wallet but is on no invoice yet: a payer
    /// who paid for an order nobody delivers until the credit lands or a human records it. Sent as critical.
    /// </summary>
    public const string TypeUncredited = "stablecoin_payment_uncredited";

    /// <summary>
    /// The collector event type closing a <see cref="TypeUncredited"/> alert: the payment was credited, the invoice
    /// was settled or removed by a person, or the retry gave up after its horizon. Sent as warning, which the
    /// collector relays in its next grouped message.
    /// </summary>
    public const string TypeUncreditedClosed = "stablecoin_payment_uncredited_closed";

    /// <summary>
    /// The collector event type for a payment credited below its ask because it was valued (at the live price, or
    /// by its delivery against the estimate) rather than measured: the order does not complete on its own. Sent as
    /// critical.
    /// </summary>
    public const string TypePartialCredit = "stablecoin_payment_credited_partially";

    /// <summary>
    /// The collector event type for the first pass after alerting is set up: the payments already waiting are
    /// counted in one message instead of each raising a critical alert.
    /// </summary>
    public const string TypeAlertsStarted = "stablecoin_payment_alerts_started";

    /// <summary>
    /// The collector event type for the day's payments that settled after their quote's life: how many, which rule
    /// credited them, the sats delivered against the estimate and how bitcoin moved, one value per payment and no
    /// id. Sent as info, which the collector keeps for its daily summary.
    /// </summary>
    public const string TypeLateQuoteDaily = "stablecoin_late_quote_daily";

    /// <summary>The sent status of an open <see cref="TypeUncredited"/> alert. No other status starts with it.</summary>
    public const string UncreditedStatus = "Uncredited";

    /// <summary>The prefix of the sent status once a <see cref="TypeUncreditedClosed"/> was acknowledged, then the reason.</summary>
    public const string ClosedPrefix = "Closed:";

    /// <summary>The prefix of a partial credit whose alert is still due, then the credit in basis points of the ask.</summary>
    public const string PartialDuePrefix = "PartialDue:";

    /// <summary>The prefix once a <see cref="TypePartialCredit"/> was acknowledged, then the credit in basis points.</summary>
    public const string PartialSentPrefix = "PartialSent:";

    /// <summary>
    /// Whether <paramref name="sentStatus"/> belongs to these payment alerts rather than to a conversion alert, so a
    /// payment already alerted, closed or reported as part-paid is not alerted as uncredited again.
    /// </summary>
    public static bool IsPaymentAlertStatus(string? sentStatus) =>
        sentStatus is not null
        && (sentStatus == UncreditedStatus
            || sentStatus.StartsWith(ClosedPrefix, StringComparison.Ordinal)
            || sentStatus.StartsWith(PartialDuePrefix, StringComparison.Ordinal)
            || sentStatus.StartsWith(PartialSentPrefix, StringComparison.Ordinal));

    /// <summary>
    /// An identifier cut to its first and last four characters: enough to find the invoice on the Flint page or in
    /// BTCPay's invoice search, not enough to open its checkout, which a whole invoice id does.
    /// </summary>
    public static string ShortRef(string id) =>
        id.Length <= 8 ? id : $"{id[..4]}...{id[^4..]}";

    /// <summary>
    /// The dedup key for the payment alerts: <c>flint:{fingerprint}:{status}</c>, the quote id replaced by the
    /// first 16 hex digits of its SHA-256, so the collector stores no identifier it could be looked up by.
    /// </summary>
    public static string PaymentAlertDedup(string quoteId, string status) =>
        Dedup(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(quoteId)))[..16].ToLowerInvariant(), status);

    /// <summary>
    /// Whether a conversion status is worth an operator alert. Only the terminal non-delivery states are: a normal
    /// delivery (<see cref="SparkConversionStatus.Completed"/>) and an in-flight one are silent. The caller alerts
    /// once per transition by comparing against the last status it alerted for (see <see cref="Dedup"/>).
    /// </summary>
    public static bool IsAlertable(SparkConversionStatus status) =>
        status is SparkConversionStatus.Failed
            or SparkConversionStatus.RefundNeeded
            or SparkConversionStatus.Refunded;

    /// <summary>The collector event type for <paramref name="status"/>: a refund is a resolution, the rest a failure.</summary>
    public static string TypeFor(SparkConversionStatus status) =>
        status is SparkConversionStatus.Refunded ? TypeRefunded : TypeFailed;

    /// <summary>
    /// The collector severity. A refund is a resolution and follows its own severity (<c>info</c>); a failure or a
    /// hold is a <c>warning</c>, which the collector's routing raises to prompt attention for the failure type.
    /// </summary>
    public static string SeverityFor(SparkConversionStatus status) =>
        status is SparkConversionStatus.Refunded ? "info" : "warning";

    /// <summary>The order note left when the provider refunds the payer, in the merchant's language.</summary>
    public static string RefundNote(string? refundTxHash) =>
        string.IsNullOrWhiteSpace(refundTxHash)
            ? "Plata returnata de serviciul de conversie."
            : $"Plata returnata de serviciul de conversie, tx {refundTxHash}.";

    /// <summary>
    /// The alert detail: what happened and, as far as the conversion says, where the funds are. A refund names the
    /// return transaction; a failure or a hold names the ticket data an operator needs to recover the deposit from
    /// the conversion service (the quote id, the payer's funding tx, network, amount, and the return address on file).
    /// </summary>
    public static IReadOnlyDictionary<string, string> Detail(
        SparkConversionStatus status,
        string quoteId,
        string invoiceId,
        string? chain,
        string? asset,
        string? amount,
        string? refundAddress,
        string? refundTxHash,
        string? externalTxHash)
    {
        var detail = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["quote_id"] = quoteId,
            ["invoice"] = invoiceId,
            ["status"] = status.ToString()
        };
        Put(detail, "chain", chain);
        Put(detail, "asset", asset);
        Put(detail, "amount", amount);
        Put(detail, "refund_address", refundAddress);
        Put(detail, "external_tx", externalTxHash);

        detail["funds"] = status switch
        {
            // The provider returned the deposit to the payer; refund_tx is the evidence.
            SparkConversionStatus.Refunded => "returned_to_payer",
            // The provider is returning the deposit: nothing to action yet, watch for the Refunded transition.
            SparkConversionStatus.RefundNeeded => "refund_in_progress",
            // Failed: the deposit is stuck with the conversion service; open a ticket with the data above.
            _ => "at_conversion_service"
        };
        if (status is SparkConversionStatus.Refunded)
            Put(detail, "refund_tx", refundTxHash);

        return detail;
    }

    private static void Put(IDictionary<string, string> detail, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
            detail[key] = value;
    }
}
