using System;
using BTCPayServer.Plugins.Flint.Services;
using Xunit;

namespace BTCPayServer.Plugins.Flint.Tests;

/// <summary>
/// Whether a version published to the plugin directory is news for the installed build.
/// </summary>
/// <remarks>
/// Fork builds carry the upstream release they are cut from with 100 added to the major (101.4.1.1 is upstream
/// 1.4.1, fork revision 1), so BTCPay never offers an upstream build as an "update" over a fork build. The
/// checker still has to say when upstream moves past the release the fork is built on, and must not count the
/// release the fork already carries as new.
/// </remarks>
public class SparkPluginUpdateCheckerTests
{
    [Theory]
    [InlineData("1.4.1.0", "101.4.1.1", false)]
    [InlineData("1.4.0.0", "101.4.1.1", false)]
    [InlineData("1.5.1.0", "101.4.1.1", true)]
    [InlineData("1.4.1.1", "101.4.1.1", true)]
    [InlineData("101.4.1.2", "101.4.1.1", false)]
    [InlineData("101.5.1.1", "101.4.1.1", true)]
    [InlineData("1.5.1.0", "1.5.0.0", true)]
    [InlineData("1.5.0.0", "1.5.0.0", false)]
    public void A_published_version_is_news_only_past_the_upstream_release_installed(
        string published, string installed, bool expected)
    {
        Assert.Equal(expected,
            SparkPluginUpdateChecker.IsNewerUpstream(Version.Parse(published), Version.Parse(installed)));
    }
}
