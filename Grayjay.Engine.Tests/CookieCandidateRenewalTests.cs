using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Grayjay.Engine.Web;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class CookieCandidateRenewalTests
{
    private IPluginEncryptionProvider _encryption = null!;
    private IPluginAuthCookieSource? _source;
    [TestInitialize] public void Setup()
    {
        _encryption = PluginDescriptor.Encryption;
        _source = PluginHttpClient.AuthCookieSource;
        PluginDescriptor.Encryption = new Encryption();
    }
    [TestCleanup] public void Cleanup()
    {
        PluginDescriptor.Encryption = _encryption;
        PluginHttpClient.AuthCookieSource = _source;
    }
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
    private sealed class Source(Func<SourceAuth?> read) : IPluginAuthCookieSource
    {
        public int Reads;
        public Action<SourceAuth, IReadOnlyList<PluginAuthCookie>, Func<bool>>? Publish;
        public bool ApplyCookies(PluginConfig config, SourceAuth login, SourceAuth updated, IReadOnlyList<PluginAuthCookie> changes, Func<bool> isCurrent)
        { Publish?.Invoke(updated, changes, isCurrent); return true; }
        public SourceAuth? ReadCookies(IReadOnlyCollection<string> domains) { Reads++; return read(); }
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return Task.FromResult(respond(request)); }
    }
    private const string Callback = "source.renewAuthentication=function(){globalThis.attempts=(globalThis.attempts||0)+1;const result=http.renewAuth({url:'https://accounts.example.com/renew',body:'protocol',authHeaders:false});globalThis.visible=JSON.stringify({result,type:typeof result});return result;};";
    private static SourceAuth Auth(string cookie = "private-native", string? identity = "account-a") => new()
    {
        CookieMap = new() { [".example.com"] = identity == null ? new() { ["session"] = cookie } :
            new() { ["identity"] = identity, ["session"] = cookie, ["unrelated"] = "private-unrelated" } },
        Headers = new() { [".example.com"] = new() { ["Authorization"] = "private-header" } }
    };
    private static GrayjayPlugin Create(Handler handler, string script = Callback)
    {
        var descriptor = new PluginDescriptor(new PluginConfig
        {
            ID = "cookie-candidate-test", Name = "Cookie candidate test", AllowUrls = new() { ".example.com" }, Packages = new() { "Http", "HttpImp" },
            AllowAllHttpHeaderAccess = true,
            Authentication = new() { CookieRefresh = new() { [".example.com"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "session", "preparation" } } } }
        });
        descriptor.SetAuth(Auth());
        var client = new PluginHttpClient(null!, descriptor.GetAuth(), renewalHandler: handler);
        var plugin = new GrayjayPlugin(descriptor, script, clientAuth: client);
        plugin.Initialize();
        return plugin;
    }
    private static HttpResponseMessage Reply(int status = 200, string body = "{}", params string[] cookies)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        foreach (var cookie in cookies) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return response;
    }
    private static string Cookies(HttpRequestMessage request) => request.Headers.GetValues("Cookie").Single();
    private static string Session(GrayjayPlugin plugin) => plugin.Descriptor.GetAuth().CookieMap[".example.com"]["session"];
    private static bool Renew(GrayjayPlugin plugin) => (bool)plugin.RawEvaluate("bridge.renewAuth()");

    [DataTestMethod, DataRow("http"), DataRow("httpimp")] public void BrowserCandidateIsPrivateAndCommitsOnlyAfterPrivateExchangeSuccess(string backend)
    {
        var browser = Auth("private-browser");
        browser.CookieMap[".example.com"]["unrelated"] = "browser-unrelated";
        browser.Headers[".example.com"]["Authorization"] = "browser-header";
        PluginHttpClient.AuthCookieSource = new Source(() => browser);
        GrayjayPlugin plugin = null!;
        var handler = new Handler(request =>
        {
            Assert.AreEqual("private-native", Session(plugin));
            StringAssert.Contains(Cookies(request), "session=private-browser");
            StringAssert.Contains(Cookies(request), "unrelated=private-unrelated");
            Assert.IsFalse(request.Headers.Contains("Authorization"));
            return Reply();
        });
        using (plugin = Create(handler, Callback.Replace("http.renewAuth", backend + ".renewAuth")))
        {
            Assert.IsTrue(Renew(plugin)); Assert.AreEqual(1, handler.Calls);
            Assert.AreEqual("private-browser", Session(plugin));
            Assert.AreEqual("private-header", plugin.Descriptor.GetAuth().Headers[".example.com"]["Authorization"]);
            Assert.AreEqual("private-unrelated", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["unrelated"]);
            var visible = (string)plugin.RawEvaluate("visible");
            Assert.IsFalse(visible.Contains("private-") || visible.Contains("browser-header"));
        }
    }

    [TestMethod] public void RejectedBrowserCandidateRetriesNativeOnceAndPersistsOnlyItsCheckpoint()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser-old"));
        int calls = 0;
        var handler = new Handler(request =>
        {
            calls++;
            StringAssert.Contains(Cookies(request), calls == 1 ? "session=private-browser-old" : "session=private-native");
            return calls == 1 ? Reply(401) : Reply(200, "{}", "session=private-native-renewed; Domain=.example.com; Path=/; Secure; HttpOnly");
        });
        using var plugin = Create(handler);
        Assert.IsTrue(Renew(plugin)); Assert.AreEqual(2, handler.Calls);
        Assert.AreEqual(2, Convert.ToInt32(plugin.RawEvaluate("attempts")));
        Assert.AreEqual("private-native-renewed", Session(plugin));
        Assert.AreEqual(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("private-browser-old"))),
            plugin.Descriptor.GetAuth().CookieSourceSeen[".example.com"]["session"]);
    }

    [TestMethod] public void NativeUnauthorizedCanUseBrowserThatRotatedDuringTheRequest()
    {
        var browser = Auth();
        var source = new Source(() => browser); PluginHttpClient.AuthCookieSource = source;
        int calls = 0;
        var handler = new Handler(request =>
        {
            calls++;
            if (calls == 1) { browser = Auth("private-browser-current"); return Reply(401); }
            StringAssert.Contains(Cookies(request), "session=private-browser-current");
            return Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly");
        });
        using var plugin = Create(handler);
        Assert.IsTrue(Renew(plugin)); Assert.AreEqual(2, handler.Calls); Assert.AreEqual(2, source.Reads);
        Assert.AreEqual("private-final", Session(plugin));
    }

    [TestMethod] public void SignedOutDifferentAccountAndSeenBrowserSnapshotsAreIgnored()
    {
        foreach (var kind in new[] { "signed-out", "other-account", "seen" })
        {
            var browser = Auth("private-browser", kind == "signed-out" ? null : kind == "other-account" ? "account-b" : "account-a");
            PluginHttpClient.AuthCookieSource = new Source(() => browser);
            var handler = new Handler(request =>
            {
                StringAssert.Contains(Cookies(request), "session=private-native");
                return Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly");
            });
            using var plugin = Create(handler);
            if (kind == "seen")
            {
                var auth = plugin.Descriptor.GetAuth();
                auth.CookieSourceSeen[".example.com"] = new() { ["session"] = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("private-browser"))) };
                plugin.Descriptor.SetAuth(auth);
                using var reloaded = new GrayjayPlugin(plugin.Descriptor, Callback, clientAuth: new PluginHttpClient(null!, auth, renewalHandler: handler));
                reloaded.Initialize(); Assert.IsTrue(Renew(reloaded));
            }
            else Assert.IsTrue(Renew(plugin));
            Assert.AreEqual(1, handler.Calls);
        }
    }

    [TestMethod] public void BothUnauthorizedAttemptsStopWithoutPersistingCandidateOrPreparation()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser"));
        var handler = new Handler(_ => Reply(401));
        using var plugin = Create(handler); var before = plugin.Descriptor.AuthEncrypted;
        Assert.IsFalse(Renew(plugin)); Assert.AreEqual(2, handler.Calls);
        Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [TestMethod] public void RateLimitRetryAfterNetworkAndSecurityErrorsNeverFallback()
    {
        foreach (var kind in new[] { "429", "503", "retry-after", "network", "identity", "parse" })
        {
            PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser"));
            var handler = new Handler(_ =>
            {
                if (kind == "network") throw new HttpRequestException("private-secret-error");
                var response = kind switch {
                    "429" => Reply(429), "503" => Reply(503),
                    "identity" => Reply(200, "{}", "identity=account-b; Domain=.example.com; Path=/"),
                    "parse" => Reply(200, "not-json"), _ => Reply(401)
                };
                if (kind == "retry-after") response.Headers.TryAddWithoutValidation("Retry-After", "600");
                return response;
            });
            var script = kind == "parse" ? "source.renewAuthentication=function(){const p=http.GET('https://accounts.example.com/prepare',{},true);JSON.parse(p.body);return false;};" : Callback;
            using var plugin = Create(handler, script); var before = plugin.Descriptor.AuthEncrypted;
            Assert.IsFalse(Renew(plugin), kind); Assert.AreEqual(1, handler.Calls, kind);
            Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted, kind);
        }
    }

    [TestMethod] public void LogoutDuringCandidateExchangeCannotResurrectCredentials()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser"));
        GrayjayPlugin plugin = null!;
        var handler = new Handler(_ => { plugin.Descriptor.SetAuth(null); return Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly"); });
        using (plugin = Create(handler))
        { Assert.IsFalse(Renew(plugin)); Assert.IsNull(plugin.Descriptor.GetAuth()); Assert.AreEqual(1, handler.Calls); }
    }

    [TestMethod] public void CandidatePreparationCookiesRemainPendingAndAreDiscardedBeforeNativeFallback()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser"));
        int posts = 0;
        GrayjayPlugin plugin = null!;
        var handler = new Handler(request =>
        {
            Assert.AreEqual("private-native", Session(plugin));
            Assert.IsFalse(plugin.Descriptor.GetAuth().CookieMap[".example.com"].ContainsKey("preparation"));
            if (request.Method == HttpMethod.Get)
            {
                var candidate = Cookies(request).Contains("session=private-browser");
                return Reply(200, "{\"challenge\":1}", "preparation=" + (candidate ? "private-candidate-prep" : "private-native-prep") + "; Domain=.example.com; Path=/; Secure; HttpOnly");
            }
            posts++;
            StringAssert.Contains(Cookies(request), posts == 1 ? "preparation=private-candidate-prep" : "preparation=private-native-prep");
            return posts == 1 ? Reply(401) : Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly");
        });
        const string script = "source.renewAuthentication=function(){const p=http.GET('https://accounts.example.com/prepare',{},true,false,{authHeaders:false});globalThis.visible=JSON.stringify({headers:p.headers,body:p.body});return http.renewAuth({url:'https://accounts.example.com/renew',body:JSON.stringify(JSON.parse(p.body)),authHeaders:false});};";
        using (plugin = Create(handler, script))
        {
            Assert.IsTrue(Renew(plugin)); Assert.AreEqual(4, handler.Calls);
            Assert.AreEqual("private-final", Session(plugin));
            Assert.AreEqual("private-native-prep", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["preparation"]);
            Assert.IsFalse(((string)plugin.RawEvaluate("visible")).Contains("private-") );
        }
    }
    [TestMethod] public void NativeUnauthorizedWithoutNewBrowserCredentialsDoesNotRetry()
    {
        var source = new Source(() => Auth()); PluginHttpClient.AuthCookieSource = source;
        var handler = new Handler(_ => Reply(401));
        using var plugin = Create(handler);
        Assert.IsFalse(Renew(plugin)); Assert.AreEqual(1, handler.Calls); Assert.AreEqual(2, source.Reads);
        Assert.AreEqual("private-native", Session(plugin));
    }

    [TestMethod] public void PendingPreparationDoesNotPersistWhenPrivateExchangeHasNoCredentialUpdate()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth());
        var handler = new Handler(request => request.Method == HttpMethod.Get
            ? Reply(200, "{}", "session=; Domain=.example.com; Path=/; Max-Age=0; Secure; HttpOnly") : Reply());
        using var plugin = Create(handler, "source.renewAuthentication=function(){http.GET('https://accounts.example.com/prepare',{},true);return http.renewAuth({url:'https://accounts.example.com/renew',body:'',authHeaders:false});};");
        var before = plugin.Descriptor.AuthEncrypted;
        Assert.IsFalse(Renew(plugin)); Assert.AreEqual(2, handler.Calls);
        Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [TestMethod] public void SuccessfulPrivateExchangePublishesOnlyApprovedCookieMetadataAfterCommit()
    {
        var source = new Source(() => Auth("private-browser")); PluginHttpClient.AuthCookieSource = source;
        var published = false;
        source.Publish = (updated, changes, isCurrent) =>
        {
            Assert.IsTrue(isCurrent());
            Assert.AreEqual("private-final", updated.CookieMap[".example.com"]["session"]);
            var cookie = changes.Single();
            Assert.AreEqual("session", cookie.Name); Assert.IsTrue(cookie.Secure && cookie.HttpOnly);
            Assert.AreEqual("None", cookie.SameSite);
            Assert.IsTrue(cookie.ExpiresUnixSeconds > DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 590);
            published = true;
        };
        var handler = new Handler(_ => Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly; SameSite=None; Max-Age=600", "unrelated=do-not-publish; Domain=.example.com; Path=/; Secure; HttpOnly"));
        using var plugin = Create(handler);
        Assert.IsTrue(Renew(plugin)); Assert.IsTrue(published); Assert.AreEqual("private-final", Session(plugin));
    }

    [TestMethod] public void BrowserPublicationFailureDoesNotInvalidatePersistedNativeRenewal()
    {
        var source = new Source(() => Auth("private-browser")); PluginHttpClient.AuthCookieSource = source;
        source.Publish = (_, _, _) => throw new InvalidOperationException("private-cookie-error");
        var handler = new Handler(_ => Reply(200, "{}", "session=private-final; Domain=.example.com; Path=/; Secure; HttpOnly"));
        using var plugin = Create(handler);
        Assert.IsTrue(Renew(plugin)); Assert.AreEqual("private-final", Session(plugin));
    }

    [TestMethod] public void PendingPreparationCannotOverrideIdentityWithAHostOnlyCookie()
    {
        PluginHttpClient.AuthCookieSource = new Source(() => Auth("private-browser"));
        var handler = new Handler(request =>
        {
            StringAssert.Contains(Cookies(request), "identity=account-a");
            Assert.IsFalse(Cookies(request).Contains("account-b"));
            return request.Method == HttpMethod.Get
                ? Reply(200, "{}", "identity=account-b; Path=/; Secure; HttpOnly") : Reply();
        });
        using var plugin = Create(handler, "source.renewAuthentication=function(){http.GET('https://accounts.example.com/prepare',{},true);return http.renewAuth({url:'https://accounts.example.com/renew',body:'',authHeaders:false});};");
        Assert.IsTrue(Renew(plugin)); Assert.AreEqual(2, handler.Calls);
        Assert.AreEqual("account-a", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["identity"]);
    }

}
