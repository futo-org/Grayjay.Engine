using System;
using System.Collections.Generic;
using System.Linq;

namespace Grayjay.Engine;

public record PluginAuthCookie(string Domain, string Name, string? Value, string Path = "/",
    bool Secure = false, bool HttpOnly = false, double? ExpiresUnixSeconds = null, string? SameSite = null);

public interface IPluginAuthCookieSource
{
    SourceAuth? ReadCookies(IReadOnlyCollection<string> domains);
    bool ApplyCookies(PluginConfig config, SourceAuth login, SourceAuth updated,
        IReadOnlyList<PluginAuthCookie> changes, Func<bool> isCurrent) => false;
}

public static class PluginAuthLoginCookies
{
    public static IReadOnlyCollection<string> SnapshotDomains(PluginConfig config, SourceAuth captured,
        IReadOnlyDictionary<string, Dictionary<string, string>>? capturedByHost = null)
        => (config.GetPlatformAuthentication()?.CookieRefresh ?? new())
            .Where(entry => entry.Value?.IdentityCookies?.Count > 0 &&
                entry.Value.IdentityCookies.All(name => !string.IsNullOrEmpty(name)) &&
                IdentityCapture(captured, capturedByHost, entry.Key, entry.Value) != null &&
                ApprovedDomain(config, entry.Key))
            .Select(entry => entry.Key).ToArray();

    private static Dictionary<string, string>? IdentityCapture(SourceAuth captured,
        IReadOnlyDictionary<string, Dictionary<string, string>>? capturedByHost,
        string domain, PluginAuthCookieRefreshConfig rule)
    {
        bool Complete(Dictionary<string, string>? cookies) => cookies != null &&
            rule.IdentityCookies.All(name => cookies.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value));
        if (captured.CookieMap?.TryGetValue(domain, out var exact) == true && Complete(exact)) return exact;
        if (!domain.StartsWith('.') && capturedByHost?.TryGetValue(domain, out var host) == true && Complete(host)) return host;
        return null;
    }

    public static SourceAuth Enrich(PluginConfig config, SourceAuth captured, SourceAuth? snapshot,
        IReadOnlyDictionary<string, Dictionary<string, string>>? capturedByHost = null)
    {
        var result = captured.Copy();
        if (snapshot?.CookieMap == null) return result;
        var validated = new HashSet<string>();
        var authConfig = config.GetPlatformAuthentication();
        foreach (var domain in SnapshotDomains(config, captured, capturedByHost))
        {
            var rule = authConfig.CookieRefresh[domain];
            var original = IdentityCapture(captured, capturedByHost, domain, rule)!;
            if (!snapshot.CookieMap.TryGetValue(domain, out var cookies) ||
                !rule.IdentityCookies.All(name => cookies.TryGetValue(name, out var value) && value == original[name])) continue;
            validated.Add(domain);
            if (!result.CookieMap.TryGetValue(domain, out var target)) result.CookieMap[domain] = target = new();
            foreach (var cookie in cookies.Where(cookie => !string.IsNullOrEmpty(cookie.Key) && !string.IsNullOrEmpty(cookie.Value)))
                if (!authConfig.CookiesExclOthers || authConfig.CookiesToFind?.Contains(cookie.Key) == true)
                    target[cookie.Key] = cookie.Value;
        }
        foreach (var host in validated.Where(domain => !domain.StartsWith('.')))
            foreach (var parent in validated.Where(domain => domain.StartsWith('.') && host.EndsWith(domain, StringComparison.OrdinalIgnoreCase)))
                foreach (var cookie in snapshot.CookieMap[host])
                    if (!snapshot.CookieMap[parent].ContainsKey(cookie.Key) &&
                        result.CookieMap[parent].GetValueOrDefault(cookie.Key) == cookie.Value &&
                        result.CookieMap[host].GetValueOrDefault(cookie.Key) == cookie.Value)
                        result.CookieMap[parent].Remove(cookie.Key);
        return result;
    }

    private static bool ApprovedDomain(PluginConfig config, string domain)
    {
        if (string.IsNullOrEmpty(domain)) return false;
        var host = domain.StartsWith('.') ? domain[1..] : domain;
        return Uri.CheckHostName(host) == UriHostNameType.Dns &&
            Uri.TryCreate("https://" + host + "/", UriKind.Absolute, out var uri) &&
            uri.Host == host && config.IsUrlAllowed(uri.AbsoluteUri);
    }
}

