using System.Net;
using System.Net.Http;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class AuthRenewalHttpTests
{
    [TestMethod]
    public async Task HostRenewsAgainstHttpsServerAndConsumesRealSetCookie()
    {
        using var key = RSA.Create(2048);
        var certificateRequest = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = certificateRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var url = $"https://127.0.0.1:{((IPEndPoint)listener.LocalEndpoint).Port}/renew";
        var server = Task.Run(async () =>
        {
            using var connection = await listener.AcceptTcpClientAsync(timeout.Token);
            using var tls = new SslStream(connection.GetStream());
            await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = certificate }, timeout.Token);
            using var reader = new StreamReader(tls, Encoding.ASCII, leaveOpen: true);
            var firstLine = await reader.ReadLineAsync(timeout.Token);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
            {
                var separator = line.IndexOf(':');
                if (separator > 0) headers[line[..separator]] = line[(separator + 1)..].Trim();
            }
            var body = new char[int.Parse(headers["Content-Length"])];
            await reader.ReadBlockAsync(body.AsMemory(), timeout.Token);
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nSet-Cookie: renewable=renewed-over-http; Path=/; Secure; HttpOnly\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
            await tls.WriteAsync(response, timeout.Token);
            await tls.FlushAsync(timeout.Token);
            return (firstLine, headers, body: new string(body));
        }, timeout.Token);
        var previousEncryption = PluginDescriptor.Encryption;
        PluginDescriptor.Encryption = new Encryption();
        try
        {
            var config = new PluginConfig
            {
                ID = "http-renewal-fixture", Name = "HTTP fixture", Packages = new() { "Http" }, AllowUrls = new() { "127.0.0.1" },
                Authentication = new()
                {
                    CookieRefresh = new() { ["127.0.0.1"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "renewable" } } },
                }
            };
            var descriptor = new PluginDescriptor(config);
            descriptor.SetAuth(new SourceAuth
            {
                CookieMap = new() { ["127.0.0.1"] = new() { ["identity"] = "account", ["renewable"] = "old" } },
                Headers = new() { ["127.0.0.1"] = new() { ["Authorization"] = "unchanged-player-auth" } }
            });
            using var plugin = new GrayjayPlugin(descriptor, "source.renewAuthentication = function() { return http.renewAuth({url:" + System.Text.Json.JsonSerializer.Serialize(url) + ", body:'platform-payload', authHeaders:false, headers:{'Content-Type':'application/json'}}); };");
            plugin.Initialize();
            using var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false, UseCookies = false,
                ServerCertificateCustomValidationCallback = (_, peer, _, _) => peer?.GetCertHashString() == certificate.GetCertHashString()
            };
            var client = new PluginHttpClient(plugin, descriptor.GetAuth(), renewalHandler: handler);
            Assert.IsTrue(client.RenewAuth());
            var captured = await server.WaitAsync(timeout.Token);
            Assert.AreEqual("POST /renew HTTP/1.1", captured.firstLine);
            Assert.AreEqual("platform-payload", captured.body);
            StringAssert.Contains(captured.headers["Cookie"], "identity=account");
            Assert.IsFalse(captured.headers.ContainsKey("Authorization"));
            Assert.AreEqual("renewed-over-http", descriptor.GetAuth().CookieMap["127.0.0.1"]["renewable"]);
            Assert.AreEqual("unchanged-player-auth", descriptor.GetAuth().Headers["127.0.0.1"]["Authorization"]);
        }
        finally { PluginDescriptor.Encryption = previousEncryption; }
    }
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
}
