using System.Net;
using System.Text;
using System.Text.Json;
using Grayjay.Engine.Models;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class PrivateAuthExchangeTests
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
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) { Calls++; return Task.FromResult(respond(request)); }
    }
    private static HttpResponseMessage Reply(string body, params string[] cookies)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        foreach (var cookie in cookies) response.Headers.TryAddWithoutValidation("Set-Cookie", cookie);
        return response;
    }
    private const string Url = "https://accounts.example.com/token";
    private const string Refresh = "private-refresh-\"quoted\\value";
    private static GrayjayPlugin Create(string code, Handler handler, bool cookies = false, Action<PluginDescriptor>? customize = null)
    {
        var config = new PluginConfig { ID="private-exchange",Name="Private exchange",Packages=new(){"Http","HttpImp"},AllowUrls=new(){"api.example.com","accounts.example.com","attacker.example.com"},AllowAllHttpHeaderAccess=true,
            Authentication=new() { Credentials=new() {
                ["refresh"] = new(){Kind="secret",Name="selected-account-refresh",ExchangeUrls=new(){Url}},
                ["authorization"] = new(){Kind="header",Domain="api.example.com",Name="Authorization",ExchangeUrls=new(){Url}} },
                CookieRefresh = cookies ? new(){[".example.com"]=new(){IdentityCookies=new(){"identity"},Cookies=new(){"session"}}}:null } };
        var descriptor = new PluginDescriptor(config);
        descriptor.SetAuth(new SourceAuth { CookieMap=cookies?new(){[".example.com"]=new(){["identity"]="original-account",["session"]="old-cookie"}}:null!,
            Headers=new(){["api.example.com"]=new(){["Authorization"]="Bearer old-access-secret"}},Credentials=new(){["selected-account-refresh"]=Refresh} });
        customize?.Invoke(descriptor);
        var client = new PluginHttpClient(null!,descriptor.GetAuth(),renewalHandler:handler);
        var plugin = new GrayjayPlugin(descriptor,code,clientAuth:client); plugin.Initialize(); return plugin;
    }
    private static string Callback(string backend = "http", string url = Url, string fields = "") => """
        const options = {
            url: EXCHANGE_URL, method:'POST', authHeaders:false,
            headers:{'Content-Type':'application/json','Authorization':'Basic public-app'},
            json:{AuthFlow:'REFRESH_TOKEN_AUTH',AuthParameters:{REFRESH_TOKEN:'{{credential:refresh}}'}},
            store:{authorization:{fromJson:['AuthenticationResult','IdToken'],prefix:'Bearer ',required:true,applyTo:{header:'Authorization',domain:'api.example.com'}},refresh:{fromJson:['AuthenticationResult','RefreshToken']}}
        };
        EXTRA_FIELDS
        source.renewAuthentication = function() { const result = BACKEND.renewAuth(options); globalThis.visible = JSON.stringify({result,options}); return result; };
        """.Replace("EXCHANGE_URL", JsonSerializer.Serialize(url)).Replace("EXTRA_FIELDS", fields).Replace("BACKEND", backend);
    [TestMethod] public void BothBindingsPrivatelyExchangeTokensWithoutCookieRulesAndUpdateExistingClients()
    {
        foreach (var backend in new[]{"http","httpimp"})
        {
            var handler = new Handler(request => {
                Assert.AreEqual("Basic public-app",request.Headers.GetValues("Authorization").Single());
                using var body = JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
                Assert.AreEqual(Refresh,body.RootElement.GetProperty("AuthParameters").GetProperty("REFRESH_TOKEN").GetString());
                return Reply("{\"AuthenticationResult\":{\"IdToken\":\"new-access-secret\",\"RefreshToken\":\"new-refresh-secret\"}}"); });
            using var plugin = Create(Callback(backend),handler);
            var existing = new PluginHttpClient(plugin,plugin.Descriptor.GetAuth());
            int refreshed=0,loggedIn=0; plugin.Descriptor.OnAuthRefreshed+=()=>refreshed++;plugin.Descriptor.OnAuthChanged+=()=>loggedIn++;
            Assert.AreEqual(true,plugin.RawEvaluate("bridge.renewAuth()")); Assert.AreEqual(1,handler.Calls);
            Assert.AreEqual("Bearer new-access-secret",plugin.Descriptor.GetAuth().Headers["api.example.com"]["Authorization"]);
            Assert.AreEqual("new-refresh-secret",plugin.Descriptor.GetAuth().Credentials["selected-account-refresh"]);
            Assert.AreEqual(1,refreshed);Assert.AreEqual(0,loggedIn);
            using var request = new HttpRequestMessage(HttpMethod.Get,"https://api.example.com/details"); existing.BeforeRequest(request);
            Assert.AreEqual("Bearer new-access-secret",request.Headers.GetValues("Authorization").Single());
            var modifierHeaders=new HttpHeaders();existing.ApplyHeaders(new Uri("https://api.example.com/playback"),modifierHeaders,true);
            Assert.AreEqual("Bearer new-access-secret",modifierHeaders["Authorization"]);
            var visible=(string)plugin.RawEvaluate("visible");Assert.IsFalse(visible.Contains(Refresh)||visible.Contains("new-access-secret")||visible.Contains("new-refresh-secret"));
            Assert.IsFalse(plugin.Descriptor.AuthEncrypted.Contains("new-access-secret"));
        }
    }
    [TestMethod] public void MissingRequiredOrAmbiguousFieldsCommitNeitherTokensNorCookies()
    {
        foreach (var body in new[]{"{\"AuthenticationResult\":{\"RefreshToken\":\"replacement\"}}","{\"AuthenticationResult\":{\"IdToken\":\"one\",\"IdToken\":\"two\"}}","{\"AuthenticationResult\":{\"IdToken\":7}}"})
        {
            var handler = new Handler(_=>Reply(body,"session=new-cookie; Domain=.example.com; Path=/; Secure; HttpOnly"));
            using var plugin=Create(Callback(),handler,true);var before=plugin.Descriptor.AuthEncrypted;
            Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(before,plugin.Descriptor.AuthEncrypted);
        }
    }
    [TestMethod] public void CredentialReferencesCannotExportToAnotherAllowedDestination()
    {
        var handler=new Handler(_=>throw new AssertFailedException("Credential export must be rejected before transport"));
        using var plugin=Create(Callback(url:"https://attacker.example.com/token"),handler);
        Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(0,handler.Calls);
    }
    [TestMethod] public void SerializedStringSubstitutionAndAmbiguousCredentialSelectionAreRejected()
    {
        var handler=new Handler(_=>throw new AssertFailedException("Invalid credential selection must not send a request"));
        foreach(var fields in new[]{"options.body=JSON.stringify(options.json);delete options.json;","options.json.AuthParameters.REFRESH_TOKEN='prefix {{credential:refresh}}';"})
        {
            using var plugin=Create(Callback(fields:fields),handler);
            Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));
        }
        using var ambiguous=Create(Callback(),handler,customize: descriptor => {
            descriptor.Config.Authentication.Credentials["refresh"]=new(){Kind="header",Domain="api.example.com",Name="Authorization",ExchangeUrls=new(){Url}};
            var auth=descriptor.GetAuth();auth.Headers["api.example.com"]["authorization"]="ambiguous-secret";descriptor.SetAuth(auth);
        });
        Assert.AreEqual(false,ambiguous.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(0,handler.Calls);
    }
    [TestMethod] public void LogoutOrSameAccountNewLoginDuringExchangeCannotOverwriteCredentials()
    {
        foreach(var logout in new[]{true,false})
        {
            GrayjayPlugin plugin=null!;
            var handler=new Handler(_=> { var next=plugin.Descriptor.GetAuth(); next.Headers["api.example.com"]["Authorization"]="new-login-secret";plugin.Descriptor.SetAuth(logout?null!:next);return Reply("{\"AuthenticationResult\":{\"IdToken\":\"stale-response\"}}");});
            using(plugin=Create(Callback(),handler))
            {
                Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));
                if(logout) Assert.IsNull(plugin.Descriptor.GetAuth()); else Assert.AreEqual("new-login-secret",plugin.Descriptor.GetAuth().Headers["api.example.com"]["Authorization"]);
            }
        }
    }
    [TestMethod] public void CredentialBearingTransportErrorsOnlyReturnFalse()
    {
        var handler=new Handler(_=>throw new InvalidOperationException("private-server-token"));
        using var plugin=Create(Callback(),handler);
        Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.IsFalse(((string)plugin.RawEvaluate("visible")).Contains("private-server-token"));
    }
    [TestMethod] public void LoginCookieTemplateSelectsCurrentAccountAndClientAndPersistsRotation()
    {
        var handler=new Handler(request => {
            using var body=JsonDocument.Parse(request.Content!.ReadAsStringAsync().Result);
            Assert.AreEqual("selected-token",body.RootElement.GetProperty("AuthParameters").GetProperty("REFRESH_TOKEN").GetString());
            return Reply("{\"AuthenticationResult\":{\"IdToken\":\"new-access\",\"RefreshToken\":\"rotated-selected-token\"}}");
        });
        using var plugin=Create(Callback(),handler,customize: descriptor => {
            descriptor.Config.Authentication.Credentials["refresh"]=new(){Kind="cookie",Domain=".samansa.com",NameTemplate="CognitoIdentityServiceProvider.clientA.{userId}.refreshToken",Selectors=new(){["userId"]="CognitoIdentityServiceProvider.clientA.LastAuthUser"},ExchangeUrls=new(){Url}};
            var auth=descriptor.GetAuth();auth.CookieMap=new(){[".samansa.com"]=new(){
                ["CognitoIdentityServiceProvider.clientA.LastAuthUser"]="alice",
                ["CognitoIdentityServiceProvider.clientA.alice.refreshToken"]="selected-token",
                ["CognitoIdentityServiceProvider.clientA.bob.refreshToken"]="wrong-account",
                ["CognitoIdentityServiceProvider.clientB.alice.refreshToken"]="wrong-client"}};descriptor.SetAuth(auth);
        });
        Assert.AreEqual(true,plugin.RawEvaluate("bridge.renewAuth()"));
        var saved=plugin.Descriptor.GetAuth();Assert.AreEqual("rotated-selected-token",saved.CookieMap[".samansa.com"]["CognitoIdentityServiceProvider.clientA.alice.refreshToken"]);
        Assert.AreEqual("wrong-account",saved.CookieMap[".samansa.com"]["CognitoIdentityServiceProvider.clientA.bob.refreshToken"]);
        Assert.AreEqual("wrong-client",saved.CookieMap[".samansa.com"]["CognitoIdentityServiceProvider.clientB.alice.refreshToken"]);
    }
    [TestMethod] public void MissingAccountSelectorAndUnapprovedApplyToFailBeforeTransport()
    {
        foreach(var fields in new[]{"options.store.authorization.applyTo={header:'Authorization',domain:'attacker.example.com'};","options.store.authorization.applyTo={header:'Cookie',domain:'api.example.com'};"})
        {
            var handler=new Handler(_=>throw new AssertFailedException("Unapproved destination"));using var plugin=Create(Callback(fields:fields),handler);
            Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(0,handler.Calls);
        }
        var missingHandler=new Handler(_=>throw new AssertFailedException("Missing selected login"));
        using var missing=Create(Callback(),missingHandler,customize: descriptor => {
            descriptor.Config.Authentication.Credentials["refresh"]=new(){Kind="cookie",Domain=".samansa.com",NameTemplate="clientA.{userId}.refreshToken",Selectors=new(){["userId"]="clientA.LastAuthUser"},ExchangeUrls=new(){Url}};
            var auth=descriptor.GetAuth();auth.CookieMap=new(){[".samansa.com"]=new(){["clientA.alice.refreshToken"]="first-cookie-must-not-be-selected"}};descriptor.SetAuth(auth);
        });
        Assert.AreEqual(false,missing.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(0,missingHandler.Calls);
    }
    private const string FormFields = """
        delete options.json; delete options.headers['Content-Type'];
        options.form = {client_id:'public app', grant_type:'refresh_token', refresh_token:'{{credential:refresh}}'};
        options.store = {authorization:{fromJson:['access_token'],prefix:'Bearer ',required:true,applyTo:{header:'Authorization',domain:'api.example.com'}},refresh:{fromJson:['refresh_token']}};
        """;
    [TestMethod] public void FormFieldsAreEncodedAndRotatedTokensAreStored()
    {
        foreach (var backend in new[]{"http","httpimp"})
        {
            var handler = new Handler(request => {
                Assert.AreEqual("application/x-www-form-urlencoded",request.Content!.Headers.ContentType!.MediaType);
                var fields = request.Content.ReadAsStringAsync().Result.Split('&').Select(field => field.Split('=',2)).ToDictionary(pair => WebUtility.UrlDecode(pair[0]),pair => WebUtility.UrlDecode(pair[1]));
                CollectionAssert.AreEqual(new[]{"client_id","grant_type","refresh_token"},fields.Keys.ToArray());
                Assert.AreEqual("public app",fields["client_id"]);Assert.AreEqual("refresh_token",fields["grant_type"]);Assert.AreEqual(Refresh,fields["refresh_token"]);
                return Reply("{\"access_token\":\"new-access-secret\",\"refresh_token\":\"new-refresh-secret\"}"); });
            using var plugin = Create(Callback(backend,fields:FormFields),handler);
            Assert.AreEqual(true,plugin.RawEvaluate("bridge.renewAuth()"));Assert.AreEqual(1,handler.Calls);
            Assert.AreEqual("Bearer new-access-secret",plugin.Descriptor.GetAuth().Headers["api.example.com"]["Authorization"]);
            Assert.AreEqual("new-refresh-secret",plugin.Descriptor.GetAuth().Credentials["selected-account-refresh"]);
            var visible=(string)plugin.RawEvaluate("visible");Assert.IsFalse(visible.Contains(Refresh)||visible.Contains("new-access-secret")||visible.Contains("new-refresh-secret"));
        }
    }
    [TestMethod] public void FormKeepsPluginContentTypeAndRejectsOtherBodiesRedirectsAndEmbeddedMarkers()
    {
        string? contentType = null;
        var accepted = new Handler(request => { contentType = request.Content!.Headers.ContentType!.ToString(); return Reply("{\"access_token\":\"new-access-secret\"}"); });
        using (var plugin = Create(Callback(fields:FormFields + "options.headers['content-type']='application/x-www-form-urlencoded; charset=UTF-8';"),accepted))
            Assert.AreEqual(true,plugin.RawEvaluate("bridge.renewAuth()"));
        Assert.AreEqual("application/x-www-form-urlencoded; charset=UTF-8",contentType);
        var handler=new Handler(_=>throw new AssertFailedException("Invalid form exchange must be rejected before transport"));
        foreach (var fields in new[]{"options.json={a:'b'};","options.body='a=b';","options.method='GET';options.followRedirects=true;","options.form.refresh_token='prefix {{credential:refresh}}';"})
        {
            using var plugin=Create(Callback(fields:FormFields+fields),handler);
            Assert.AreEqual(false,plugin.RawEvaluate("bridge.renewAuth()"));
        }
        Assert.AreEqual(0,handler.Calls);
    }

}