internal static class PluginAuthCookieRefresh
{
    internal static SourceAuth? MergeCookieSource(PluginConfig config, Uri uri, SourceAuth login,
        SourceAuth current, SourceAuth snapshot, out bool renewed)
    {
        renewed = false;
        var changes = new List<PluginAuthCookie>();
        var seen = current.CookieSourceSeen.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value));
        bool observed = false;
        foreach (var (domain, rule) in config.GetPlatformAuthentication().CookieRefresh)
        {
            if (!uri.Host.MatchesDomain(domain) || !MatchesLogin(login, current, domain, rule) ||
                !MatchesLogin(login, snapshot, domain, rule)) continue;
            if (!seen.TryGetValue(domain, out var checkpoint)) seen[domain] = checkpoint = new();
            foreach (var name in rule.Cookies)
            {
                if (!snapshot.CookieMap[domain].TryGetValue(name, out var value) || string.IsNullOrEmpty(value)) continue;
                var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));
                if (checkpoint.GetValueOrDefault(name) == hash) continue;
                checkpoint[name] = hash;
                observed = true;
                changes.Add(new(domain, name, value));
            }
        }
        if (!observed) return null;
        var updated = MergeResponseCookies(config, uri, login, current, changes, true);
        renewed = updated != null;
        updated ??= current.Copy();
        updated.CookieSourceSeen = seen;
        return updated;
    }

    internal static bool ChangesIdentity(PluginConfig config, Uri uri, SourceAuth login, IReadOnlyList<PluginAuthCookie> changes)
        => config.GetPlatformAuthentication()?.CookieRefresh?.Any(rule => uri.Host.MatchesDomain(rule.Key) &&
            changes.Any(cookie => cookie.Domain.Equals(rule.Key, StringComparison.OrdinalIgnoreCase) && cookie.Path == "/" &&
                rule.Value.IdentityCookies.Contains(cookie.Name) &&
                (!login.CookieMap.TryGetValue(rule.Key, out var saved) || !saved.TryGetValue(cookie.Name, out var value) || cookie.Value != value))) == true;

    internal static bool MatchesLogin(SourceAuth login, SourceAuth current, string domain, PluginAuthCookieRefreshConfig rule)
        => rule?.IdentityCookies?.Count > 0 && rule.Cookies != null && login.CookieMap?.TryGetValue(domain, out var original) == true &&
            current.CookieMap?.TryGetValue(domain, out var cookies) == true && rule.IdentityCookies.All(name =>
                original.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value) &&
                cookies.TryGetValue(name, out var other) && other == value);

    internal static SourceAuth? MergeResponseCookies(PluginConfig config, Uri uri, SourceAuth login,
        SourceAuth current, IReadOnlyList<PluginAuthCookie> changes, bool allowNew)
    {
        var rules = config.GetPlatformAuthentication()?.CookieRefresh;
        if (uri.Scheme != Uri.UriSchemeHttps || rules == null || !config.IsUrlAllowed(uri.AbsoluteUri)) return null;
        var patches = new Dictionary<string, Dictionary<string, string?>>();
        foreach (var (domain, rule) in rules)
        {
            if (string.IsNullOrEmpty(domain) || !uri.Host.MatchesDomain(domain) ||
                !MatchesLogin(login, current, domain, rule) ||
                rule.IdentityCookies.Any(string.IsNullOrEmpty) || rule.Cookies.Any(string.IsNullOrEmpty) ||
                rule.Cookies.Intersect(rule.IdentityCookies, StringComparer.Ordinal).Any()) continue;
            var existing = current.CookieMap[domain];
            var supplied = changes.Where(c => c.Domain.Equals(domain, StringComparison.OrdinalIgnoreCase) && c.Path == "/").ToList();
            if (supplied.Any(c => rule.IdentityCookies.Contains(c.Name) && c.Value != existing[c.Name])) continue;
            foreach (var cookie in supplied.GroupBy(c => c.Name).Select(g => g.Last()))
            {
                if (!rule.Cookies.Contains(cookie.Name) || (!allowNew && !existing.ContainsKey(cookie.Name))) continue;
                var value = string.IsNullOrEmpty(cookie.Value) ? null : cookie.Value;
                existing.TryGetValue(cookie.Name, out var previous);
                if (value == previous) continue;
                if (!patches.TryGetValue(domain, out var patch)) patches[domain] = patch = new();
                patch[cookie.Name] = value;
            }
        }
        if (patches.Count == 0) return null;
        var updated = current.Copy();
        foreach (var (domain, patch) in patches)
            foreach (var (name, value) in patch)
                if (value == null) updated.CookieMap[domain].Remove(name); else updated.CookieMap[domain][name] = value;
        return updated;
    }
}
