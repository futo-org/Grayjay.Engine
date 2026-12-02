using System.Net;
using System.Text;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class PrivateAuthRedirectTests
{
    private IPluginEncryptionProvider _old = null!;
    [TestInitialize] public void Setup() { _old = PluginDescriptor.Encryption; PluginDescriptor.Encryption = new Encryption(); }
    [TestCleanup] public void Cleanup() => PluginDescriptor.Encryption = _old;
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return Task.FromResult(respond(request)); }
    }
    private static HttpResponseMessage Reply(int status = 200, string? location = null, params string[] cookies)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent("private-response-secret") };
        if (location != null) response.Headers.TryAddWithoutValidation("Location", location);
        foreach (var cookie in cookies) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return response;
    }
    private static GrayjayPlugin Create(Handler handler, string fields = "", string backend = "http", string preparation = "", Action<PluginDescriptor>? customize = null)
    {
        var config = new PluginConfig
        {
            ID = "private-redirect", Packages = new() { "Http", "HttpImp" }, AllowUrls = new() { ".example.com", ".service.test", "evil.test" },
            Authentication = new()
            {
                CookieRefresh = new()
                {
                    [".example.com"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "timed" } },
                    [".service.test"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "timed" } }
                }
            }
        };
        var descriptor = new PluginDescriptor(config);
        descriptor.SetAuth(new SourceAuth
        {
            CookieMap = new()
            {
                [".example.com"] = new() { ["identity"] = "account-a", ["timed"] = "old-a" },
                [".service.test"] = new() { ["identity"] = "account-b", ["timed"] = "old-b" }
            },
            Headers = new() { ["accounts.example.com"] = new() { ["Authorization"] = "stored-origin-secret" } }
        });
        customize?.Invoke(descriptor);
        var script = "source.renewAuthentication=function(){" + preparation + " const result=" + backend + ".renewAuth({url:'https://accounts.example.com/start',method:'GET',followRedirects:true,authHeaders:false," + fields + "}); globalThis.visible=JSON.stringify({result}); return result;};";
        var client = new PluginHttpClient(null!, descriptor.GetAuth(), renewalHandler: handler);
        var plugin = new GrayjayPlugin(descriptor, script, clientAuth: client); plugin.Initialize(); return plugin;
    }
    private static string CookieHeader(HttpRequestMessage request) => request.Headers.TryGetValues("Cookie", out var values) ? string.Join(";", values) : "";

    [DataTestMethod, DataRow("http"), DataRow("httpimp")]
    public void RedirectsStagePrivateCookiesAcrossDomainsAndCommitApprovedChangesOnce(string backend)
    {
        var count = 0;
        var handler = new Handler(request =>
        {
            count++;
            Assert.AreEqual("public-agent", request.Headers.GetValues("User-Agent").Single());
            Assert.AreEqual("public-accept", request.Headers.GetValues("Accept").Single());
            Assert.AreEqual("public-lang", request.Headers.GetValues("Accept-Language").Single());
            if (count == 1)
            {
                Assert.AreEqual("explicit-origin-secret", request.Headers.GetValues("Authorization").Single());
                Assert.IsTrue(CookieHeader(request).Contains("timed=old-a"));
                return Reply(302, "https://accounts.service.test/continue?ticket=private-redirect-secret", "timed=new-a; Domain=.example.com; Path=/; Secure; HttpOnly");
            }
            Assert.IsFalse(request.Headers.Contains("Authorization"));
            Assert.IsFalse(request.Headers.Contains("Referer"));
            Assert.IsFalse(CookieHeader(request).Contains("account-a"));
            if (count == 2) return Reply(303, "/done", "timed=new-b; Domain=.service.test; Path=/; Secure; HttpOnly", "protocol=private-protocol-secret; Path=/; Secure; HttpOnly");
            Assert.IsTrue(CookieHeader(request).Contains("timed=new-b"));
            Assert.IsTrue(CookieHeader(request).Contains("protocol=private-protocol-secret"));
            return Reply();
        });
        using var plugin = Create(handler, "headers:{Authorization:'explicit-origin-secret','User-Agent':'public-agent',Accept:'public-accept','Accept-Language':'public-lang',Referer:'https://accounts.example.com/private-origin'},requireCookieChanges:[{domain:'.example.com',name:'timed'}],", backend);
        var refreshed = 0; var loggedIn = 0;
        plugin.Descriptor.OnAuthRefreshed += () => refreshed++; plugin.Descriptor.OnAuthChanged += () => loggedIn++;
        Assert.AreEqual(true, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(3, handler.Calls);
        var auth = plugin.Descriptor.GetAuth();
        Assert.AreEqual("new-a", auth.CookieMap[".example.com"]["timed"]);
        Assert.AreEqual("new-b", auth.CookieMap[".service.test"]["timed"]);
        Assert.IsFalse(auth.CookieMap.ContainsKey("accounts.service.test"));
        Assert.AreEqual(1, refreshed); Assert.AreEqual(0, loggedIn);
        var visible = (string)plugin.RawEvaluate("visible");
        Assert.IsFalse(visible.Contains("private-"));
    }

    [DataTestMethod]
    [DataRow("http://accounts.service.test/done")]
    [DataRow("https://accounts.service.test:444/done")]
    [DataRow("https://user@accounts.service.test/done")]
    [DataRow("https://accounts.service.test/done#secret")]
    [DataRow("https://evil.test/done?ticket=private")]
    [DataRow("https://unlisted.test/done")]
    public void UnsafeOrMerelyAllowlistedDestinationsAbortBeforeSendingAndRollBack(string location)
    {
        var handler = new Handler(_ => Reply(302, location, "timed=uncommitted; Domain=.example.com; Path=/; Secure; HttpOnly"));
        using var plugin = Create(handler); var before = plugin.Descriptor.AuthEncrypted;
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls); Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [DataTestMethod]
    [DataRow("identity")]
    [DataRow("required-missing")]
    [DataRow("required-unchanged")]
    [DataRow("required-deleted")]
    [DataRow("terminal-failure")]
    [DataRow("rate-limit")]
    [DataRow("network")]
    [DataRow("logout")]
    public void FailedChainsPersistNoIntermediateCredentials(string scenario)
    {
        GrayjayPlugin? plugin = null; var count = 0;
        var handler = new Handler(_ =>
        {
            if (++count == 1)
                return Reply(302, "/done", scenario == "identity" ? "identity=other-account; Domain=.example.com; Path=/" :
                    scenario == "required-missing" ? "protocol=temporary; Path=/" :
                    scenario == "required-unchanged" ? "timed=old-a; Domain=.example.com; Path=/" :
                    scenario == "required-deleted" ? "timed=; Domain=.example.com; Path=/; Max-Age=0" : "timed=new-a; Domain=.example.com; Path=/");
            if (scenario == "network") throw new HttpRequestException("private-network-secret");
            if (scenario == "logout") plugin!.Descriptor.SetAuth(null!);
            return Reply(scenario == "terminal-failure" ? 401 : scenario == "rate-limit" ? 429 : 200);
        });
        using (plugin = Create(handler, "requireCookieChanges:[{domain:'.example.com',name:'timed'}],"))
        {
            var before = plugin.Descriptor.AuthEncrypted;
            Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
            Assert.AreEqual(scenario == "logout" ? null : before, plugin.Descriptor.AuthEncrypted);
            Assert.IsTrue(handler.Calls <= 2);
        }
    }

    [TestMethod]
    public void Preparation401CanRecoverThroughPrivateExchange()
    {
        var handler = new Handler(request => request.RequestUri!.AbsolutePath == "/prepare" ? Reply(401) :
            Reply(200, null, "timed=new-a; Domain=.example.com; Path=/; Secure; HttpOnly"));
        using var plugin = Create(handler, "requireCookieChanges:[{domain:'.example.com',name:'timed'}],", preparation: "http.GET('https://accounts.example.com/prepare',{},true,false,{authHeaders:false});");
        Assert.AreEqual(true, plugin.RawEvaluate("bridge.renewAuth()")); Assert.AreEqual(2, handler.Calls);
    }

    [TestMethod]
    public void Preparation429CannotBeRecoveredOrRetried()
    {
        var handler = new Handler(_ => Reply(429));
        using var plugin = Create(handler, preparation: "http.GET('https://accounts.example.com/prepare',{},true,false,{authHeaders:false});");
        var before = plugin.Descriptor.AuthEncrypted;
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls); Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [TestMethod]
    public void RedirectCountHasHardBoundAndRollsBack()
    {
        var handler = new Handler(_ => Reply(302, "/loop", "timed=new-a; Domain=.example.com; Path=/"));
        using var plugin = Create(handler); var before = plugin.Descriptor.AuthEncrypted;
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(9, handler.Calls); Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [TestMethod]
    public void RedirectsAreOptInAndOnlyAllowGetWithoutABody()
    {
        var handler = new Handler(_ => Reply(302, "/done", "timed=new-a; Domain=.example.com; Path=/"));
        using var plugin = Create(handler);
        Assert.IsFalse(plugin.HttpClientAuth.ExchangeAuth(new() { Url = "https://accounts.example.com/start", Method = "GET" }));
        Assert.AreEqual(1, handler.Calls);
        using var post = Create(handler);
        Assert.IsFalse(post.HttpClientAuth.ExchangeAuth(new() { Url = "https://accounts.example.com/start", Method = "POST", FollowRedirects = true }));
        Assert.AreEqual(1, handler.Calls);
    }

    [TestMethod]
    public void CredentialReferencesRequireApprovalForEveryRedirectDestination()
    {
        var handler = new Handler(_ => Reply(302, "https://accounts.service.test/done"));
        using var plugin = Create(handler, "headers:{'X-Private':'{{credential:private}}'},", customize: descriptor =>
        {
            descriptor.Config.Authentication.Credentials["private"] = new()
                { Kind = "secret", Name = "refresh", ExchangeUrls = new() { "https://accounts.example.com/start" } };
            var auth = descriptor.GetAuth(); auth.Credentials["refresh"] = "private-reference-secret"; descriptor.SetAuth(auth);
        });
        var before = plugin.Descriptor.AuthEncrypted;
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls); Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
        Assert.IsFalse(((string)plugin.RawEvaluate("visible")).Contains("private-reference-secret"));
    }

    [TestMethod]
    public void TotalCallbackHttpRequestsAreBoundedAcrossPreparationAndExchange()
    {
        var handler = new Handler(_ => Reply());
        using var plugin = Create(handler, preparation: "for(let i=0;i<12;i++) http.GET('https://accounts.example.com/prepare',{},true);");
        var before = plugin.Descriptor.AuthEncrypted;
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(12, handler.Calls); Assert.AreEqual(before, plugin.Descriptor.AuthEncrypted);
    }

    [TestMethod]
    public void SameAccountNewLoginDuringRedirectCannotBeOverwritten()
    {
        GrayjayPlugin? plugin = null; var count = 0;
        var handler = new Handler(_ =>
        {
            if (++count == 1) return Reply(302, "/done", "timed=uncommitted; Domain=.example.com; Path=/");
            var current = plugin!.Descriptor.GetAuth(); current.CookieMap[".example.com"]["timed"] = "new-login-value";
            plugin.Descriptor.SetAuth(current); return Reply();
        });
        using (plugin = Create(handler))
        {
            Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
            Assert.AreEqual("new-login-value", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["timed"]);
            Assert.AreEqual(2, handler.Calls);
        }
    }
}
