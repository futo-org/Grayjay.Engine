using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Grayjay.Engine.Models;

namespace Grayjay.Engine;

public sealed class PluginAuthExchangeOptions
{
    public string Url { get; set; } = "";
    public string Method { get; set; } = "POST";
    public bool? AuthHeaders { get; set; }
    public Dictionary<string, string> Headers { get; set; } = new();
    public string? Body { get; set; }
    public JsonNode? Json { get; set; }
    public Dictionary<string, string>? Form { get; set; }
    public Dictionary<string, PluginAuthExchangeStore> Store { get; set; } = new();
    public string? ImpersonateTarget { get; set; }
    public bool? UseBuiltInHeaders { get; set; }
    public bool FollowRedirects { get; set; }
    public List<PluginAuthRequiredCookie> RequireCookieChanges { get; set; } = new();
}
public sealed class PluginAuthRequiredCookie
{
    public string Domain { get; set; } = "";
    public string Name { get; set; } = "";
}
public sealed class PluginAuthExchangeStore
{
    public List<string> FromJson { get; set; } = new();
    public string Prefix { get; set; } = "";
    public bool Required { get; set; }
    public PluginAuthApplyTo? ApplyTo { get; set; }
}
public sealed class PluginAuthApplyTo
{
    public string Header { get; set; } = "";
    public string Domain { get; set; } = "";
}

internal static class PluginAuthExchange
{
    internal static bool IsRedirect(int status) => status is 301 or 302 or 303 or 307 or 308;
    internal static bool ApprovedRedirect(PluginConfig config, SourceAuth login, SourceAuth current, Uri uri)
        => uri.Scheme == "https" && uri.IsDefaultPort && uri.UserInfo == "" && uri.Fragment == "" &&
            config.IsUrlAllowed(uri.AbsoluteUri) &&
            ((config.GetPlatformAuthentication()?.CookieRefresh?.Any(rule => uri.Host.MatchesDomain(rule.Key) &&
                PluginAuthCookieRefresh.MatchesLogin(login, current, rule.Key, rule.Value)) ?? false) ||
             (config.GetPlatformAuthentication()?.Credentials.Values.Any(binding => Approved(binding, uri)) ?? false));
    private const string Marker = "{{credential:";
    internal static bool Approved(PluginAuthCredentialBinding binding, Uri uri) =>
        binding.ExchangeUrls.Any(url => Uri.TryCreate(url, UriKind.Absolute, out var approved) &&
            approved.Scheme == "https" && approved.UserInfo == "" && approved.Fragment == "" &&
            approved.AbsoluteUri == uri.AbsoluteUri);

