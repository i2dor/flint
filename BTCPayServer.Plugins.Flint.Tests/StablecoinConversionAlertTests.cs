using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using BTCPayServer.Plugins.Flint.Sdk;
using BTCPayServer.Plugins.Flint.Services;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The conversion-failure alert's wire format, pinned against the collector contract the WordPress
/// <c>dp_security_event</c> bridge already uses: HMAC-SHA256 over "{ts}.{nonce}.{body}", lowercase hex, with
/// X-Site fixed to "flint" and the WordPress site carried in the body.
/// </summary>
/// <remarks>
/// The signature is verified by recomputing it independently here (not by calling the production Sign), so the test
/// pins the actual bytes and order the collector will check, not merely that the code agrees with itself.
/// </remarks>
public class StablecoinConversionAlertTests
{
    // An obvious throwaway test key (a repeating pattern, not a real secret); the HMAC tests sign and re-verify with
    // it, so any value works - this one is chosen to be unmistakably fake.
    private const string Secret = "deadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeefdeadbeef";

    private static StablecoinConversionAlert.Signed BuildSample() =>
        StablecoinConversionAlert.Build(
            Secret,
            type: "stablecoin_conversion_failed",
            severity: "warning",
            site: "btcfactura",
            dedup: StablecoinConversionAlert.Dedup("quote123", "RefundNeeded"),
            detail: new Dictionary<string, string>
            {
                ["quote_id"] = "quote123",
                ["invoice_id"] = "inv1",
                ["chain"] = "tron",
                ["asset"] = "USDT",
                ["refund_address"] = "TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ"
            },
            occurredAt: DateTimeOffset.FromUnixTimeSeconds(1_765_000_000),
            nonce: Guid.Parse("00000000-0000-4000-8000-000000000001"));

    [Fact]
    public void The_signature_matches_an_independent_hmac_over_ts_dot_nonce_dot_body()
    {
        var signed = BuildSample();

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        var expected = Convert.ToHexString(
                hmac.ComputeHash(Encoding.UTF8.GetBytes($"{signed.Timestamp}.{signed.Nonce}.{signed.Body}")))
            .ToLowerInvariant();

        Assert.Equal(expected, signed.Signature);
        Assert.Matches("^[0-9a-f]{64}$", signed.Signature);
    }

    [Fact]
    public void The_source_site_header_is_flint_and_the_wordpress_site_is_in_the_body()
    {
        var signed = BuildSample();

        Assert.Equal("flint", signed.Site);
        Assert.Equal("1765000000", signed.Timestamp);

        using var doc = JsonDocument.Parse(signed.Body);
        var root = doc.RootElement;
        Assert.Equal("btcfactura", root.GetProperty("site").GetString());
        Assert.Equal("stablecoin_conversion_failed", root.GetProperty("type").GetString());
        Assert.Equal("warning", root.GetProperty("severity").GetString());
        Assert.Equal("flint:quote123:RefundNeeded", root.GetProperty("dedup").GetString());
        Assert.Equal("tron", root.GetProperty("detail").GetProperty("chain").GetString());
        Assert.Equal("TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ", root.GetProperty("detail").GetProperty("refund_address").GetString());
    }

    [Fact]
    public void The_dedup_is_one_per_quote_and_status()
    {
        Assert.Equal("flint:q1:Failed", StablecoinConversionAlert.Dedup("q1", "Failed"));
        Assert.NotEqual(
            StablecoinConversionAlert.Dedup("q1", "Failed"),
            StablecoinConversionAlert.Dedup("q1", "Refunded"));
    }

    [Fact]
    public void A_different_secret_or_body_changes_the_signature()
    {
        var signed = BuildSample();
        var otherSecret = StablecoinConversionAlert.Sign("deadbeef", signed.Timestamp, signed.Nonce, signed.Body);
        var otherBody = StablecoinConversionAlert.Sign(Secret, signed.Timestamp, signed.Nonce, signed.Body + " ");

        Assert.NotEqual(signed.Signature, otherSecret);
        Assert.NotEqual(signed.Signature, otherBody);
    }

    [Theory]
    [InlineData(SparkConversionStatus.Pending, false)]
    [InlineData(SparkConversionStatus.Completed, false)]
    [InlineData(SparkConversionStatus.Unknown, false)]
    [InlineData(SparkConversionStatus.Failed, true)]
    [InlineData(SparkConversionStatus.RefundNeeded, true)]
    [InlineData(SparkConversionStatus.Refunded, true)]
    public void Only_failed_refund_needed_and_refunded_are_alertable(SparkConversionStatus status, bool alertable)
    {
        Assert.Equal(alertable, StablecoinConversionAlert.IsAlertable(status));
    }

    [Fact]
    public void Each_terminal_status_says_where_the_funds_are()
    {
        const string RefundAddr = "TW2x9mF6nQ8vK3rJ5tL7pH4sD6gN1bC2aZ";

        // Refunded: info severity, refunded type, funds returned to the payer, named by the return tx.
        Assert.Equal("stablecoin_conversion_refunded", StablecoinConversionAlert.TypeFor(SparkConversionStatus.Refunded));
        Assert.Equal("info", StablecoinConversionAlert.SeverityFor(SparkConversionStatus.Refunded));
        var refunded = StablecoinConversionAlert.Detail(
            SparkConversionStatus.Refunded, "q1", "inv1", "tron", "USDT", "10.00",
            refundAddress: RefundAddr, refundTxHash: "0xrefund", externalTxHash: "0xpayer");
        Assert.Equal("returned_to_payer", refunded["funds"]);
        Assert.Equal("0xrefund", refunded["refund_tx"]);

        // RefundNeeded: a refund is under way, to watch, NOT yet at the service and NOT yet returned. No refund tx.
        Assert.Equal("warning", StablecoinConversionAlert.SeverityFor(SparkConversionStatus.RefundNeeded));
        var pending = StablecoinConversionAlert.Detail(
            SparkConversionStatus.RefundNeeded, "q1", "inv1", "tron", "USDT", "10.00",
            refundAddress: RefundAddr, refundTxHash: null, externalTxHash: "0xpayer");
        Assert.Equal("refund_in_progress", pending["funds"]);
        Assert.Equal(RefundAddr, pending["refund_address"]);
        Assert.False(pending.ContainsKey("refund_tx"));

        // Failed: the deposit is stuck with the conversion service; ticket data for a manual recovery.
        Assert.Equal("stablecoin_conversion_failed", StablecoinConversionAlert.TypeFor(SparkConversionStatus.Failed));
        var failed = StablecoinConversionAlert.Detail(
            SparkConversionStatus.Failed, "q1", "inv1", "tron", "USDT", "10.00",
            refundAddress: RefundAddr, refundTxHash: null, externalTxHash: "0xpayer");
        Assert.Equal("at_conversion_service", failed["funds"]);
        Assert.Equal("0xpayer", failed["external_tx"]);
    }

    [Fact]
    public void The_refund_order_note_names_the_tx_when_there_is_one()
    {
        Assert.Equal("Plata returnata de serviciul de conversie, tx 0xrefund.", StablecoinConversionAlert.RefundNote("0xrefund"));
        Assert.Equal("Plata returnata de serviciul de conversie.", StablecoinConversionAlert.RefundNote(null));
    }
}
