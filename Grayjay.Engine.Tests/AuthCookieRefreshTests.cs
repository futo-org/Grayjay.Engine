using System.Net;
using System.Net.Http;
using System.Text.Json;
using Grayjay.Engine.Models;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class AuthCookieRefreshTests
{
    private IPluginEncryptionProvider _oldEncryption = null!;
    [TestInitialize] public void Initialize() { _oldEncryption = PluginDescriptor.Encryption; PluginDescriptor.Encryption = new Encryption(); }
    [TestCleanup] public void Cleanup() => PluginDescriptor.Encryption = _oldEncryption;
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }
    private const string DefaultCallback = "source.renewAuthentication = function() { return http.renewAuth({url:'https://accounts.example.com/renew',method:'POST',body:'platform-payload',authHeaders:false,headers:{'Content-Type':'application/json','Origin':'https://accounts.example.com'}}); };";
    private static GrayjayPlugin Create(bool refresh = true)
    {
        var config = new PluginConfig
        {
            ID = "cookie-refresh-test", Name = "Refresh test", Packages = new() { "Http" }, AllowUrls = new() { ".example.com", "cdn.other.com" },
            Authentication = new()
            {
                CookieRefresh = refresh ? new() { [".example.com"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "renewable", "secondary" } } } : null,
            }
        };
        var descriptor = new PluginDescriptor(config);
        descriptor.SetAuth(new SourceAuth
        {
            CookieMap = new() { [".example.com"] = new() { ["identity"] = "account-a", ["renewable"] = "old", ["unrelated"] = "saved" } },
            Headers = new() { [".example.com"] = new() { ["Authorization"] = "original-header" } }, UserAgent = "login-agent"
        });
        var plugin = new GrayjayPlugin(descriptor, DefaultCallback);
        plugin.Initialize();
        return plugin;
    }
    private static void Response(PluginHttpClient client, params string[] cookies) => client.ProcessRequest("POST", 200,
        new Uri("https://accounts.example.com/renew"), new HttpHeaders(cookies.Select(c => new KeyValuePair<string, string>("Set-Cookie", c))));
    private static string Cookies(PluginHttpClient client)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://www.example.com/player");
        client.BeforeRequest(request);
        Assert.AreEqual("original-header", request.Headers.GetValues("Authorization").Single());
        return request.Headers.GetValues("Cookie").Single();
    }
    private static HttpResponseMessage Renewed(HttpRequestMessage request)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
        response.Headers.TryAddWithoutValidation("Set-Cookie", "renewable=renewed; Domain=.example.com; Path=/; Secure; HttpOnly");
        return response;
    }

    [TestMethod] public void ApprovedResponseCookiesPersistWithoutLoginOrReloadAndReachExistingClients()
    {
        using var plugin = Create();
        var second = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth());
        int refreshes = 0, logins = 0;
        plugin.Descriptor.OnAuthRefreshed += () => refreshes++;
        plugin.Descriptor.OnAuthChanged += () => logins++;
        Response(plugin.HttpClientAuth, "unrelated=temporary; Domain=.example.com; Path=/", "renewable=new; Domain=.example.com; Path=/; HttpOnly");
        Assert.AreEqual(1, refreshes); Assert.AreEqual(0, logins);
        Assert.AreEqual("new", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        Assert.AreEqual("saved", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["unrelated"]);
        StringAssert.Contains(Cookies(second), "renewable=new");
        using var restarted = new GrayjayPlugin(JsonSerializer.Deserialize<PluginDescriptor>(JsonSerializer.Serialize(plugin.Descriptor))!, "");
        StringAssert.Contains(Cookies(restarted.HttpClientAuth), "renewable=new");
    }
    [TestMethod] public void StaleClientUnrelatedResponseCannotRollBackRenewedCredentials()
    {
        using var plugin = Create();
        var stale = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth());
        Response(plugin.HttpClientAuth, "renewable=new; Domain=.example.com; Path=/");
        Response(stale, "unrelated=temporary; Domain=.example.com; Path=/");
        StringAssert.Contains(Cookies(stale), "renewable=new");
        Assert.AreEqual("new", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void ExpiryPersistsAndStaleClientCannotResurrectDeletedCookie()
    {
        using var plugin = Create();
        var stale = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth());
        Response(plugin.HttpClientAuth, "renewable=old; Domain=.example.com; Path=/; Max-Age=0");
        Response(stale, "unrelated=temporary; Domain=.example.com; Path=/");
        Assert.IsFalse(Cookies(stale).Contains("renewable="));
        using var restarted = new GrayjayPlugin(plugin.Descriptor, "");
        Assert.IsFalse(Cookies(restarted.HttpClientAuth).Contains("renewable="));
    }
    [TestMethod] public void MultipleSetCookieValuesAndBothHttpResponsePathsPersist()
    {
        using var plugin = Create();
        using var response = Renewed(new HttpRequestMessage(HttpMethod.Get, "https://accounts.example.com/renew"));
        response.Headers.TryAddWithoutValidation("Set-Cookie", "secondary=two; Domain=.example.com; Path=/");
        plugin.HttpClientAuth.AfterRequest(response);
        Assert.AreEqual("renewed", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        Assert.AreEqual("two", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["secondary"]);
    }
    [TestMethod] public void DifferentAccountResponseCannotSwitchLiveOrStoredLogin()
    {
        using var plugin = Create();
        Response(plugin.HttpClientAuth, "identity=another-account; Domain=.example.com; Path=/", "renewable=another-token; Domain=.example.com; Path=/");
        StringAssert.Contains(Cookies(plugin.HttpClientAuth), "identity=account-a");
        StringAssert.Contains(Cookies(plugin.HttpClientAuth), "renewable=old");
        Assert.AreEqual("old", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void CookieScopeCannotBeBroadenedOrOverrideProtectedCredentials()
    {
        using var plugin = Create();
        Response(plugin.HttpClientAuth, "renewable=host-only; Path=/", "renewable=path-only; Domain=.example.com; Path=/api", "renewable=unrelated; Domain=.other.com; Path=/", "renewable=partitioned; Domain=.example.com; Path=/; Secure; Partitioned");
        StringAssert.Contains(Cookies(plugin.HttpClientAuth), "renewable=old");
        Assert.AreEqual("old", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void OptInAndUpdateApplyAndNewCookieFlagsAreRespected()
    {
        using var plugin = Create(false);
        Response(plugin.HttpClientAuth, "renewable=temporary; Domain=.example.com; Path=/");
        Assert.AreEqual("old", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        using var optedIn = Create();
        optedIn.HttpClientAuth.DoUpdateCookies = false;
        Response(optedIn.HttpClientAuth, "renewable=new; Domain=.example.com; Path=/");
        Assert.AreEqual("old", optedIn.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        optedIn.HttpClientAuth.DoUpdateCookies = true; optedIn.HttpClientAuth.DoAllowNewCookies = false;
        Response(optedIn.HttpClientAuth, "secondary=new; Domain=.example.com; Path=/");
        Assert.IsFalse(optedIn.Descriptor.GetAuth().CookieMap[".example.com"].ContainsKey("secondary"));
        optedIn.HttpClientAuth.DoApplyCookies = false;
        Response(optedIn.HttpClientAuth, "renewable=new; Domain=.example.com; Path=/");
        Assert.AreEqual("old", optedIn.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void CallbackRenewalExecutesHttpRequestWithoutBrowserOrPlayerAuthorization()
    {
        using var plugin = Create();
        var handler = new Handler(request =>
        {
            Assert.AreEqual(HttpMethod.Post, request.Method);
            Assert.AreEqual("platform-payload", request.Content!.ReadAsStringAsync().Result);
            Assert.AreEqual("application/json", request.Content.Headers.ContentType!.MediaType);
            StringAssert.Contains(request.Headers.GetValues("Cookie").Single(), "identity=account-a");
            Assert.IsFalse(request.Headers.Contains("Authorization"));
            Assert.IsFalse(request.Headers.Contains("x-goog-po-token"));
            return Renewed(request);
        });
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsTrue(client.RenewAuth()); Assert.AreEqual(1, handler.Calls);
        StringAssert.Contains(Cookies(client), "renewable=renewed");
    }
    [TestMethod] public void SynchronizingCaptchaOverlayCannotReplaceActiveRenewal()
    {
        using var plugin = Create();
        var handler = new Handler(Renewed);
        var captcha = new SourceCaptcha { CookieMap = new() { [".example.com"] = new() { ["renewable"] = "different-captcha-cookie" } } };
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), captcha, renewalHandler: handler);
        Assert.IsTrue(client.RenewAuth());
        Assert.AreEqual(1, handler.Calls, "Synchronizing existing cookies must not skip the private exchange");
        Assert.AreEqual("renewed", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void RenewalStartsFromCompleteSavedLoginWithoutReadingBrowserCookies()
    {
        using var plugin = Create();
        var previous = PluginHttpClient.AuthCookieSource;
        try
        {
            PluginHttpClient.AuthCookieSource = new CookieSource(() => throw new AssertFailedException("Active renewal must not read browser cookies"));
            var handler = new Handler(request =>
            {
                StringAssert.Contains(request.Headers.GetValues("Cookie").Single(), "unrelated=saved");
                return Renewed(request);
            });
            var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
            Response(client, "unrelated=; Domain=.example.com; Path=/; Max-Age=0");
            Assert.IsFalse(Cookies(client).Contains("unrelated="));
            Assert.IsTrue(client.RenewAuth());
            Assert.AreEqual(1, handler.Calls);
        }
        finally { PluginHttpClient.AuthCookieSource = previous; }
    }
    [TestMethod] public void Renewal200WithoutApprovedCookieChangeIsFailureAndDoesNotLoop()
    {
        using var plugin = Create();
        var handler = new Handler(_ => new HttpResponseMessage(HttpStatusCode.OK));
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsFalse(client.RenewAuth()); Assert.IsFalse(client.RenewAuth()); Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod] public void RenewalBackoffPersistsAcrossReloadAndPassiveHostSynchronizationStillWorks()
    {
        using var plugin = Create();
        var handler = new Handler(_ =>
        {
            var response = new HttpResponseMessage((HttpStatusCode)429);
            response.Headers.TryAddWithoutValidation("Retry-After", "1200"); return response;
        });
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsFalse(client.RenewAuth());
        var descriptor = JsonSerializer.Deserialize<PluginDescriptor>(JsonSerializer.Serialize(plugin.Descriptor))!;
        Assert.IsTrue(descriptor.AuthRenewalNotBefore > DateTimeOffset.UtcNow.AddMinutes(19));
        using var restarted = new GrayjayPlugin(descriptor, "");
        var next = new PluginHttpClient(restarted, descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsFalse(next.RenewAuth()); Assert.AreEqual(1, handler.Calls);
        Response(restarted.HttpClientAuth, "renewable=new; Domain=.example.com; Path=/");
        Assert.IsFalse(next.RenewAuth()); Assert.AreEqual(1, handler.Calls);
        StringAssert.Contains(Cookies(next), "renewable=new");
    }
    [TestMethod] public void LogoutDuringRenewalCannotResurrectCredentials()
    {
        using var plugin = Create();
        var handler = new Handler(request => { plugin.Descriptor.SetAuth(null); return Renewed(request); });
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsFalse(client.RenewAuth()); Assert.IsNull(plugin.Descriptor.GetAuth());
    }
    [TestMethod] public void RenewalRejectsAccountSwitchAndDoesNotRetryRedirects()
    {
        using var plugin = Create();
        var handler = new Handler(request =>
        {
            var response = Renewed(request); response.Headers.TryAddWithoutValidation("Set-Cookie", "identity=other; Domain=.example.com; Path=/"); return response;
        });
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Assert.IsFalse(client.RenewAuth());
        Assert.AreEqual("account-a", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["identity"]);
        using var other = Create();
        var redirect = new Handler(_ => new HttpResponseMessage(HttpStatusCode.Redirect));
        var otherClient = new PluginHttpClient(other, other.Descriptor.GetAuth(), renewalHandler: redirect);
        Assert.IsFalse(otherClient.RenewAuth()); Assert.AreEqual(1, redirect.Calls);
    }
    [TestMethod] public void RenewalRequiresAllowedHttpsAndRejectsCredentialOverrides()
    {
        foreach (var url in new[] { "http://accounts.example.com/renew", "https://forbidden.invalid/renew" })
        {
            using var plugin = Create();
            plugin.RawExecute("source.renewAuthentication = function() { http.POST(" + JsonSerializer.Serialize(url) + ", '', {}, true); };");
            var handler = new Handler(Renewed);
            Assert.IsFalse(new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler).RenewAuth());
            Assert.AreEqual(0, handler.Calls);
        }
        using var bad = Create();
        bad.RawExecute("source.renewAuthentication = function() { return http.renewAuth({url:'https://accounts.example.com/renew',body:'',authHeaders:false,headers:{Cookie:'identity=other'}}); };");
        var blocked = new Handler(Renewed);
        Assert.IsFalse(new PluginHttpClient(bad, bad.Descriptor.GetAuth(), renewalHandler: blocked).RenewAuth());
        Assert.AreEqual(0, blocked.Calls);
    }
    [TestMethod] public void RequestModifierUsesPersistedCookieAndDeduplicatesStaleHeaders()
    {
        using var plugin = Create(); Response(plugin.HttpClientAuth, "renewable=new; Domain=.example.com; Path=/");
        var headers = new HttpHeaders(new Dictionary<string, string> { ["Cookie"] = "renewable=old; extra=value" });
        plugin.HttpClientAuth.ApplyHeaders(new Uri("https://www.example.com/player"), headers, true);
        Assert.AreEqual(1, headers["Cookie"]!.Split(';').Count(p => p.Trim().StartsWith("renewable=")));
        StringAssert.Contains(headers["Cookie"], "renewable=new");
    }
    [TestMethod] public void SynchronizingDeletionDoesNotCountAsSuccessfulRenewal()
    {
        using var plugin = Create();
        var handler = new Handler(Renewed);
        var client = new PluginHttpClient(plugin, plugin.Descriptor.GetAuth(), renewalHandler: handler);
        Response(plugin.HttpClientAuth, "renewable=; Domain=.example.com; Path=/; Max-Age=0");
        Assert.IsTrue(client.RenewAuth());
        Assert.AreEqual(1, handler.Calls);
        StringAssert.Contains(Cookies(client), "renewable=renewed");
    }
    [TestMethod] public void LastResponseCookieWinsWithoutPersistingAnEarlierDuplicate()
    {
        using var plugin = Create();
        Response(plugin.HttpClientAuth, "renewable=intermediate; Domain=.example.com; Path=/", "renewable=old; Domain=.example.com; Path=/");
        Assert.AreEqual("old", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        StringAssert.Contains(Cookies(plugin.HttpClientAuth), "renewable=old");
    }

    [TestMethod] public void OlderLoginWithoutCapturedUserAgentUsesDeclaredLoginAgentForRenewal()
    {
        using var plugin = Create();
        var auth = plugin.Descriptor.GetAuth(); auth.UserAgent = null; plugin.Descriptor.SetAuth(auth);
        plugin.Config.Authentication.UserAgent = "platform-login-agent";
        var handler = new Handler(request =>
        {
            Assert.AreEqual("platform-login-agent", request.Headers.GetValues("User-Agent").Single());
            return Renewed(request);
        });
        Assert.IsTrue(new PluginHttpClient(plugin, auth, renewalHandler: handler).RenewAuth());
    }

    [TestMethod] public void PluginBridgeReturnsOnlyBooleanAndKeepsNativeCredentialStatePrivate()
    {
        using var baseline = Create();
        var descriptor = baseline.Descriptor;
        var handler = new Handler(Renewed);
        var authClient = new PluginHttpClient(null!, descriptor.GetAuth(), renewalHandler: handler);
        using var plugin = new GrayjayPlugin(descriptor, DefaultCallback, clientAuth: authClient);
        plugin.Initialize();
        var result = (string)plugin.RawEvaluate(@"JSON.stringify({
            value: bridge.renewAuth(),
            client: typeof bridge._clientAuth,
            descriptor: typeof bridge.Descriptor,
            cookieGetter: typeof bridge.getCookies
        })");
        using var data = JsonDocument.Parse(result);
        Assert.AreEqual(JsonValueKind.True, data.RootElement.GetProperty("value").ValueKind);
        Assert.AreEqual("undefined", data.RootElement.GetProperty("client").GetString());
        Assert.AreEqual("undefined", data.RootElement.GetProperty("descriptor").GetString());
        Assert.AreEqual("undefined", data.RootElement.GetProperty("cookieGetter").GetString());
        Assert.IsFalse(result.Contains("account-a") || result.Contains("renewed") || result.Contains("original-header"));
    }
    private sealed class CookieSource(Func<SourceAuth> read) : IPluginAuthCookieSource
    {
        public SourceAuth ReadCookies(IReadOnlyCollection<string> domains) => read();
    }

}
