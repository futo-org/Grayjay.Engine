using Grayjay.Engine.Packages;
using Microsoft.ClearScript.JavaScript;
using System.Net.Sockets;
using System.Net;
using System.Text.Json;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class AuthRenewalCallbackTests
{
    private IPluginEncryptionProvider _encryption = null!;
    [TestInitialize] public void Setup() { _encryption = PluginDescriptor.Encryption; PluginDescriptor.Encryption = new Encryption(); }
    [TestCleanup] public void Cleanup() => PluginDescriptor.Encryption = _encryption;
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        { Calls++; return Task.FromResult(respond(request)); }
    }
    private static GrayjayPlugin Create(string code, Handler handler, bool ordinaryAuth = false)
    {
        var descriptor = new PluginDescriptor(new PluginConfig
        {
            ID = "callback-test", Name = "Callback test", Packages = new() { "Http", "HttpImp" }, AllowUrls = new() { ".example.com" }, AllowAllHttpHeaderAccess = true,
            Authentication = new() { CookieRefresh = new() { [".example.com"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "renewable", "secondary" } } } }
        });
        descriptor.SetAuth(new SourceAuth { CookieMap = new() { [".example.com"] = new() { ["identity"] = "private-account", ["renewable"] = "private-old-cookie" } },
            Headers = new() { [".example.com"] = new() { ["Authorization"] = "private-player-header" } } });
        if (ordinaryAuth)
        {
            descriptor.Config.AllowUrls.Add("127.0.0.1");
            var auth = descriptor.GetAuth();
            auth.Headers["127.0.0.1"] = new() { ["Authorization"] = "private-ordinary-header" };
            auth.CookieMap["127.0.0.1"] = new() { ["session"] = "ordinary-cookie" };
            descriptor.SetAuth(auth);
        }
        var authClient = new PluginHttpClient(null!, descriptor.GetAuth(), renewalHandler: handler);
        var plugin = new GrayjayPlugin(descriptor, code, clientAuth: authClient);
        plugin.Initialize();
        return plugin;
    }
    private static HttpResponseMessage Reply(string body = "", int status = 200, params string[] cookies)
    {
        var response = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        foreach (var cookie in cookies) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return response;
    }
    [TestMethod] public void RealV8CallbackUsesOrdinaryHttpAndImpersonatedHttpWithoutExposingCredentials()
    {
        var handler = new Handler(request =>
        {
            Assert.IsFalse(request.Headers.Contains("Authorization"));
            StringAssert.Contains(request.Headers.GetValues("Cookie").Single(), "identity=private-account");
            if (request.Method == HttpMethod.Get) return Reply("{\"challenge\":\"protocol-value\"}", 200, "secondary=private-prep-cookie; Domain=.example.com; Path=/; Secure; HttpOnly");
            StringAssert.Contains(request.Headers.GetValues("Cookie").Single(), "secondary=private-prep-cookie");
            Assert.AreEqual("[null,\"protocol-value\",1]", request.Content!.ReadAsStringAsync().Result);
            return Reply("{}", 200, "renewable=private-renewed-cookie; Domain=.example.com; Path=/; Secure; HttpOnly");
        });
        using var plugin = Create("""
            source.renewAuthentication = function() {
                const prep = http.getDefaultClient(true).request('GET', 'https://accounts.example.com/prepare', {}, false, {authHeaders:false});
                globalThis.visiblePreparation = JSON.stringify(prep.headers);
                const response = httpimp.renewAuth({url:'https://accounts.example.com/renew',body:JSON.stringify([null, JSON.parse(prep.body).challenge, 1]),authHeaders:false,headers:{'Content-Type':'application/json'}});
                globalThis.visibleRenewal = JSON.stringify({value:response,type:typeof response});
                return response;
            };
            """, handler);
        Assert.AreEqual("function", plugin.RawEvaluate("typeof bridge.renewAuth"));
        Assert.AreEqual(true, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(2, handler.Calls);
        var visible = (string)plugin.RawEvaluate("JSON.stringify({prep:visiblePreparation,post:visibleRenewal,cookies:typeof http.getCookies,native:typeof http.getDefaultClient(true)._client})");
        Assert.IsFalse(visible.Contains("private-") || visible.Contains("set-cookie", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual("private-renewed-cookie", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
        Assert.AreEqual("private-player-header", plugin.Descriptor.GetAuth().Headers[".example.com"]["Authorization"]);
    }
    [TestMethod] public void CallbackReturnValueCannotDeclareSuccessAndMissingCallbackMakesNoRequests()
    {
        foreach (var script in new[] { "", "source.renewAuthentication = function() { return true; };", "source.renewAuthentication = function() { return Promise.resolve(true); };" })
        {
            var handler = new Handler(_ => throw new AssertFailedException("Unexpected request"));
            using var plugin = Create(script, handler);
            Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
            Assert.AreEqual(0, handler.Calls);
        }
    }
    private sealed class ObservedCookieSource : IPluginAuthCookieSource
    {
        public int Reads;
        public SourceAuth? ReadCookies(IReadOnlyCollection<string> domains) { Reads++; return null; }
    }
    [TestMethod] public void MissingOrNonFunctionCallbackLeavesAuthenticationAndBackoffUntouched()
    {
        var previous = PluginHttpClient.AuthCookieSource;
        var source = new ObservedCookieSource();
        PluginHttpClient.AuthCookieSource = source;
        try
        {
            foreach (var script in new[] { "", "source.renewAuthentication = undefined;", "source.renewAuthentication = null;", "source.renewAuthentication = false;", "source.renewAuthentication = {};" })
            {
                var handler = new Handler(_ => throw new AssertFailedException("Unexpected request"));
                using var plugin = Create(script, handler);
                var encrypted = plugin.Descriptor.AuthEncrypted;
                var backoff = plugin.Descriptor.AuthRenewalNotBefore;
                Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
                Assert.AreEqual(true, plugin.RawEvaluate("bridge.isLoggedIn()"));
                Assert.AreEqual(encrypted, plugin.Descriptor.AuthEncrypted);
                Assert.AreEqual(backoff, plugin.Descriptor.AuthRenewalNotBefore);
                Assert.AreEqual(0, handler.Calls);
                Assert.AreEqual(0, source.Reads);
            }
        }
        finally { PluginHttpClient.AuthCookieSource = previous; }
    }
    [TestMethod] public void NestedRenewalIsRejectedAndSuccessfulRenewalPreservesMinimumAttemptSpacing()
    {
        var handler = new Handler(_ => Reply("", 200, "renewable=new; Domain=.example.com; Path=/"));
        using var plugin = Create("source.renewAuthentication = function() { if (bridge.renewAuth()) throw new Error('recursive renewal'); return http.renewAuth({url:'https://accounts.example.com/renew',body:'',authHeaders:false}); };", handler);
        Assert.AreEqual(true, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls);
        Assert.IsTrue(plugin.Descriptor.AuthRenewalNotBefore > DateTimeOffset.UtcNow);
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls);
    }
    [TestMethod] public void RateLimitStopsRemainingCallbackRequestsAndPersistsRetryAfter()
    {
        var handler = new Handler(_ => { var reply = Reply("", 429); reply.Headers.TryAddWithoutValidation("Retry-After", "1200"); return reply; });
        using var plugin = Create("source.renewAuthentication = function() { http.GET('https://accounts.example.com/prepare', {}, true); try { http.POST('https://accounts.example.com/renew', '', {}, true); } catch (_) {} };", handler);
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls);
        Assert.IsTrue(plugin.Descriptor.AuthRenewalNotBefore > DateTimeOffset.UtcNow.AddMinutes(19));
    }
    [TestMethod] public void AccountChangeDuringPreparationCannotTriggerPostOrReplaceLogin()
    {
        var handler = new Handler(_ => Reply("{}", 200, "identity=other; Domain=.example.com; Path=/", "renewable=other-session; Domain=.example.com; Path=/"));
        using var plugin = Create("source.renewAuthentication = function() { http.GET('https://accounts.example.com/prepare', {}, true); http.POST('https://accounts.example.com/renew', '', {}, true); };", handler);
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls);
        Assert.AreEqual("private-account", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["identity"]);
    }
    [TestMethod] public void PreparationCookieUpdatesDoNotCountWhenCallbackAborts()
    {
        var handler = new Handler(_ => Reply("unexpected-page", 200, "secondary=preparation-only; Domain=.example.com; Path=/"));
        using var plugin = Create("source.renewAuthentication = function() { http.GET('https://accounts.example.com/prepare', {}, true); return false; };", handler);
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual(1, handler.Calls);
        Assert.AreEqual("private-old-cookie", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }
    [TestMethod] public void NewLoginWithSameIdentityDuringGetInvalidatesTheCallbackBeforePost()
    {
        GrayjayPlugin plugin = null!;
        var handler = new Handler(_ =>
        {
            var nextLogin = plugin.Descriptor.GetAuth();
            nextLogin.CookieMap[".example.com"]["renewable"] = "new-login-cookie";
            plugin.Descriptor.SetAuth(nextLogin);
            return Reply("{}", 200, "secondary=old-request-update; Domain=.example.com; Path=/");
        });
        using (plugin = Create("source.renewAuthentication = function() { http.GET('https://accounts.example.com/prepare', {}, true); return http.renewAuth({url:'https://accounts.example.com/renew',body:'',authHeaders:false}); };", handler))
        {
            Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
            Assert.AreEqual(1, handler.Calls);
            Assert.AreEqual("new-login-cookie", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
            Assert.IsFalse(plugin.Descriptor.GetAuth().CookieMap[".example.com"].ContainsKey("secondary"));
        }
    }
    [TestMethod] public void DefaultDeadlineStopsJavascriptLoopAndEngineRemainsUsable()
    {
        var handler = new Handler(_ => throw new AssertFailedException("Unexpected request"));
        using var plugin = Create("source.renewAuthentication = function() { while (true) {} };", handler);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.AreEqual(false, plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(15));
        Assert.AreEqual(4, Convert.ToInt32(plugin.RawEvaluate("2 + 2")));
    }

    [TestMethod] public void OrdinaryRequestsRetainStoredHeadersAndOptOutIsExplicitPerRequest()
    {
        var headers = new List<bool>();
        var handler = new Handler(request => {
            headers.Add(request.Headers.Contains("Authorization"));
            return request.Method == HttpMethod.Post ? Reply("{}",200,"renewable=new; Domain=.example.com; Path=/") : Reply("{}");
        });
        using var plugin = Create("""
            source.renewAuthentication = function() {
                http.GET('https://accounts.example.com/prepare', {}, true);
                http.GET('https://accounts.example.com/prepare', {}, true, false, {authHeaders:false});
                return http.renewAuth({url:'https://accounts.example.com/renew',authHeaders:false,body:''});
            };
            """, handler);
        Assert.AreEqual(true,plugin.RawEvaluate("bridge.renewAuth()"));
        CollectionAssert.AreEqual(new[]{true,false,false},headers.ToArray());
        using var request=new HttpRequestMessage(HttpMethod.Get,"https://www.example.com/player");plugin.HttpClientAuth.BeforeRequest(request);
        Assert.AreEqual("private-player-header",request.Headers.GetValues("Authorization").Single());
    }

    [DataTestMethod]
    [DataRow("http", false)]
    [DataRow("http", true)]
    [DataRow("httpimp", false)]
    [DataRow("httpimp", true)]
    [Timeout(15000)]
    public void OrdinaryAsyncRequestOverlapsSynchronousRenewalWithoutSharingItsTransaction(string api, bool bytes)
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var port = ((IPEndPoint)socket.LocalEndpoint).Port;
        using var arrived = new ManualResetEventSlim();
        var serve = Task.Run(async () =>
        {
            using var connection = await socket.AcceptTcpClientAsync();
            using var stream = connection.GetStream();
            using var reader = new StreamReader(stream, leaveOpen: true);
            var request = new List<string>();
            string? line;
            while (!string.IsNullOrEmpty(line = await reader.ReadLineAsync())) request.Add(line);
            arrived.Set();
            Assert.IsFalse(request.Any(h => h.StartsWith("Authorization:", StringComparison.OrdinalIgnoreCase)));
            StringAssert.Contains(string.Join("\n", request), "session=ordinary-cookie");
            var response = System.Text.Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Length: 2\r\nContent-Type: text/plain\r\nX-Private: private-response\r\nSet-Cookie: hidden=private-response; Path=/\r\nConnection: close\r\n\r\nOK");
            await stream.WriteAsync(response);
        });
        var handler = new Handler(_ =>
        {
            Assert.IsTrue(arrived.Wait(TimeSpan.FromSeconds(5)), "Ordinary async HTTP must reach its own transport during renewal");
            return Reply("", 200, "renewable=private-renewed-cookie; Domain=.example.com; Path=/; Secure; HttpOnly");
        });
        using var plugin = Create($$$"""
            source.renewAuthentication = function() {
                globalThis.ordinary = {{{api}}}.getDefaultClient(true).GETAsync('http://127.0.0.1:{{{port}}}/ordinary', {}, {{{bytes.ToString().ToLowerInvariant()}}}, {authHeaders:false});
                return http.renewAuth({url:'https://accounts.example.com/renew', body:'', authHeaders:false});
            };
            """, handler, ordinaryAuth: true);
        var promise = (IJavaScriptObject)plugin.RawEvaluate("(async function() { const renewed = bridge.renewAuth(); const r = await ordinary; return JSON.stringify({renewed,code:r.code,body:typeof r.body === 'string' ? r.body : String.fromCharCode(...new Uint8Array(r.body)),privateHeader:r.headers['X-Private'] || r.headers['x-private'] || null,cookieHeader:r.headers['Set-Cookie'] || r.headers['set-cookie'] || null}); })()");
        var result = (string)promise.ToV8ValueObjectBlocking(plugin.Config);
        serve.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
        using var data = JsonDocument.Parse(result);
        Assert.IsTrue(data.RootElement.GetProperty("renewed").GetBoolean());
        Assert.AreEqual(200, data.RootElement.GetProperty("code").GetInt32());
        Assert.AreEqual("OK", data.RootElement.GetProperty("body").GetString());
        Assert.AreEqual(JsonValueKind.Null, data.RootElement.GetProperty("privateHeader").ValueKind);
        Assert.AreEqual(JsonValueKind.Null, data.RootElement.GetProperty("cookieHeader").ValueKind);
        Assert.IsFalse(result.Contains("private-") || result.Contains("set-cookie", StringComparison.OrdinalIgnoreCase));
        Assert.AreEqual(1, handler.Calls);
        Assert.AreEqual("private-renewed-cookie", plugin.Descriptor.GetAuth().CookieMap[".example.com"]["renewable"]);
    }

}
