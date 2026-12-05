using System.Collections.Generic;

namespace BTCPayServer.Plugins.Flint;

public class SparkServerSettings
{
    public string? UpdateWebhookUrl { get; set; }
    public string? LastNotifiedUpdateVersion { get; set; }

    /// <summary>
    /// The incarca-service collector that relays monitoring alerts to Telegram (the same one the WordPress sites'
    /// dp_security_event bridge posts to). Empty disables alerting. Set from the plugin's server settings.
    /// </summary>
    public string? SecurityCollectorUrl { get; set; }

    /// <summary>The HMAC secret shared with the collector for the "flint" source. Never logged; it only signs.</summary>
    public string? SecurityEventSecret { get; set; }

    /// <summary>
    /// Maps a BTCPay store id to the WordPress site slug (btcfactura/ppay/reonline/cartela) carried in the alert
    /// body. A store with no entry falls back to its store id.
    /// </summary>
    public Dictionary<string, string>? SecuritySiteMap { get; set; }
}
