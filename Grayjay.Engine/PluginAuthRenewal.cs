using System.Diagnostics;
using System.Collections.Generic;
using Microsoft.ClearScript.JavaScript;
using System;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Net;
using System.Text;
using Grayjay.Engine.Models;
using Grayjay.Engine.Web;

namespace Grayjay.Engine;

public partial class PluginHttpClient
{
    public bool HasAuthentication => _auth != null;
    private CancellationTokenSource? _renewalTimeout;
    private bool _renewalFailed;
    private int _renewalThread;
    private long _renewalDeadlineTicks;
    private int _privateExchangesCompleted;
    private SourceAuth? _pendingRenewalAuth;
    private string? _pendingRenewalExpected;
    private Dictionary<string, Dictionary<string, string>>? _renewalObservedSource;
    private bool _renewalUnauthorized;
    private bool _renewalRetryForbidden;
    private int _renewalRequestCount;
    internal bool RenewalDeadlineExceeded => _renewalTimeout?.IsCancellationRequested == true;

    public bool RenewAuth() => RunAuthRenewal(() => _plugin.InvokeAuthRenewalCallback(), requireCallback: true);

    private bool RunAuthRenewal(Func<bool> callback, bool requireCallback = false)
    {
        var descriptor = _plugin?.Descriptor;
        Logger.Info<PluginHttpClient>($"Authentication renewal requested [{_plugin?.Config.ID}]");
        if (!IsLoggedIn || descriptor == null || _plugin.AuthRenewalClient != null) return false;
        lock (descriptor.AuthRenewalLock)
        {
            try
            {
                if (requireCallback && !_plugin.HasAuthRenewalCallback) return false;
                SyncStoredAuthHeaders();
                var expected = descriptor.AuthEncrypted;
                var before = descriptor.GetAuth();
                if (before == null || DateTimeOffset.UtcNow < descriptor.AuthRenewalNotBefore)
                {
                    Logger.Info<PluginHttpClient>("Authentication renewal deferred or login missing");
                    return false;
                }
                if (!descriptor.TryRefreshAuth(expected, null, () =>
                {
                    if (!DoApplyCookies || !DoUpdateCookies || before.CookieMap == null) return;
                    lock (_currentCookieMap)
                        foreach (var (domain, cookies) in before.CookieMap)
                        {
                            if (!_currentCookieMap.TryGetValue(domain, out var target))
                                _currentCookieMap[domain] = target = new();
                            foreach (var (name, value) in cookies) target[name] = value;
                        }
                }, _authLoginGeneration)) return false;
                descriptor.DeferAuthRenewal(TimeSpan.FromMinutes(1));
                _renewalThread = Environment.CurrentManagedThreadId;
                _renewalDeadlineTicks = Stopwatch.GetTimestamp() + 10 * Stopwatch.Frequency;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                _renewalTimeout = timeout;
                _plugin.AuthRenewalClient = this;
                _renewalRequestCount = 0;
                var config = _plugin.Config.GetPlatformAuthentication();
                var cookieOnly = DoApplyCookies && DoUpdateCookies && before.CookieMap != null &&
                    config?.CookieRefresh?.Count > 0 && config.Credentials.Count == 0;
                var candidate = cookieOnly ? ReadRenewalCookieCandidate(before) : null;
                var usedCandidate = candidate != null;
                for (var attempt = 0; attempt < 2; attempt++)
                {
                    if (!IsLoggedIn || descriptor.AuthEncrypted != expected || timeout.IsCancellationRequested) return false;
                    _pendingRenewalAuth = cookieOnly ? (candidate ?? before).Copy() : null;
                    _pendingRenewalExpected = cookieOnly ? expected : null;
                    _renewalFailed = false;
                    _renewalUnauthorized = false;
                    _renewalRetryForbidden = false;
                    _privateExchangesCompleted = 0;
                    Logger.Info<PluginHttpClient>($"Authentication renewal attempt [{_plugin.Config.ID}] source={(usedCandidate ? "browser candidate" : "stored login")}");
                    bool completed;
                    try { completed = callback(); }
                    catch (Exception ex)
                    {
                        _renewalFailed = _renewalRetryForbidden = true;
                        Logger.Info<PluginHttpClient>($"Authentication renewal callback failed ({ex.GetType().Name})");
                        completed = false;
                    }
                    var success = completed && !_renewalFailed && _privateExchangesCompleted > 0 && !timeout.IsCancellationRequested && IsLoggedIn;
                    Logger.Info<PluginHttpClient>($"Authentication renewal callback completed: result={completed}, failed={_renewalFailed}, exchanges={_privateExchangesCompleted}, timedOut={timeout.IsCancellationRequested}, loggedIn={IsLoggedIn}");
                    if (success) return true;
                    if (attempt != 0 || !cookieOnly || !_renewalUnauthorized || _renewalRetryForbidden ||
                        _privateExchangesCompleted != 0 || !IsLoggedIn || timeout.IsCancellationRequested || descriptor.AuthEncrypted != expected) return false;
                    if (usedCandidate)
                    {
                        candidate = null;
                        usedCandidate = false;
                    }
                    else
                    {
                        candidate = ReadRenewalCookieCandidate(before);
                        if (candidate == null) return false;
                        usedCandidate = true;
                    }
                }
                return false;
            }
            catch (Exception ex)
            {
                Logger.Info<PluginHttpClient>($"Authentication renewal failed ({ex.GetType().Name})");
                return false;
            }
            finally
            {
                _plugin.AuthRenewalClient = null;
                _renewalTimeout = null;
                _pendingRenewalAuth = null;
                _pendingRenewalExpected = null;
                _renewalObservedSource = null;
            }
        }
    }

