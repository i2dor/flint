using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using BTCPayServer.Plugins.Flint.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace BTCPayServer.Plugins.Flint.Models;

/// <summary>
/// The server-admin form for the monitoring-alert settings, rendered on the status page beside the test-alert
/// button. Edits <see cref="SparkServerSettings"/> through BTCPay's settings store.
/// </summary>
/// <remarks>
/// The secret is write-only: the saved value is never rendered, only whether one is set and a short fingerprint
/// of it, and a blank input on save keeps the stored value. There is deliberately no <c>StoreId</c> on this
/// model - the settings are server-wide, and the authorised store comes from the route.
/// </remarks>
public class SparkSecuritySettingsViewModel
{
    /// <summary>The site slugs offered in the per-store dropdown. A fixed list; nothing else is accepted on save.</summary>
    public static readonly string[] AllowedSlugs = { "btcfactura", "ppay", "reonline", "cartela" };

    /// <summary>Base collector URL, no path. Must be absolute https; blank disables alerting.</summary>
    public string? CollectorUrl { get; set; }

    /// <summary>GET only: whether a secret is currently stored.</summary>
    public bool SecretConfigured { get; set; }

    /// <summary>GET only: a short sha256 fingerprint of the stored secret, never the secret itself.</summary>
    public string? SecretFingerprint { get; set; }

    /// <summary>POST only: a new secret. Blank on save keeps the existing value. Never rendered back.</summary>
    public string? SecurityEventSecret { get; set; }

    /// <summary>One entry per server store: its id (hidden) and the chosen slug (blank = unmapped).</summary>
    public List<SparkSiteMapEntry> SiteMap { get; set; } = new();

    /// <summary>
    /// Builds the form from the stored settings and the server's stores. The secret input is left blank by
    /// construction - the stored secret is never surfaced, only its set state and fingerprint.
    /// </summary>
    public static SparkSecuritySettingsViewModel From(
        SparkServerSettings settings, IEnumerable<SparkStoreRef> stores) => new()
    {
        CollectorUrl = settings.SecurityCollectorUrl,
        SecretConfigured = !string.IsNullOrWhiteSpace(settings.SecurityEventSecret),
        SecretFingerprint = Fingerprint(settings.SecurityEventSecret),
        SiteMap = stores
            .Select(s => new SparkSiteMapEntry
            {
                StoreId = s.StoreId,
                StoreName = s.StoreName,
                Slug = settings.SecuritySiteMap is { } m && m.TryGetValue(s.StoreId, out var slug) ? slug : null
            })
            .ToList()
    };

    /// <summary>
    /// First 8 hex of sha256(secret): enough to confirm which secret is set without revealing it. Null for a
    /// blank secret.
    /// </summary>
    public static string? Fingerprint(string? secret)
    {
        if (string.IsNullOrWhiteSpace(secret))
            return null;
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
        return Convert.ToHexString(hash)[..8].ToLowerInvariant();
    }

    /// <summary>
    /// Applies the posted form onto <paramref name="target"/>. Validates the URL (absolute https, or blank),
    /// keeps the existing secret when the input is blank, and rebuilds the site map from the allowed slugs only.
    /// Returns false with <paramref name="error"/> set on a bad URL, without changing the secret or map.
    /// </summary>
    public bool TryApply(SparkServerSettings target, out string? error)
    {
        error = null;

        var url = CollectorUrl?.Trim();
        string? collector;
        if (string.IsNullOrEmpty(url))
        {
            collector = null;
        }
        else if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
        {
            collector = url.TrimEnd('/');
        }
        else
        {
            error = "The collector URL must be an absolute https:// address, or left blank.";
            return false;
        }

        target.SecurityCollectorUrl = collector;

        // Blank keeps the stored secret; a value replaces it.
        if (!string.IsNullOrWhiteSpace(SecurityEventSecret))
            target.SecurityEventSecret = SecurityEventSecret.Trim();

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var entry in SiteMap ?? new List<SparkSiteMapEntry>())
        {
            var slug = entry.Slug?.Trim();
            if (!string.IsNullOrEmpty(entry.StoreId) && !string.IsNullOrEmpty(slug) && AllowedSlugs.Contains(slug))
                map[entry.StoreId] = slug;
        }
        target.SecuritySiteMap = map.Count > 0 ? map : null;

        return true;
    }
}

/// <summary>One row of the site map: a store and the slug its alerts are tagged with in the alert body.</summary>
public class SparkSiteMapEntry
{
    /// <summary>Display only; never bound from the form.</summary>
    [BindNever]
    public string StoreName { get; set; } = string.Empty;

    public string StoreId { get; set; } = string.Empty;

    public string? Slug { get; set; }
}
