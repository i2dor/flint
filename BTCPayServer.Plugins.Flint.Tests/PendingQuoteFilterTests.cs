using BTCPayServer.Plugins.Flint.Data;
using BTCPayServer.Plugins.Flint.Services;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The pending-quote filter used by <see cref="SparkLedgerQueryService"/> to build the
/// "pending stablecoin conversions" section of Wallet History.
/// </summary>
/// <remarks>
/// Two categories are shown as pending:
///
///   Open (SdkPaymentId == null): not yet settled. The SDK probes for a matching deposit
///   for 48 h past the quote's own expiry (MatchWindow). An in-flight deposit-to-conversion
///   may still complete within that window. Quotes beyond it are hidden. PaidBaseUnits is
///   set atomically with SdkPaymentId at settlement -- there is no earlier DB signal for
///   "deposit observed", so MatchWindow is the only proxy.
///
///   Settled-uncredited (SdkPaymentId != null, CreditedAt == null): money arrived but the
///   BTCPay invoice was not updated. These are shown at any age as "Needs attention" so a
///   stuck credit is never silently hidden.
///
/// The EF Core WHERE clause and this in-memory predicate share the same logic.
/// If the production predicate changes, update both.
/// </remarks>
public sealed class PendingQuoteFilterTests
{
    private static readonly TimeSpan MatchWindow = StablecoinPayments.MatchWindow; // 48 h
    private const string StoreId = "store-1";

    private static bool IsPending(StablecoinQuote q, DateTimeOffset now)
    {
        var matchCutoff = now - MatchWindow;
        return q.StoreId == StoreId
            && (  (q.SdkPaymentId != null && q.CreditedAt == null)
               || (q.SdkPaymentId == null  && q.ExpiresAt > matchCutoff));
    }

    private static StablecoinQuote MakeQuote(
        DateTimeOffset expiresAt,
        string? sdkPaymentId = null,
        DateTimeOffset? settledAt = null,
        DateTimeOffset? creditedAt = null) => new()
    {
        Id = Guid.NewGuid().ToString("N"),
        StoreId = StoreId,
        InvoiceId = "inv-1",
        PaymentMethodId = "USDC-FLINT",
        Chain = "base",
        Asset = "USDC",
        Decimals = 6,
        DepositAddress = "0xabc",
        DepositBaseUnits = "45000000",
        AskedBaseUnits = "45000000",
        PaymentRequest = "0xabc",
        DueAmount = 45m,
        FeeAmount = 0m,
        ExpectedReceivedBaseUnits = "100000",
        DestinationAsset = "BTC",
        ServiceFeeBaseUnits = "0",
        CreatedAt = expiresAt - TimeSpan.FromMinutes(15),
        ExpiresAt = expiresAt,
        SdkPaymentId = sdkPaymentId,
        PaidBaseUnits = sdkPaymentId != null ? "45000000" : null, // co-atomic with SdkPaymentId
        SettledAt = settledAt,
        CreditedAt = creditedAt,
    };

    [Fact]
    public void Expired_within_match_window_is_pending()
    {
        // Expired 24h ago, still within 48h MatchWindow. A deposit may be in flight.
        var now = DateTimeOffset.UtcNow;
        var q = MakeQuote(expiresAt: now - TimeSpan.FromHours(24));

        Assert.True(IsPending(q, now));
    }

    [Fact]
    public void Expired_beyond_match_window_is_not_pending()
    {
        // Expired over 48h ago. SDK has stopped probing; show nothing.
        var now = DateTimeOffset.UtcNow;
        var q = MakeQuote(expiresAt: now - MatchWindow - TimeSpan.FromHours(1));

        Assert.False(IsPending(q, now));
    }

    [Fact]
    public void Unexpired_quote_without_deposit_is_pending()
    {
        var now = DateTimeOffset.UtcNow;
        var q = MakeQuote(expiresAt: now + TimeSpan.FromMinutes(5));

        Assert.True(IsPending(q, now));
    }

    [Fact]
    public void Settled_uncredited_quote_is_pending_needs_attention()
    {
        // SdkPaymentId is set (money arrived), CreditedAt is null (invoice not updated).
        // Must be shown regardless of when it settled, so the operator sees it.
        var now = DateTimeOffset.UtcNow;
        var settledAt = now - TimeSpan.FromMinutes(10);
        var q = MakeQuote(
            expiresAt: now - TimeSpan.FromMinutes(20),
            sdkPaymentId: "sdk-pay-1",
            settledAt: settledAt);

        Assert.True(IsPending(q, now));
    }

    [Fact]
    public void Settled_and_credited_quote_is_not_pending()
    {
        // Both SdkPaymentId and CreditedAt set: fully complete. Hidden.
        var now = DateTimeOffset.UtcNow;
        var q = MakeQuote(
            expiresAt: now - TimeSpan.FromMinutes(20),
            sdkPaymentId: "sdk-pay-1",
            settledAt: now - TimeSpan.FromMinutes(10),
            creditedAt: now - TimeSpan.FromMinutes(5));

        Assert.False(IsPending(q, now));
    }

    [Fact]
    public void Settled_uncredited_beyond_match_window_is_still_pending()
    {
        // Orphan: settled 50h ago, never credited. Must still appear as "Needs attention".
        // The CreditRetryHorizon is 7 days, so the credit retry may still run, but
        // the operator should see this long-stuck entry regardless of its age.
        var now = DateTimeOffset.UtcNow;
        var settledAt = now - MatchWindow - TimeSpan.FromHours(2);
        var q = MakeQuote(
            expiresAt: settledAt - TimeSpan.FromMinutes(15),
            sdkPaymentId: "sdk-pay-2",
            settledAt: settledAt);

        Assert.True(IsPending(q, now));
    }
}