    private SourceAuth? ReadRenewalCookieCandidate(SourceAuth current)
    {
        var rules = _plugin.Config.GetPlatformAuthentication()?.CookieRefresh;
        if (rules == null || AuthCookieSource == null || !DoAllowNewCookies) return null;
        try
        {
            var snapshot = AuthCookieSource.ReadCookies(rules.Keys.ToArray());
            if (snapshot == null) return null;
            var updated = current.Copy();
            if (_renewalObservedSource != null)
                updated.CookieSourceSeen = _renewalObservedSource.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value));
            foreach (var domain in rules.Keys)
            {
                var host = new[] { domain.TrimStart('.') }.Concat(_plugin.Config.AllowUrls.Select(h => h.TrimStart('.')))
                    .FirstOrDefault(h => h.MatchesDomain(domain) && _plugin.Config.IsUrlAllowed("https://" + h + "/"));
                if (host == null) continue;
                updated = PluginAuthCookieRefresh.MergeCookieSource(_plugin.Config, new Uri("https://" + host + "/"), _auth, updated, snapshot, out _) ?? updated;
            }
            _renewalObservedSource = updated.CookieSourceSeen.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value));
            return PluginAuthExchange.Renewed(current, updated) ? updated : null;
        }
        catch { return null; }
    }

    private void StageRenewalResponseCookies(Uri uri, HttpHeaders headers)
    {
        var changes = PluginAuthExchange.Cookies(uri, headers);
        if (PluginAuthCookieRefresh.ChangesIdentity(_plugin.Config, uri, _auth, changes)) throw new InvalidOperationException();
        if (!DoUpdateCookies) return;
        var rules = _plugin.Config.GetPlatformAuthentication()?.CookieRefresh;
        foreach (var cookie in changes.Where(c => c.Path == "/"))
        {
            var protectedName = rules?.Any(p => uri.Host.MatchesDomain(p.Key) &&
                (p.Value.IdentityCookies.Contains(cookie.Name) || p.Value.Cookies.Contains(cookie.Name))) == true;
            if (protectedName && rules?.Any(p => p.Key.Equals(cookie.Domain, StringComparison.OrdinalIgnoreCase) &&
                (p.Value.IdentityCookies.Contains(cookie.Name) || p.Value.Cookies.Contains(cookie.Name))) != true) continue;
            if (!_pendingRenewalAuth!.CookieMap.TryGetValue(cookie.Domain, out var jar))
                _pendingRenewalAuth.CookieMap[cookie.Domain] = jar = new();
            if (cookie.Value == null) jar.Remove(cookie.Name);
            else if (DoAllowNewCookies || jar.ContainsKey(cookie.Name)) jar[cookie.Name] = cookie.Value;
        }
    }

    private SourceAuth PendingRenewalCommitBase(SourceAuth current, Uri uri)
    {
        if (_pendingRenewalAuth == null) return current;
        if (_plugin.Descriptor.AuthEncrypted != _pendingRenewalExpected) throw new InvalidOperationException();
        var changes = new List<PluginAuthCookie>();
        foreach (var (domain, rule) in _plugin.Config.GetPlatformAuthentication().CookieRefresh)
        {
            if (!uri.Host.MatchesDomain(domain) || !PluginAuthCookieRefresh.MatchesLogin(_auth, current, domain, rule)) continue;
            var pending = _pendingRenewalAuth.CookieMap.GetValueOrDefault(domain);
            foreach (var name in rule.Cookies)
                changes.Add(new(domain, name, pending?.GetValueOrDefault(name)));
        }
        var updated = PluginAuthCookieRefresh.MergeResponseCookies(_plugin.Config, uri, _auth, current, changes, DoAllowNewCookies) ?? current.Copy();
        if (_renewalObservedSource != null)
            foreach (var (domain, checkpoint) in _renewalObservedSource)
                if (uri.Host.MatchesDomain(domain)) updated.CookieSourceSeen[domain] = new(checkpoint);
        return updated;
    }

    internal ManagedHttpClient.Response RequestAuthRenewal(string method, string url, object? body, HttpHeaders headers, bool authenticated, Func<HttpRequestMessage, int, HttpResponseMessage>? transport = null, bool authHeaders = true, bool consumeCookies = true, bool allowRedirectResponse = false)
    {
        try
        {
            if (_renewalTimeout == null || _renewalFailed || RenewalDeadlineExceeded || !IsLoggedIn || ++_renewalRequestCount > 12 ||
                _renewalThread != Environment.CurrentManagedThreadId ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
                !_plugin.Config.IsUrlAllowed(url) ||
                (method != "GET" && method != "POST") || (method == "GET" && body != null))
                throw new InvalidOperationException();
            headers ??= new();
            if (headers.Any(h => new[] { "Host", "Content-Length" }.Contains(h.Key, StringComparer.OrdinalIgnoreCase)))
                throw new InvalidOperationException();
            if (authenticated && _pendingRenewalAuth == null) SyncStoredAuthCookies(uri);
            using var request = new HttpRequestMessage(new HttpMethod(method), uri)
            { Version = HttpVersion.Version11, VersionPolicy = HttpVersionPolicy.RequestVersionOrHigher };
            if (method == "POST") request.Content = body switch
            {
                null => new ByteArrayContent(Array.Empty<byte>()),
                string text => new StringContent(text, Encoding.UTF8),
                byte[] bytes => new ByteArrayContent(bytes),
                ITypedArray array => new ByteArrayContent(array.ArrayBuffer.GetBytes()),
                Newtonsoft.Json.Linq.JArray array => new ByteArrayContent(array.Select(v => (byte)(int)v).ToArray()),
                _ => throw new InvalidOperationException()
            };
            foreach (var (name, value) in headers)
            {
                if (name.StartsWith("Content-", StringComparison.OrdinalIgnoreCase) && request.Content != null)
                {
                    request.Content.Headers.Remove(name);
                    request.Content.Headers.TryAddWithoutValidation(name, value);
                }
                else request.Headers.TryAddWithoutValidation(name, value);
            }
            if (!request.Headers.Contains("User-Agent")) request.Headers.TryAddWithoutValidation("User-Agent", _auth.UserAgent ?? _plugin.Config.GetPlatformAuthentication()?.UserAgent ?? UserAgent);
            if (authenticated && authHeaders)
                foreach (var header in CurrentAuthHeaders().Where(p => uri.Host.MatchesDomain(p.Key)).SelectMany(p => p.Value))
                {
                    request.Headers.Remove(header.Key);
                    request.Headers.TryAddWithoutValidation(header.Key, header.Value);
                }
            if (authenticated && DoApplyCookies)
                lock (_currentCookieMap)
                {
                    var cookies = request.Headers.TryGetValues("Cookie", out var existing) ? ParseCookies(existing) : new Dictionary<string, string>();
                    var jar = _pendingRenewalAuth?.CookieMap ?? _currentCookieMap;
                    foreach (var cookie in jar.Where(p => uri.Host.MatchesDomain(p.Key)).SelectMany(p => p.Value)) cookies[cookie.Key] = cookie.Value;
                    request.Headers.Remove("Cookie");
                    if (cookies.Count != 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(p => p.Key + "=" + p.Value)));
                }
            using var client = _renewalHandler == null
                ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.All })
                : new HttpClient(_renewalHandler, disposeHandler: false);
            var remaining = (int)Math.Max(0, 1000 * (_renewalDeadlineTicks - Stopwatch.GetTimestamp()) / Stopwatch.Frequency);
            if (remaining <= 0) throw new InvalidOperationException();
            using var response = transport != null && _renewalHandler == null
                ? transport(request, remaining)
                : client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _renewalTimeout.Token).GetAwaiter().GetResult();
            Logger.Info<PluginHttpClient>($"Authentication renewal [{_plugin.Config.ID}] returned HTTP {(int)response.StatusCode}");
            var redirect = allowRedirectResponse && PluginAuthExchange.IsRedirect((int)response.StatusCode);
            _renewalUnauthorized |= response.StatusCode == HttpStatusCode.Unauthorized;
            _renewalRetryForbidden |= !response.IsSuccessStatusCode && !redirect && response.StatusCode != HttpStatusCode.Unauthorized;
            if (response.Headers.RetryAfter != null || (int)response.StatusCode == 429 || (int)response.StatusCode == 503)
            {
                _renewalRetryForbidden = true;
                var retry = response.Headers.RetryAfter;
                _plugin.Descriptor.DeferAuthRenewal(retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : TimeSpan.FromMinutes((int)response.StatusCode == 429 ? 10 : 1)));
            }
            _renewalFailed |= !response.IsSuccessStatusCode && !redirect;
            if (consumeCookies && authenticated && response.IsSuccessStatusCode)
            {
                if (_pendingRenewalAuth != null) StageRenewalResponseCookies(uri, new HttpHeaders(response.Headers));
                else if (!ProcessResponseCookies(method, (int)response.StatusCode, uri, new HttpHeaders(response.Headers)))
                    throw new InvalidOperationException();
            }
            if (!IsLoggedIn) throw new InvalidOperationException();
            using var stream = response.Content.ReadAsStream(_renewalTimeout.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[4096];
            int count;
            while ((count = stream.ReadAsync(chunk.AsMemory(), _renewalTimeout.Token).GetAwaiter().GetResult()) > 0)
            {
                if (buffer.Length + count > 1024 * 1024) throw new InvalidOperationException();
                buffer.Write(chunk, 0, count);
            }
            var responseHeaders = new HttpHeaders(response.Headers);
            responseHeaders.MergeIfAbsentFrom(new HttpHeaders(response.Content.Headers));
            return new ManagedHttpClient.Response { Code = (int)response.StatusCode, Url = url,
                Headers = responseHeaders, Body = new ManagedHttpClient.ResponseContent(new MemoryStream(buffer.ToArray())) };
        }
        catch
        {
            _renewalFailed = _renewalRetryForbidden = true;
            throw new InvalidOperationException("Authentication renewal request failed");
        }
    }
}
