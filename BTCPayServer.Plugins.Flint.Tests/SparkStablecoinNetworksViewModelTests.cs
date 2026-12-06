using System;
using System.Linq;
using BTCPayServer.Plugins.Flint.Models;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The pure logic behind the per-store network allowlist: what gets stored as disabled given the full catalogue
/// and the networks the form left enabled.
/// </summary>
public class SparkStablecoinNetworksViewModelTests
{
    [Fact]
    public void DisabledFrom_disables_every_chain_not_explicitly_enabled()
    {
        var all = new[] { "base", "ethereum", "tron", "solana" };
        var disabled = SparkStablecoinNetworksViewModel.DisabledFrom(all, new[] { "base", "tron" });
        Assert.Equal(new[] { "ethereum", "solana" }, disabled.OrderBy(c => c).ToArray());
    }

    [Fact]
    public void DisabledFrom_is_empty_when_everything_is_enabled()
    {
        var all = new[] { "base", "ethereum", "tron" };
        Assert.Empty(SparkStablecoinNetworksViewModel.DisabledFrom(all, all));
    }

    [Fact]
    public void DisabledFrom_disables_all_when_nothing_is_enabled()
    {
        var all = new[] { "base", "ethereum", "tron" };
        Assert.Equal(3, SparkStablecoinNetworksViewModel.DisabledFrom(all, Array.Empty<string>()).Count);
    }

    [Fact]
    public void DisabledFrom_normalises_case_and_whitespace()
    {
        var all = new[] { "Base", "ETHEREUM", " tron " };
        var disabled = SparkStablecoinNetworksViewModel.DisabledFrom(all, new[] { "  BASE " });
        Assert.Equal(new[] { "ethereum", "tron" }, disabled.OrderBy(c => c).ToArray());
    }
}
