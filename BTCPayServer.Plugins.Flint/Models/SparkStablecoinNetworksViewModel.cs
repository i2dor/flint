using System.Collections.Generic;
using System.Linq;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace BTCPayServer.Plugins.Flint.Models;

/// <summary>
/// The per-store page that chooses which networks this store offers for USDC/USDT. The allowlist is per network
/// (not per asset): turning a network off removes it for both tokens. A change applies to new quotes only;
/// quotes already created are unaffected.
/// </summary>
public class SparkStablecoinNetworksViewModel
{
    [BindNever]
    public string StoreId { get; set; } = string.Empty;

    /// <summary>GET only: set when the network list could not be read (wallet not running, provider down, etc.).</summary>
    [BindNever]
    public string? Unavailable { get; set; }

    /// <summary>One row per network the conversion service offers.</summary>
    public List<SparkNetworkToggle> Networks { get; set; } = new();

    /// <summary>
    /// The chains to store as DISABLED, given the full set the service offers and the ones the form left enabled.
    /// Normalised to lowercase; anything not explicitly enabled is disabled. Computed against the real catalogue
    /// (not the posted rows) so a tampered or partial form cannot silently re-enable a network.
    /// </summary>
    public static List<string> DisabledFrom(IEnumerable<string> allChains, IEnumerable<string> enabledChains)
    {
        var enabled = new HashSet<string>(
            enabledChains.Select(c => c.Trim().ToLowerInvariant()).Where(c => c.Length > 0),
            System.StringComparer.Ordinal);
        return allChains
            .Select(c => c.Trim().ToLowerInvariant())
            .Where(c => c.Length > 0 && !enabled.Contains(c))
            .Distinct()
            .ToList();
    }
}

/// <summary>One network row: the chain and whether the store offers it; the display fields are not bound back.</summary>
public class SparkNetworkToggle
{
    [BindNever]
    public string ChainName { get; set; } = string.Empty;

    [BindNever]
    public bool HasUsdc { get; set; }

    [BindNever]
    public bool HasUsdt { get; set; }

    [BindNever]
    public bool IsEthereumL1 { get; set; }

    public string Chain { get; set; } = string.Empty;

    public bool Enabled { get; set; }
}
