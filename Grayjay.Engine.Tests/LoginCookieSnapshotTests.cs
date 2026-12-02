namespace Grayjay.Engine.Tests;

[TestClass, DoNotParallelize]
public class LoginCookieSnapshotTests
{
    private IPluginEncryptionProvider _oldEncryption = null!;
    [TestInitialize] public void Initialize() { _oldEncryption = PluginDescriptor.Encryption; PluginDescriptor.Encryption = new Encryption(); }
    [TestCleanup] public void Cleanup() => PluginDescriptor.Encryption = _oldEncryption;
    private sealed class Encryption : IPluginEncryptionProvider
    {
        public string Encrypt(string data) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(data));
        public string Decrypt(string data) => System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(data));
    }
    private static PluginConfig Config() => new()
    {
        ID = "login-snapshot", AllowUrls = new() { ".example.com", ".other.com" },
        Authentication = new()
        {
            CookieRefresh = new()
            {
                [".example.com"] = new() { IdentityCookies = new() { "thirdPartyIdentity", "secondAnchor" }, Cookies = new() { "timed" } }
            }
        }
    };

    private static SourceAuth Captured() => new()
    {
        CookieMap = new() { [".example.com"] = new() { ["thirdPartyIdentity"] = "same-login", ["secondAnchor"] = "same-anchor", ["timed"] = "captured" } },
        Headers = new() { ["api.example.com"] = new() { ["Authorization"] = "captured-header" } },
        UserAgent = "captured-agent", Credentials = new() { ["existing"] = "private" }
    };

    private static SourceAuth Snapshot() => new()
    {
        CookieMap = new()
        {
            [".example.com"] = new() { ["thirdPartyIdentity"] = "same-login", ["secondAnchor"] = "same-anchor", ["firstPartyIdentity"] = "private-first-party", ["timed"] = "current", ["otherRootCookie"] = "present" },
            [".other.com"] = new() { ["identity"] = "unrelated-login" }
        },
        Headers = new() { ["api.example.com"] = new() { ["Authorization"] = "browser-header" } }
    };

    [TestMethod]
    public void MatchingLoginCapturesFullApprovedRootJarAndPreservesCapturedHeaders()
    {
        var captured = Captured(); var snapshot = Snapshot();
        captured.CookieMap[".example.com"]["unobservedCapturedCookie"] = "preserved";
        var result = PluginAuthLoginCookies.Enrich(Config(), captured, snapshot);
        Assert.AreEqual("private-first-party", result.CookieMap[".example.com"]["firstPartyIdentity"]);
        Assert.AreEqual("present", result.CookieMap[".example.com"]["otherRootCookie"]);
        Assert.AreEqual("current", result.CookieMap[".example.com"]["timed"]);
        Assert.AreEqual("preserved", result.CookieMap[".example.com"]["unobservedCapturedCookie"]);
        Assert.AreEqual("captured-header", result.Headers["api.example.com"]["Authorization"]);
        Assert.AreEqual("captured-agent", result.UserAgent);
        Assert.AreEqual("private", result.Credentials["existing"]);
        Assert.IsFalse(result.CookieMap.ContainsKey(".other.com"));
        Assert.IsFalse(captured.CookieMap[".example.com"].ContainsKey("firstPartyIdentity"));
        result.CookieMap[".example.com"]["timed"] = "changed";
        Assert.AreEqual("current", snapshot.CookieMap[".example.com"]["timed"]);
    }

    [DataTestMethod]
    [DataRow("different-login")]
    [DataRow("missing-browser-anchor")]
    [DataRow("missing-captured-anchor")]
    [DataRow("empty-anchors")]
    [DataRow("unconfigured")]
    [DataRow("disallowed")]
    [DataRow("different-scope")]
    [DataRow("unavailable")]
    public void UnsafeOrUnavailableSnapshotsPreserveCapture(string scenario)
    {
        var config = Config(); var captured = Captured(); var snapshot = Snapshot();
        switch (scenario)
        {
            case "different-login": snapshot.CookieMap[".example.com"]["secondAnchor"] = "other-account"; break;
            case "missing-browser-anchor": snapshot.CookieMap[".example.com"].Remove("secondAnchor"); break;
            case "missing-captured-anchor": captured.CookieMap[".example.com"].Remove("secondAnchor"); break;
            case "empty-anchors": config.Authentication.CookieRefresh[".example.com"].IdentityCookies.Clear(); break;
            case "unconfigured": config.Authentication.CookieRefresh.Clear(); break;
            case "disallowed": config.AllowUrls = new() { ".other.com" }; break;
            case "different-scope": snapshot.CookieMap["example.com"] = snapshot.CookieMap[".example.com"]; snapshot.CookieMap.Remove(".example.com"); break;
            case "unavailable": snapshot = null; break;
        }
        var result = PluginAuthLoginCookies.Enrich(config, captured, snapshot);
        Assert.IsFalse(result.CookieMap[".example.com"].ContainsKey("firstPartyIdentity"));
        Assert.AreEqual("captured", result.CookieMap[".example.com"]["timed"]);
        Assert.AreEqual("captured-header", result.Headers["api.example.com"]["Authorization"]);
    }

    [TestMethod]
    public void ExplicitlyConfiguredButUncapturedDomainIsNeverReadOrImported()
    {
        var config = Config();
        config.Authentication.CookieRefresh[".other.com"] = new() { IdentityCookies = new() { "identity" }, Cookies = new() };
        CollectionAssert.AreEqual(new[] { ".example.com" }, PluginAuthLoginCookies.SnapshotDomains(config, Captured()).ToArray());
        Assert.IsFalse(PluginAuthLoginCookies.Enrich(config, Captured(), Snapshot()).CookieMap.ContainsKey(".other.com"));
    }

    [TestMethod]
    public void UnsupportedCookieDomainCannotBecomeASnapshotUrl()
    {
        var config = Config(); var captured = Captured();
        const string unsupported = ".example.com:443";
        config.Authentication.CookieRefresh![unsupported] = new() { IdentityCookies = new() { "thirdPartyIdentity" }, Cookies = new() };
        captured.CookieMap[unsupported] = new() { ["thirdPartyIdentity"] = "same-login" };
        CollectionAssert.AreEqual(new[] { ".example.com" }, PluginAuthLoginCookies.SnapshotDomains(config, captured).ToArray());
    }

    [DataTestMethod]
    [DataRow("logout-from-signed-out")]
    [DataRow("logout")]
    [DataRow("new-login")]
    [DataRow("same-account-login")]
    [DataRow("refresh")]
    [DataRow("other-descriptor")]
    public void LoginCompletionRejectsInterveningAuthenticationChanges(string scenario)
    {
        var descriptor = new PluginDescriptor(Config());
        if (scenario != "logout-from-signed-out") descriptor.SetAuth(Captured());
        var checkpoint = descriptor.CaptureLoginAuthCheckpoint();
        switch (scenario)
        {
            case "logout-from-signed-out":
            case "logout": descriptor.SetAuth(null!); break;
            case "new-login": var other = Captured(); other.CookieMap[".example.com"]["thirdPartyIdentity"] = "other"; descriptor.SetAuth(other); break;
            case "same-account-login": descriptor.SetAuth(Captured()); break;
            case "refresh":
                var updated = Captured(); updated.CookieMap[".example.com"]["timed"] = "renewed";
                var refresh = typeof(PluginDescriptor).GetMethod("TryRefreshAuth", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                Assert.AreEqual(true, refresh.Invoke(descriptor, new object?[] { descriptor.AuthEncrypted, updated, (Action)(() => { }), null })); break;
            case "other-descriptor": descriptor = new PluginDescriptor(Config()); break;
        }
        var expected = descriptor.AuthEncrypted; var events = 0;
        descriptor.OnAuthChanged += () => events++;
        Assert.IsFalse(descriptor.TrySetLoginAuth(checkpoint, Captured()));
        Assert.AreEqual(expected, descriptor.AuthEncrypted);
        Assert.AreEqual(0, events);
    }

    [TestMethod]
    public void SuccessfulLoginCommitsOnceAndEmitsOnlyNewLoginEvent()
    {
        var descriptor = new PluginDescriptor(Config());
        var checkpoint = descriptor.CaptureLoginAuthCheckpoint(); var loginEvents = 0; var refreshEvents = 0;
        descriptor.OnAuthChanged += () => { loginEvents++; Assert.IsNotNull(descriptor.GetAuth()); };
        descriptor.OnAuthRefreshed += () => refreshEvents++;
        Assert.IsTrue(descriptor.TrySetLoginAuth(checkpoint, PluginAuthLoginCookies.Enrich(Config(), Captured(), Snapshot())));
        Assert.IsFalse(descriptor.TrySetLoginAuth(checkpoint, Captured()));
        Assert.AreEqual(1, loginEvents);
        Assert.AreEqual(0, refreshEvents);
        Assert.AreEqual("private-first-party", descriptor.GetAuth().CookieMap[".example.com"]["firstPartyIdentity"]);
    }
}
