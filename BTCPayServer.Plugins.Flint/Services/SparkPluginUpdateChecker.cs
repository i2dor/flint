using System;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using BTCPayServer.Abstractions.Contracts;
using BTCPayServer.HostedServices;
using BTCPayServer.Plugins;
using BTCPayServer.Services;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Logging;

namespace BTCPayServer.Plugins.Flint.Services;

public class SparkPluginUpdateChecker(
    SettingsRepository settingsRepository,
    PluginService pluginService,
    PluginBuilderClient pluginBuilderClient,
    IHttpClientFactory httpClientFactory,
    ILogger<SparkPluginUpdateChecker> logger) : IPeriodicTask
{
    internal const string HttpClientName = "SparkPluginUpdate";

    /// <summary>
    /// Fork builds carry the upstream release they are cut from with this added to the major: 101.4.1.1 is
    /// upstream 1.4.1, fork revision 1. BTCPay therefore never offers an upstream build as an update over a fork
    /// build, and this checker compares the upstream releases underneath instead.
    /// </summary>
    internal const int ForkMajorOffset = 100;

    /// <summary>
    /// Whether <paramref name="published"/> is past the upstream release <paramref name="installed"/> is built on.
    /// A fork's own revision is not an upstream release and is ignored.
    /// </summary>
    internal static bool IsNewerUpstream(Version published, Version installed) =>
        UpstreamRelease(published) > UpstreamRelease(installed);

    private static Version UpstreamRelease(Version version) =>
        version.Major >= ForkMajorOffset
            ? new Version(version.Major - ForkMajorOffset, version.Minor, Math.Max(version.Build, 0), 0)
            : new Version(version.Major, version.Minor, Math.Max(version.Build, 0), Math.Max(version.Revision, 0));

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task Do(CancellationToken cancellationToken)
    {
        var settings = await settingsRepository
            .GetSettingAsync<SparkServerSettings>()
            .ConfigureAwait(false) ?? new SparkServerSettings();

        if (string.IsNullOrWhiteSpace(settings.UpdateWebhookUrl))
            return;

        if (!pluginService.Installed.TryGetValue(Constants.PluginIdentifier, out var installedVersion))
        {
            logger.LogDebug("Flint: not found in installed plugins; skipping update check");
            return;
        }

        Version? latestRemote = null;
        try
        {
            var remoteVersions = await pluginBuilderClient
                .GetPluginVersionsForDownload(Constants.PluginIdentifier, Constants.BuiltAgainstBTCPayServerVersion,
                    includePreRelease: false, includeAllVersions: true)
                .ConfigureAwait(false);

            foreach (var published in remoteVersions)
            {
                var versionStr = published.ManifestInfo?.Value<string>("Version");
                if (Version.TryParse(versionStr, out var v) && (latestRemote is null || v > latestRemote))
                    latestRemote = v;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Flint: could not fetch remote plugin versions; skipping update check");
            return;
        }

        if (latestRemote is null || !IsNewerUpstream(latestRemote, installedVersion))
            return;

        var availableVersionStr = latestRemote.ToString();
        if (availableVersionStr == settings.LastNotifiedUpdateVersion)
            return;

        if (!Uri.TryCreate(settings.UpdateWebhookUrl, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https"))
        {
            logger.LogWarning(
                "Flint: update webhook URL '{Url}' is not a valid http/https URL; notification skipped",
                settings.UpdateWebhookUrl);
            return;
        }

        var payload = JsonSerializer.Serialize(new
        {
            @event = "plugin.update-available",
            pluginIdentifier = Constants.PluginIdentifier,
            installedVersion = installedVersion.ToString(),
            availableVersion = availableVersionStr
        }, SerializerOptions);

        try
        {
            using var client = httpClientFactory.CreateClient(HttpClientName);
            using var content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.PostAsync(uri, content, cancellationToken).ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning("Flint: update webhook returned {Status}", (int)response.StatusCode);
                return;
            }

            logger.LogInformation("Flint: notified update webhook of version {Version}", availableVersionStr);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Flint: update webhook delivery failed");
            return;
        }

        settings.LastNotifiedUpdateVersion = availableVersionStr;
        await settingsRepository.UpdateSetting(settings).ConfigureAwait(false);
    }
}