    private static Dictionary<string, string> CookieDomain(SourceAuth auth, string domain)
    {
        var domains = (auth.CookieMap ?? new()).Where(p => p.Key.Equals(domain, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (domains.Length != 1) throw new InvalidOperationException();
        return domains[0].Value;
    }
    internal static string CookieName(SourceAuth auth, PluginAuthCredentialBinding binding)
    {
        if (binding.NameTemplate == null)
        {
            if (string.IsNullOrEmpty(binding.Name) || binding.Name.IndexOfAny(new[] {'*', '?', '\r', '\n'}) >= 0) throw new InvalidOperationException();
            return binding.Name;
        }
        if (binding.Kind != "cookie" || binding.Name.Length != 0 || binding.Selectors.Count == 0) throw new InvalidOperationException();
        var cookies = CookieDomain(auth, binding.Domain);
        var seen = new HashSet<string>();
        const string pattern = @"\{([A-Za-z0-9_]+)\}";
        if (System.Text.RegularExpressions.Regex.Replace(binding.NameTemplate, pattern, "").IndexOfAny(new[] {'{', '}'}) >= 0) throw new InvalidOperationException();
        var name = System.Text.RegularExpressions.Regex.Replace(binding.NameTemplate, pattern, match =>
        {
            var key = match.Groups[1].Value;
            if (!binding.Selectors.TryGetValue(key, out var selector) || !cookies.TryGetValue(selector, out var value) || string.IsNullOrEmpty(value)) throw new InvalidOperationException();
            seen.Add(key);
            return value;
        });
        if (seen.Count != binding.Selectors.Count || name.Length == 0 || name.Length > 4096 || name.IndexOfAny(new[] {'\r', '\n', ';'}) >= 0) throw new InvalidOperationException();
        return name;
    }
    internal static void SameSelection(SourceAuth login, SourceAuth current, PluginAuthCredentialBinding binding)
    {
        if (binding.NameTemplate == null) return;
        var original = CookieDomain(login, binding.Domain); var latest = CookieDomain(current, binding.Domain);
        foreach (var selector in binding.Selectors.Values)
            if (!original.TryGetValue(selector, out var value) || !latest.TryGetValue(selector, out var selected) || value != selected) throw new InvalidOperationException();
    }
    internal static string Read(SourceAuth auth, PluginAuthCredentialBinding binding)
    {
        var name = binding.Kind == "cookie" ? CookieName(auth, binding) : binding.Name;
        if (string.IsNullOrEmpty(name) || binding.Kind != "cookie" && name.IndexOfAny(new[] {'*', '?', '\r', '\n'}) >= 0) throw new InvalidOperationException();
        if (binding.Kind == "secret") return auth.Credentials[name];
        if (binding.Kind == "cookie") return CookieDomain(auth, binding.Domain)[name];
        if (binding.Kind != "header") throw new InvalidOperationException();
        var domains = auth.Headers.Where(p => p.Key.Equals(binding.Domain, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (domains.Length != 1) throw new InvalidOperationException();
        var values = domains[0].Value.Where(p => p.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (values.Length != 1 || string.IsNullOrEmpty(values[0].Value)) throw new InvalidOperationException();
        return values[0].Value;
    }
    internal static string Resolve(string text, SourceAuth auth, Dictionary<string, PluginAuthCredentialBinding> bindings, Uri uri, Dictionary<string, string> used)
    {
        if (!text.Contains(Marker, StringComparison.Ordinal)) return text;
        if (!text.StartsWith(Marker, StringComparison.Ordinal) || !text.EndsWith("}}", StringComparison.Ordinal)) throw new InvalidOperationException();
        var name = text.Substring(Marker.Length, text.Length - Marker.Length - 2);
        if (!bindings.TryGetValue(name, out var binding) || !Approved(binding, uri)) throw new InvalidOperationException();
        var value = Read(auth, binding);
        if (value.Length == 0 || value.Length > 65536) throw new InvalidOperationException();
        used[name] = value;
        return value;
    }
    internal static JsonNode? Substitute(JsonNode? node, SourceAuth auth, Dictionary<string, PluginAuthCredentialBinding> bindings, Uri uri, Dictionary<string, string> used) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => new KeyValuePair<string, JsonNode?>(p.Key, Substitute(p.Value, auth, bindings, uri, used)))),
        JsonArray array => new JsonArray(array.Select(p => Substitute(p, auth, bindings, uri, used)).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(Resolve(text, auth, bindings, uri, used)),
        _ => node?.DeepClone()
    };
    internal static string? Field(JsonElement root, IReadOnlyList<string> path)
    {
        if (path.Count == 0 || path.Count > 32) throw new InvalidOperationException();
        foreach (var part in path)
        {
            if (root.ValueKind == JsonValueKind.Object)
            {
                var properties = root.EnumerateObject().Where(p => p.Name == part).ToArray();
                if (properties.Length == 0) return null;
                if (properties.Length != 1) throw new InvalidOperationException();
                root = properties[0].Value;
            }
            else if (root.ValueKind == JsonValueKind.Array && int.TryParse(part, out var index) && index >= 0 && index < root.GetArrayLength()) root = root[index];
            else return null;
        }
        if (root.ValueKind == JsonValueKind.Null) return null;
        if (root.ValueKind != JsonValueKind.String) throw new InvalidOperationException();
        var value = root.GetString();
        if (string.IsNullOrEmpty(value) || value.Length > 65536) throw new InvalidOperationException();
        return value;
    }
    internal static void Write(SourceAuth auth, PluginAuthCredentialBinding binding, string value, PluginConfig config, SourceAuth login)
    {
        if (value.IndexOfAny(new[] {'\r', '\n', '\0'}) >= 0 || value.Length > 65536) throw new InvalidOperationException();
        if (binding.Kind != "cookie" && (string.IsNullOrEmpty(binding.Name) || binding.Name.IndexOfAny(new[] {'*', '?', '\r', '\n'}) >= 0)) throw new InvalidOperationException();
        if (binding.Kind == "secret") { auth.Credentials[binding.Name] = value; return; }
        if (binding.Kind == "cookie")
        {
            SameSelection(login, auth, binding);
            var name = CookieName(auth, binding);
            var target = CookieDomain(auth, binding.Domain);
            var rule = config.GetPlatformAuthentication()?.CookieRefresh?.GetValueOrDefault(binding.Domain);
            var selector = config.GetPlatformAuthentication()?.Credentials.Values.Any(c => c.Kind == "cookie" && c.Domain.Equals(binding.Domain, StringComparison.OrdinalIgnoreCase) && c.Selectors.Values.Contains(name)) == true;
            if (!target.ContainsKey(name) || selector || rule?.IdentityCookies.Contains(name) == true || value.IndexOfAny(new[] {';', ','}) >= 0) throw new InvalidOperationException();
            target[name] = value;
            return;
        }
        if (binding.Kind != "header" || string.IsNullOrEmpty(binding.Domain) ||
            !config.IsUrlAllowed("https://" + binding.Domain.TrimStart('.') + "/") ||
            (!System.Text.RegularExpressions.Regex.IsMatch(binding.Name, @"^[!#$%&'*+.^_`|~0-9A-Za-z-]+$") || new[] { "Cookie", "Set-Cookie", "Host", "Content-Length", "Connection" }.Contains(binding.Name, StringComparer.OrdinalIgnoreCase))) throw new InvalidOperationException();
        var domains = auth.Headers.Keys.Where(k => k.Equals(binding.Domain, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (domains.Length > 1) throw new InvalidOperationException();
        var domain = domains.SingleOrDefault() ?? binding.Domain;
        if (!auth.Headers.TryGetValue(domain, out var headers)) auth.Headers[domain] = headers = new();
        var names = headers.Keys.Where(k => k.Equals(binding.Name, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (names.Length > 1) throw new InvalidOperationException();
        headers[names.SingleOrDefault() ?? binding.Name] = value;
    }
    internal static SourceAuth MergeCookies(PluginConfig config, Uri uri, SourceAuth login, SourceAuth current, IReadOnlyList<PluginAuthCookie> changes, bool allowNew)
    {
        var updated = PluginAuthCookieRefresh.MergeResponseCookies(config, uri, login, current, changes, allowNew) ?? current.Copy();
        foreach (var binding in config.GetPlatformAuthentication()?.Credentials.Values ?? Enumerable.Empty<PluginAuthCredentialBinding>())
        {
            if (binding.Kind != "cookie" || !uri.Host.MatchesDomain(binding.Domain) || !Approved(binding, uri)) continue;
            SameSelection(login, current, binding);
            var name = CookieName(current, binding);
            var patch = changes.LastOrDefault(c => c.Domain.Equals(binding.Domain, StringComparison.OrdinalIgnoreCase) && c.Name == name && c.Path == "/");
            if (patch == null) continue;
            Write(updated.Copy(), binding, "validation", config, login);
            if (patch.Value == null) CookieDomain(updated, binding.Domain).Remove(name);
            else Write(updated, binding, patch.Value, config, login);
        }
        return updated;
    }
    internal static bool Renewed(SourceAuth before, SourceAuth after) =>
        NewValues(before.CookieMap, after.CookieMap) || NewValues(before.Headers, after.Headers) ||
        after.Credentials.Any(p => !string.IsNullOrEmpty(p.Value) && before.Credentials.GetValueOrDefault(p.Key) != p.Value);
    private static bool NewValues(Dictionary<string, Dictionary<string, string>>? before, Dictionary<string, Dictionary<string, string>>? after) =>
        after?.Any(domain => domain.Value.Any(p => !string.IsNullOrEmpty(p.Value) &&
            (before == null || !before.TryGetValue(domain.Key, out var old) || old.GetValueOrDefault(p.Key) != p.Value))) == true;
    internal static IReadOnlyList<PluginAuthCookie> Cookies(Uri uri, HttpHeaders headers)
    {
        var result = new List<PluginAuthCookie>();
        foreach (var header in headers.Where(h => h.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase)))
        {
            var fields = header.Value.Split(';'); var equal = fields[0].IndexOf('=');
            if (equal <= 0) continue;
            var attributes = fields.Skip(1).Select(f => f.Trim().Split('=', 2)).GroupBy(p => p[0].ToLowerInvariant()).ToDictionary(g => g.Key, g => g.Last().Length > 1 ? g.Last()[1] : "");
            if (attributes.ContainsKey("partitioned")) continue;
            var domain = attributes.TryGetValue("domain", out var declared) ? "." + declared.TrimStart('.').ToLowerInvariant() : uri.Host;
            if (!uri.Host.MatchesDomain(domain)) continue;
            var value = fields[0].Substring(equal + 1).Trim();
            var expired = value.Length == 0 || (attributes.TryGetValue("max-age", out var age) && long.TryParse(age, out var seconds) && seconds <= 0) ||
                (!attributes.ContainsKey("max-age") && attributes.TryGetValue("expires", out var expiry) && DateTimeOffset.TryParse(expiry, out var until) && until <= DateTimeOffset.UtcNow);
            var path = attributes.GetValueOrDefault("path") ?? uri.AbsolutePath.Substring(0, Math.Max(0, uri.AbsolutePath.LastIndexOf('/')));
            double? expiresUnixSeconds = null;
            if (attributes.TryGetValue("max-age", out var maxAge) && long.TryParse(maxAge, out var maxAgeSeconds))
                expiresUnixSeconds = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + (double)maxAgeSeconds;
            else if (attributes.TryGetValue("expires", out var expires) && DateTimeOffset.TryParse(expires, out var expiresAt))
                expiresUnixSeconds = expiresAt.ToUnixTimeSeconds();
            var sameSite = attributes.GetValueOrDefault("samesite")?.ToLowerInvariant() switch
            { "none" => "None", "lax" => "Lax", "strict" => "Strict", _ => null };
            result.Add(new(domain, fields[0].Substring(0, equal).Trim(), expired ? null : value, path.Length == 0 ? "/" : path,
                Secure: attributes.ContainsKey("secure"), HttpOnly: attributes.ContainsKey("httponly"),
                ExpiresUnixSeconds: expiresUnixSeconds, SameSite: sameSite));
        }
        return result;
    }
}

public partial class PluginHttpClient
{
    public bool ExchangeAuth(PluginAuthExchangeOptions options, Func<System.Net.Http.HttpRequestMessage, int, System.Net.Http.HttpResponseMessage>? transport = null)
    {
        if (_plugin?.AuthRenewalClient == null) return RunAuthRenewal(() => ExchangeAuth(options, transport));
        if (!ReferenceEquals(_plugin.AuthRenewalClient, this)) return false;
        var stage = "credential resolution";
        var savedPending = _pendingRenewalAuth;
        try
        {
            if (_renewalFailed && _renewalUnauthorized && !_renewalRetryForbidden && _privateExchangesCompleted == 0)
                _renewalFailed = false;
            if (_renewalFailed || _renewalRetryForbidden) return false;
            if (!IsLoggedIn || new object?[] { options.Body, options.Json, options.Form }.Count(value => value != null) > 1 ||
                !Uri.TryCreate(options.Url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo != "" || uri.Fragment != "" ||
                !_plugin.Config.IsUrlAllowed(options.Url)) throw new InvalidOperationException();
            var descriptor = _plugin.Descriptor;
            var exchangeExpected = descriptor.AuthEncrypted;
            var auth = descriptor.GetAuth() ?? throw new InvalidOperationException();
            if (options.FollowRedirects && (options.Method != "GET" || options.Body != null || options.Json != null || options.Form != null ||
                !PluginAuthExchange.ApprovedRedirect(_plugin.Config, _auth, auth, uri))) throw new InvalidOperationException();
            var bindings = _plugin.Config.GetPlatformAuthentication()?.Credentials ?? new();
            var used = new Dictionary<string, string>();
            if (options.Headers.Keys.Any(k => k.Equals("Cookie", StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException();
            if (options.Body?.Contains("{{credential:", StringComparison.Ordinal) == true) throw new InvalidOperationException();
            // Form values follow the JSON string rule: literal text or exactly one credential marker.
            var body = options.Json != null ? PluginAuthExchange.Substitute(options.Json, auth, bindings, uri, used)?.ToJsonString()
                : options.Form != null ? string.Join("&", options.Form.Select(field =>
                    System.Net.WebUtility.UrlEncode(field.Key) + "=" + System.Net.WebUtility.UrlEncode(PluginAuthExchange.Resolve(field.Value, auth, bindings, uri, used))))
                : options.Body;
            if (options.Headers.Keys.Select(k => k.ToLowerInvariant()).Distinct().Count() != options.Headers.Count) throw new InvalidOperationException();
            var headers = new HttpHeaders(options.Headers.Select(p => new KeyValuePair<string, string>(p.Key, PluginAuthExchange.Resolve(p.Value, auth, bindings, uri, used))));
            if (headers.Any(h => h.Value.IndexOfAny(new[] {'\r', '\n'}) >= 0) || System.Text.Encoding.UTF8.GetByteCount(body ?? "") > 1024 * 1024) throw new InvalidOperationException();
            if (options.Json != null && !headers.Contains("Content-Type")) headers.Add("Content-Type", "application/json");
            if (options.Form != null && !headers.Contains("Content-Type")) headers.Add("Content-Type", "application/x-www-form-urlencoded");
            stage = "target approval";
            foreach (var (target, store) in options.Store)
            {
                if (!bindings.TryGetValue(target, out var binding) || !PluginAuthExchange.Approved(binding, uri)) throw new InvalidOperationException();
                if (store.ApplyTo is { } apply && (binding.Kind != "header" || !binding.Domain.Equals(apply.Domain, StringComparison.OrdinalIgnoreCase) || !binding.Name.Equals(apply.Header, StringComparison.OrdinalIgnoreCase))) throw new InvalidOperationException();
                if (store.FromJson.Count == 0 || store.FromJson.Count > 32 || store.Prefix.IndexOfAny(new[] {'\r', '\n', '\0'}) >= 0) throw new InvalidOperationException();
                PluginAuthExchange.Write(auth.Copy(), binding, "validation", _plugin.Config, _auth);
            }
            foreach (var name in used.Keys) PluginAuthExchange.SameSelection(_auth, auth, bindings[name]);
            foreach (var required in options.RequireCookieChanges)
            {
                var rule = _plugin.Config.GetPlatformAuthentication()?.CookieRefresh?.GetValueOrDefault(required.Domain);
                if (rule == null || string.IsNullOrEmpty(required.Name) || !rule.Cookies.Contains(required.Name) ||
                    !PluginAuthCookieRefresh.MatchesLogin(_auth, auth, required.Domain, rule)) throw new InvalidOperationException();
            }
            stage = "transport";
            var originalUri = uri;
            var batches = new List<(Uri Uri, IReadOnlyList<PluginAuthCookie> Cookies)>();
            Grayjay.Engine.Web.ManagedHttpClient.Response response;
            if (options.FollowRedirects) _pendingRenewalAuth = (savedPending ?? auth).Copy();
            for (var hop = 0; ; hop++)
            {
                if (options.FollowRedirects && !PluginAuthExchange.ApprovedRedirect(_plugin.Config, _auth, _pendingRenewalAuth!, uri)) throw new InvalidOperationException();
                foreach (var name in used.Keys)
                    if (!PluginAuthExchange.Approved(bindings[name], uri)) throw new InvalidOperationException();
                var hopHeaders = uri.GetLeftPart(UriPartial.Authority) == originalUri.GetLeftPart(UriPartial.Authority) ? headers :
                    new HttpHeaders(headers.Where(header => new[] { "Accept", "Accept-Language", "User-Agent" }.Contains(header.Key, StringComparer.OrdinalIgnoreCase) &&
                        !options.Headers[header.Key].Contains("{{credential:", StringComparison.Ordinal)));
                response = RequestAuthRenewal(options.Method, uri.AbsoluteUri, body, hopHeaders, true, transport,
                    options.AuthHeaders ?? DoApplyAuthHeaders, consumeCookies: false, allowRedirectResponse: options.FollowRedirects);
                if (_renewalRetryForbidden) return false;
                var hopCookies = DoApplyCookies && DoUpdateCookies ? PluginAuthExchange.Cookies(uri, response.Headers) : Array.Empty<PluginAuthCookie>();
                if (PluginAuthCookieRefresh.ChangesIdentity(_plugin.Config, uri, _auth, hopCookies)) throw new InvalidOperationException();
                batches.Add((uri, hopCookies));
                if (options.FollowRedirects && DoApplyCookies) StageRenewalResponseCookies(uri, response.Headers);
                if (!options.FollowRedirects || !PluginAuthExchange.IsRedirect(response.Code)) break;
                var locations = response.Headers.Where(header => header.Key.Equals("Location", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (hop >= 8 || locations.Length != 1 || !Uri.TryCreate(uri, locations[0].Value, out var next)) throw new InvalidOperationException();
                uri = next;
            }
            _pendingRenewalAuth = savedPending;
            if (!response.IsOk) return false;
            stage = "response validation";
            foreach (var target in options.Store.Keys)
                if (!PluginAuthExchange.Approved(bindings[target], uri)) throw new InvalidOperationException();
            var bytes = response.Body.AsBytes();
            using var json = options.Store.Count == 0 ? null : JsonDocument.Parse(bytes);
            var values = new Dictionary<string, string>();
            foreach (var (name, store) in options.Store)
            {
                var value = PluginAuthExchange.Field(json!.RootElement, store.FromJson);
                if (value == null) { if (store.Required) throw new InvalidOperationException(); continue; }
                values[name] = store.Prefix + value;
            }
            var cookies = batches.SelectMany(batch => batch.Cookies).ToArray();
            stage = "persistence";
            lock (descriptor.AuthRefreshLock)
            {
                if (!IsLoggedIn || options.FollowRedirects && descriptor.AuthEncrypted != exchangeExpected) throw new InvalidOperationException();
                var expected = descriptor.AuthEncrypted;
                var current = descriptor.GetAuth() ?? throw new InvalidOperationException();
                foreach (var (name, value) in used)
                {
                    PluginAuthExchange.SameSelection(_auth, current, bindings[name]);
                    if (PluginAuthExchange.Read(current, bindings[name]) != value) throw new InvalidOperationException();
                }
                var updated = current;
                foreach (var batch in batches)
                    updated = PendingRenewalCommitBase(updated, batch.Uri);
                foreach (var batch in batches)
                    updated = PluginAuthExchange.MergeCookies(_plugin.Config, batch.Uri, _auth, updated, batch.Cookies, DoAllowNewCookies);
                foreach (var (name, value) in values)
                {
                    PluginAuthExchange.Write(updated, bindings[name], value, _plugin.Config, _auth);
                }
                foreach (var required in options.RequireCookieChanges)
                    if (!updated.CookieMap.TryGetValue(required.Domain, out var jar) || !jar.TryGetValue(required.Name, out var issued) || string.IsNullOrEmpty(issued) ||
                        cookies.LastOrDefault(cookie => cookie.Domain == required.Domain && cookie.Name == required.Name && cookie.Path == "/")?.Value != issued ||
                        current.CookieMap?.GetValueOrDefault(required.Domain)?.GetValueOrDefault(required.Name) == issued)
                        throw new InvalidOperationException();
                if (JsonSerializer.Serialize(current) == JsonSerializer.Serialize(updated)) return false;
                var renewed = PluginAuthExchange.Renewed(current, updated);
                if (!renewed || _renewalFailed || _renewalRetryForbidden || RenewalDeadlineExceeded) return false;
                if (!descriptor.TryRefreshAuth(expected, updated, () => { }, _authLoginGeneration)) throw new InvalidOperationException();
                if (_pendingRenewalAuth != null)
                {
                    foreach (var batch in batches)
                        foreach (var cookie in batch.Cookies.Where(cookie => cookie.Path == "/"))
                        {
                            if (!_pendingRenewalAuth.CookieMap.TryGetValue(cookie.Domain, out var jar)) _pendingRenewalAuth.CookieMap[cookie.Domain] = jar = new();
                            if (cookie.Value == null) jar.Remove(cookie.Name); else jar[cookie.Name] = cookie.Value;
                        }
                    foreach (var (domain, rule) in _plugin.Config.GetPlatformAuthentication().CookieRefresh)
                    {
                        if (!batches.Any(batch => batch.Uri.Host.MatchesDomain(domain)) || !updated.CookieMap.TryGetValue(domain, out var committedCookies)) continue;
                        if (!_pendingRenewalAuth.CookieMap.TryGetValue(domain, out var pendingCookies))
                            _pendingRenewalAuth.CookieMap[domain] = pendingCookies = new();
                        foreach (var name in rule.Cookies)
                            if (committedCookies.TryGetValue(name, out var value)) pendingCookies[name] = value;
                            else pendingCookies.Remove(name);
                    }
                    _pendingRenewalExpected = descriptor.AuthEncrypted;
                }
                foreach (var batch in batches) SyncStoredAuthCookies(batch.Uri);
                SyncStoredAuthHeaders();
                if (renewed) _privateExchangesCompleted++;
                PublishRenewedBrowserCookies(updated, cookies);
                return renewed;
            }
        }
        catch { _renewalFailed = _renewalRetryForbidden = true; Logger.Info<PluginHttpClient>($"Private authentication exchange [{_plugin.Config.ID}] failed during {stage}"); return false; }
        finally { _pendingRenewalAuth = savedPending; }
    }
    private void PublishRenewedBrowserCookies(SourceAuth updated, IReadOnlyList<PluginAuthCookie> changes)
    {
        var source = AuthCookieSource;
        var rules = _plugin.Config.GetPlatformAuthentication()?.CookieRefresh;
        if (source == null || rules == null || changes.Count == 0) return;
        if (_renewalDeadlineTicks - Stopwatch.GetTimestamp() < 2100L * Stopwatch.Frequency / 1000) return;
        var approved = changes.Where(c => rules.TryGetValue(c.Domain, out var rule) &&
            c.Path == "/" && rule.Cookies.Contains(c.Name)).ToArray();
        if (approved.Length == 0) return;
        var descriptor = _plugin.Descriptor;
        var committed = descriptor.AuthEncrypted;
        try
        {
            source.ApplyCookies(_plugin.Config, _auth, updated, approved,
                () => IsLoggedIn && descriptor.AuthEncrypted == committed);
        }
        catch { Logger.Info<PluginHttpClient>("Browser credential publication unavailable after native renewal"); }
    }

}
