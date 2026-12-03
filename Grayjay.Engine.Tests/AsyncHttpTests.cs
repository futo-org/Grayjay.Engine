using Grayjay.Engine.Exceptions;
using Grayjay.Engine.Packages;
using Microsoft.ClearScript.JavaScript;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Grayjay.Engine.Tests;

[TestClass]
public class AsyncHttpTests
{
    private sealed class LocalServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _accept;
        private readonly ConcurrentBag<Task> _requests = new();
        public TaskCompletionSource<bool> Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Arrivals;
        public string Url { get; }

        public LocalServer()
        {
            var socket = new TcpListener(IPAddress.Loopback, 0);
            socket.Start();
            int port = ((IPEndPoint)socket.LocalEndpoint).Port;
            socket.Stop();
            Url = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(Url + "/");
            _listener.Start();
            _accept = Task.Run(async () =>
            {
                try
                {
                    while (_listener.IsListening)
                    {
                        var context = await _listener.GetContextAsync();
                        _requests.Add(Respond(context));
                    }
                }
                catch (HttpListenerException) { }
                catch (ObjectDisposedException) { }
            });
        }

        private async Task Respond(HttpListenerContext context)
        {
            try
            {
                string path = context.Request.Url!.AbsolutePath;
                if (path.StartsWith("/gate"))
                {
                    Interlocked.Increment(ref Arrivals);
                    await Release.Task;
                }
                byte[] body;
                if (path == "/bytes")
                    body = new byte[] { 0, 128, 255 };
                else if (path == "/echo")
                {
                    using var buffer = new MemoryStream();
                    await context.Request.InputStream.CopyToAsync(buffer);
                    body = buffer.ToArray();
                }
                else if (path == "/headers")
                    body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
                    {
                        custom = context.Request.Headers["X-Test"],
                        auth = context.Request.Headers["X-Auth"],
                        cookie = context.Request.Headers["Cookie"]
                    }));
                else
                    body = Encoding.UTF8.GetBytes(path);
                context.Response.StatusCode = path == "/status" ? 503 : 200;
                context.Response.Headers["X-Private"] = "secret";
                context.Response.ContentType = "application/octet-stream";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
            }
            catch (HttpListenerException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) when (!_listener.IsListening) { }
            finally { context.Response.Close(); }
        }

        public void Dispose()
        {
            Release.TrySetResult(true);
            _listener.Close();
            _accept.GetAwaiter().GetResult();
            Task.WhenAll(_requests).GetAwaiter().GetResult();
        }
    }

    private static GrayjayPlugin CreatePlugin(string script = "source.enable = function() {};", bool allowHeaders = true)
    {
        var config = new PluginConfig
        {
            ID = Guid.NewGuid().ToString(), Name = "Async HTTP test",
            Packages = new() { "Http", "HttpImp" }, AllowUrls = new() { "127.0.0.1" },
            AllowAllHttpHeaderAccess = allowHeaders
        };
        var auth = new SourceAuth
        {
            Headers = new() { ["127.0.0.1"] = new() { ["X-Auth"] = "authenticated" } },
            CookieMap = new() { ["127.0.0.1"] = new() { ["session"] = "test" } }
        };
        var plugin = new GrayjayPlugin(new PluginDescriptor(config), script, clientAuth: new PluginHttpClient(null!, auth));
        plugin.Initialize();
        return plugin;
    }

    private static object Await(GrayjayPlugin plugin, string script)
    {
        var result = plugin.RawEvaluate(script);
        Assert.IsInstanceOfType(result, typeof(IJavaScriptObject));
        Assert.AreEqual(JavaScriptObjectKind.Promise, ((IJavaScriptObject)result).Kind);
        return ((IJavaScriptObject)result).ToV8ValueObjectBlocking(plugin.Config);
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void RequestsRunConcurrentlyAndLeaveV8Available(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        var promise = (IJavaScriptObject)plugin.RawEvaluate($"Promise.all([{api}.GETAsync('{server.Url}/gate/1'), {api}.GETAsync('{server.Url}/gate/2')]).then(r => r.map(x => x.body).join(','))");
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref server.Arrivals) == 2, 5000), "Both transfers must start before either completes");
            Assert.AreEqual(42, (int)plugin.RawEvaluate("21 * 2"));
        }
        finally { server.Release.TrySetResult(true); }
        Assert.AreEqual("/gate/1,/gate/2", promise.ToV8ValueObjectBlocking(plugin.Config));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void SupportsBodiesBytesClientMethodsAndBatchOrdering(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        string url = server.Url;
        Assert.AreEqual("hello", Await(plugin, $"{api}.POSTAsync('{url}/echo', 'hello').then(r => r.body)"));
        Assert.AreEqual("0,128,255", Await(plugin, $"{api}.GETAsync('{url}/bytes', {{}}, false, true).then(r => Array.from(new Uint8Array(r.body)).join(','))"));
        Assert.AreEqual("1,2", Await(plugin, $"{api}.POSTAsync('{url}/echo', new Uint8Array([9,1,2,9]).subarray(1,3), {{}}, false, true).then(r => Array.from(new Uint8Array(r.body)).join(','))"));
        Assert.AreEqual("5,6", Await(plugin, $"{api}.requestWithBodyAsync('PUT', '{url}/echo', [5,6], {{}}, false, true).then(r => Array.from(new Uint8Array(r.body)).join(','))"));
        Assert.AreEqual("/one,,/two", Await(plugin, $"{api}.batch().GET('{url}/one').DUMMY().GET('{url}/two').executeAsync().then(r => {{ if (!Array.isArray(r)) throw Error('Expected JS array'); return r.map(x => x ? x.body : '').join(','); }})"));
        Assert.AreEqual("/status:503:false", Await(plugin, $"{api}.requestAsync('GET', '{url}/status').then(r => r.body + ':' + r.code + ':' + r.isOk)"));
        Assert.AreEqual("/client", Await(plugin, $"{api}.getDefaultClient(false).GETAsync('{url}/client').then(r => r.body)"));
        Assert.AreEqual("client-body", Await(plugin, $"{api}.getDefaultClient(false).POSTAsync('{url}/echo', 'client-body').then(r => r.body)"));
        Assert.AreEqual("/request", Await(plugin, $"{api}.getDefaultClient(false).requestAsync('GET', '{url}/request').then(r => r.body)"));
        Assert.AreEqual("request-body", Await(plugin, $"{api}.getDefaultClient(false).requestWithBodyAsync('PATCH', '{url}/echo', 'request-body').then(r => r.body)"));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void ClientMethodsTakeUseByteResponsesThird(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        string url = server.Url;
        plugin.RawExecute($"var client = {api}.getDefaultClient(true);");
        Assert.AreEqual("0,128,255", (string)plugin.RawEvaluate($"Array.from(new Uint8Array(client.GET('{url}/bytes', {{}}, true).body)).join(',')"));
        Assert.AreEqual("1,2", (string)plugin.RawEvaluate($"Array.from(new Uint8Array(client.POST('{url}/echo', new Uint8Array([1,2]), {{}}, true).body)).join(',')"));
        Assert.AreEqual("0,128,255", Await(plugin, $"client.GETAsync('{url}/bytes', {{}}, true).then(r => Array.from(new Uint8Array(r.body)).join(','))"));
        Assert.AreEqual("1,2", Await(plugin, $"client.POSTAsync('{url}/echo', new Uint8Array([1,2]), {{}}, true).then(r => Array.from(new Uint8Array(r.body)).join(','))"));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void SnapshotsInputsAppliesClientDefaultsAndAuthAndFiltersHeaders(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin(allowHeaders: false);
        plugin.RawExecute($"var client = {api}.getDefaultClient(true); client.setDefaultHeaders({{'X-Test':'default'}});");
        string headers = (string)Await(plugin, $"client.GETAsync('{server.Url}/headers').then(r => r.body)");
        using var json = JsonDocument.Parse(headers);
        Assert.AreEqual("default", json.RootElement.GetProperty("custom").GetString());
        Assert.AreEqual("authenticated", json.RootElement.GetProperty("auth").GetString());
        StringAssert.Contains(json.RootElement.GetProperty("cookie").GetString(), "session=test");
        Assert.AreEqual(true, Await(plugin, $"client.GETAsync('{server.Url}/headers').then(r => r.headers['X-Private'] === undefined)"));
        Assert.AreEqual("original", Await(plugin, $"(() => {{ let h = {{'X-Test':'original'}}; let p = {api}.GETAsync('{server.Url}/headers', h); h['X-Test'] = 'changed'; return p.then(r => JSON.parse(r.body).custom); }})()"));
        Assert.AreEqual("7,8", Await(plugin, $"(() => {{ let b = new Uint8Array([7,8]); let p = {api}.POSTAsync('{server.Url}/echo', b, {{}}, false, true); b.fill(9); return p.then(r => Array.from(new Uint8Array(r.body)).join(',')); }})()"));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void NetworkErrorsRejectPromises(string api)
    {
        using var plugin = CreatePlugin();
        // Port is reserved but has no listener, so connections fail deterministically.
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        string url = $"http://127.0.0.1:{((IPEndPoint)socket.LocalEndPoint!).Port}/";
        Assert.AreEqual(true, Await(plugin, $"{api}.GETAsync('{url}').then(() => false, e => !!e.message)"));
    }

    [TestMethod]
    [Timeout(15000)]
    public void CurlPreservesRequestOptionsAndSupportsByteBatches()
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        Assert.AreEqual("0,128,255", Await(plugin, $"httpimp.batch().GET('{server.Url}/bytes', {{}}, false, {{useByteResponses:true, impersonateTarget:'chrome136', useBuiltInHeaders:false}}).executeAsync().then(r => Array.from(new Uint8Array(r[0].body)).join(','))"));
        Assert.AreEqual(true, Await(plugin, $"httpimp.GETAsync('{server.Url}/gate/timeout', {{}}, false, false, {{timeoutMs:100}}).then(() => false, e => /timeout/i.test(e.message))"));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void DisallowedUrlsRejectPromises(string api)
    {
        using var plugin = CreatePlugin();
        Assert.AreEqual(true, Await(plugin, $"{api}.GETAsync('http://not-allowed.invalid/').then(() => false, e => /non-whitelisted/.test(e.message))"));
    }

    [TestMethod]
    [Timeout(15000)]
    public async Task EnableAwaitsPromiseAndConcurrentEnsureEnabledRunsOnce()
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin($"var enables = 0; var ready = false; source.enable = async function() {{ enables++; await http.GETAsync('{server.Url}/gate/enable'); ready = true; }}; source.searchSuggestions = () => {{ if (!ready) throw Error('Not ready'); return ['ready']; }};");
        var enable = Task.Run(plugin.EnsureEnabled);
        try
        {
            Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref server.Arrivals) == 1, 5000));
            Assert.IsFalse(plugin.IsEnabled);
            var suggestions = Task.Run(() => plugin.SearchSuggestions("test"));
            var other = Task.Run(plugin.EnsureEnabled);
            Assert.IsFalse(enable.IsCompleted);
            server.Release.TrySetResult(true);
            await Task.WhenAll(enable, other, suggestions).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.AreEqual("ready", suggestions.Result.Single());
            Assert.AreEqual(1, (int)plugin.RawEvaluate("enables"));
            Assert.IsTrue(plugin.IsEnabled);
        }
        finally { server.Release.TrySetResult(true); }
    }

    [TestMethod]
    [Timeout(15000)]
    public void EnablePropagatesAsyncFailureAndCanRetryAndHandlesSettledPromises()
    {
        using var plugin = CreatePlugin("var attempts = 0; source.enable = () => ++attempts === 1 ? Promise.reject(new Error('enable failed')) : Promise.resolve();");
        var ex = Assert.ThrowsException<ScriptException>(plugin.EnsureEnabled);
        StringAssert.Contains(ex.Message, "enable failed");
        Assert.IsFalse(plugin.IsEnabled);
        plugin.EnsureEnabled();
        Assert.IsTrue(plugin.IsEnabled);
        Assert.AreEqual(2, (int)plugin.RawEvaluate("attempts"));
        Assert.AreEqual("settled", Await(plugin, "Promise.resolve('settled')"));
    }

    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public async Task DisposalCancelsWaitingCallerAndDoesNotRunLateScriptCallbacks(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        int callbacks = 0;
        plugin.GetUnderlyingEngine().AddHostObject("onComplete", new Action(() => Interlocked.Increment(ref callbacks)));
        var promise = (IJavaScriptObject)plugin.RawEvaluate($"{api}.GETAsync('{server.Url}/gate/dispose').then(r => {{ onComplete(); return r; }})");
        var waiting = promise.ToV8ValueObjectAsync<object>(plugin.Config);
        Assert.IsTrue(SpinWait.SpinUntil(() => Volatile.Read(ref server.Arrivals) == 1, 5000));
        plugin.Dispose();
        try
        {
            await waiting.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Fail("Disposal must cancel the caller");
        }
        catch (OperationCanceledException) { }
        server.Release.TrySetResult(true);
        server.Dispose();
        Assert.AreEqual(0, Volatile.Read(ref callbacks));
    }

    [TestMethod]
    public void AdvertisesAsyncHttpFeatures()
    {
        using var plugin = CreatePlugin();
        Assert.AreEqual(true, (bool)plugin.RawEvaluate("bridge.supportedFeatures.includes('AsyncHttp') && bridge.supportedFeatures.includes('AsyncHttpImp')"));
    }
    [DataTestMethod]
    [DataRow("http")]
    [DataRow("httpimp")]
    [Timeout(15000)]
    public void AuthHeaderOptionsAreSnapshottedAcrossAsyncEntryPoints(string api)
    {
        using var server = new LocalServer();
        using var plugin = CreatePlugin();
        var result = (string)Await(plugin, $$$"""
            (async () => {
                const url = '{{{server.Url}}}/headers';
                const options = {authHeaders:false};
                const client = {{{api}}}.getDefaultClient(true);
                const requests = [
                    {{{api}}}.GETAsync(url, {}, true, false, options),
                    {{{api}}}.POSTAsync(url, 'payload', {}, true, false, options),
                    {{{api}}}.requestAsync('GET', url, {}, true, false, options),
                    {{{api}}}.requestWithBodyAsync('POST', url, 'payload', {}, true, false, options),
                    client.GETAsync(url, {}, false, options),
                    client.POSTAsync(url, 'payload', {}, false, options),
                    client.requestAsync('GET', url, {}, false, options),
                    client.requestWithBodyAsync('POST', url, 'payload', {}, false, options)
                ];
                if ('{{{api}}}' === 'httpimp')
                    requests.push({{{api}}}.batch().GET(url, {}, true, options).executeAsync().then(rs => rs[0]));
                options.authHeaders = true;
                return JSON.stringify((await Promise.all(requests)).map(r => ({body:JSON.parse(r.body),privateHeader:r.headers['X-Private'] || r.headers['x-private'] || null})));
            })()
            """);
        using var data = JsonDocument.Parse(result);
        Assert.AreEqual(api == "httpimp" ? 9 : 8, data.RootElement.GetArrayLength());
        foreach (var response in data.RootElement.EnumerateArray())
        {
            Assert.AreEqual(JsonValueKind.Null, response.GetProperty("body").GetProperty("auth").ValueKind);
            StringAssert.Contains(response.GetProperty("body").GetProperty("cookie").GetString(), "session=test");
            Assert.AreEqual(JsonValueKind.Null, response.GetProperty("privateHeader").ValueKind);
        }
    }

}
