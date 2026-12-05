using System;

namespace BTCPayServer.Plugins.Flint.Data;

/// <summary>
/// Durable deduplication record for unattributed stablecoin receive alerts.
/// One row per (StoreId, SdkPaymentId) pair for which an alert email has been sent.
/// Keyed on SdkPaymentId (globally unique across all SDK wallets).
/// </summary>
public class StablecoinUnattributedAlert
{
    /// <summary>The Spark SDK payment id of the unattributed receive. Primary key.</summary>
    public string SdkPaymentId { get; set; } = null!;

    /// <summary>Store that owns this wallet.</summary>
    public string StoreId { get; set; } = null!;

    /// <summary>When the alert email was sent.</summary>
    public DateTimeOffset AlertSentAt { get; set; }

    /// <summary>Alert tier (reserved for future escalation; always 0 today).</summary>
    public int AlertTierSent { get; set; }
}
