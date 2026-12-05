using System.Collections.Generic;
using System.Linq;
using BTCPayServer.Plugins.Flint;
using BTCPayServer.Plugins.Flint.Models;
using BTCPayServer.Plugins.Flint.Services;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// The pure logic behind the server-admin monitoring-settings form: how a posted form maps onto
/// <see cref="SparkServerSettings"/>, and what the page is allowed to reveal about the stored secret.
/// </summary>
public class SparkSecuritySettingsViewModelTests
{
    [Fact]
    public void Fingerprint_is_a_short_hash_that_never_contains_the_secret_and_is_stable()
    {
        Assert.Null(SparkSecuritySettingsViewModel.Fingerprint(null));
        Assert.Null(SparkSecuritySettingsViewModel.Fingerprint("   "));

        var fp = SparkSecuritySettingsViewModel.Fingerprint("a-shared-secret-value");
        Assert.NotNull(fp);
        Assert.Equal(8, fp!.Length);
        Assert.DoesNotContain("a-shared-secret-value", fp);
        Assert.Equal(fp, SparkSecuritySettingsViewModel.Fingerprint("a-shared-secret-value"));
        Assert.NotEqual(fp, SparkSecuritySettingsViewModel.Fingerprint("another-secret"));
    }

    [Theory]
    [InlineData("http://collector.example")]
    [InlineData("ftp://collector.example")]
    [InlineData("collector.example")]
    [InlineData("not a url")]
    public void TryApply_rejects_a_collector_url_that_is_not_absolute_https(string url)
    {
        var target = new SparkServerSettings { SecurityCollectorUrl = "https://old.example", SecurityEventSecret = "keep" };
        var model = new SparkSecuritySettingsViewModel { CollectorUrl = url };

        Assert.False(model.TryApply(target, out var error));
        Assert.NotNull(error);
        // Left unchanged on a bad URL.
        Assert.Equal("https://old.example", target.SecurityCollectorUrl);
        Assert.Equal("keep", target.SecurityEventSecret);
    }

    [Fact]
    public void TryApply_accepts_https_trims_the_trailing_slash_and_a_blank_clears_the_url()
    {
        var target = new SparkServerSettings();
        Assert.True(new SparkSecuritySettingsViewModel { CollectorUrl = "https://c.example/" }.TryApply(target, out _));
        Assert.Equal("https://c.example", target.SecurityCollectorUrl);

        Assert.True(new SparkSecuritySettingsViewModel { CollectorUrl = "  " }.TryApply(target, out _));
        Assert.Null(target.SecurityCollectorUrl);
    }

    [Fact]
    public void TryApply_keeps_the_stored_secret_when_the_input_is_blank_and_replaces_it_otherwise()
    {
        var target = new SparkServerSettings { SecurityCollectorUrl = "https://c.example", SecurityEventSecret = "old" };

        Assert.True(new SparkSecuritySettingsViewModel { CollectorUrl = "https://c.example" }.TryApply(target, out _));
        Assert.Equal("old", target.SecurityEventSecret);

        Assert.True(new SparkSecuritySettingsViewModel
        {
            CollectorUrl = "https://c.example",
            SecurityEventSecret = "new"
        }.TryApply(target, out _));
        Assert.Equal("new", target.SecurityEventSecret);
    }

    [Fact]
    public void TryApply_builds_the_site_map_from_the_allowed_slugs_only()
    {
        var target = new SparkServerSettings { SecurityCollectorUrl = "https://c.example" };
        var model = new SparkSecuritySettingsViewModel
        {
            CollectorUrl = "https://c.example",
            SiteMap = new List<SparkSiteMapEntry>
            {
                new() { StoreId = "s1", Slug = "btcfactura" },
                new() { StoreId = "s2", Slug = "ppay" },
                new() { StoreId = "s3", Slug = "" },           // unmapped -> dropped
                new() { StoreId = "s4", Slug = "not-a-slug" }  // unknown  -> dropped
            }
        };

        Assert.True(model.TryApply(target, out _));
        Assert.NotNull(target.SecuritySiteMap);
        Assert.Equal(2, target.SecuritySiteMap!.Count);
        Assert.Equal("btcfactura", target.SecuritySiteMap["s1"]);
        Assert.Equal("ppay", target.SecuritySiteMap["s2"]);
        Assert.False(target.SecuritySiteMap.ContainsKey("s3"));
        Assert.False(target.SecuritySiteMap.ContainsKey("s4"));
    }

    [Fact]
    public void TryApply_nulls_the_site_map_when_nothing_is_mapped()
    {
        var target = new SparkServerSettings
        {
            SecurityCollectorUrl = "https://c.example",
            SecuritySiteMap = new Dictionary<string, string> { ["s1"] = "ppay" }
        };
        var model = new SparkSecuritySettingsViewModel { CollectorUrl = "https://c.example" };

        Assert.True(model.TryApply(target, out _));
        Assert.Null(target.SecuritySiteMap);
    }

    [Fact]
    public void From_surfaces_the_set_state_and_preselects_the_map_without_leaking_the_secret()
    {
        var settings = new SparkServerSettings
        {
            SecurityCollectorUrl = "https://c.example",
            SecurityEventSecret = "the-secret",
            SecuritySiteMap = new Dictionary<string, string> { ["s1"] = "btcfactura" }
        };
        var stores = new[] { new SparkStoreRef("s1", "Store One"), new SparkStoreRef("s2", "Store Two") };

        var vm = SparkSecuritySettingsViewModel.From(settings, stores);

        Assert.Equal("https://c.example", vm.CollectorUrl);
        Assert.True(vm.SecretConfigured);
        Assert.Equal(SparkSecuritySettingsViewModel.Fingerprint("the-secret"), vm.SecretFingerprint);
        Assert.Null(vm.SecurityEventSecret); // write-only: never populated for rendering
        Assert.Equal(2, vm.SiteMap.Count);
        Assert.Equal("btcfactura", vm.SiteMap.Single(e => e.StoreId == "s1").Slug);
        Assert.Null(vm.SiteMap.Single(e => e.StoreId == "s2").Slug);
    }
}
