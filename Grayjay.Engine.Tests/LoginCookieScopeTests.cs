using Microsoft.VisualStudio.TestTools.UnitTesting;
using Grayjay.Engine;

namespace Grayjay.Engine.Tests;

[TestClass]
public class LoginCookieScopeTests
{
    const string Parent = ".example.com", Host = "accounts.example.com";
    static PluginConfig Config() => new() { AllowUrls = new() { "example.com", Host }, Authentication = new() { CookieRefresh = new()
    {
        [Parent] = new() { IdentityCookies = new() { "identity" }, Cookies = new() { "renewable" } },
        [Host] = new() { IdentityCookies = new() { "__Host-session" }, Cookies = new() { "LSID", "__Host-GAPS" } }
    } } };
    static SourceAuth Captured() => new() { Headers = new() { [Parent] = new() { ["Authorization"] = "captured-header" } }, CookieMap = new()
    {
        [Parent] = new() { ["identity"] = "account", ["__Host-session"] = "host-account", ["LSID"] = "host-secret", ["legacy"] = "retained" }
    } };
    static SourceAuth Snapshot() => new() { Headers = new() { [Parent] = new() { ["Authorization"] = "untrusted-header" } }, CookieMap = new()
    {
        [Parent] = new() { ["identity"] = "account", ["SID"] = "first-party" },
        [Host] = new() { ["__Host-session"] = "host-account", ["LSID"] = "host-secret", ["__Host-GAPS"] = "host-proof" }
    } };
    static Dictionary<string, Dictionary<string, string>> ByHost() => new() { [Host] = new() { ["__Host-session"] = "host-account", ["LSID"] = "host-secret" } };

    [TestMethod] public void ObservedHostIdentityEnrichesExactHostWithoutBroadeningScope()
    {
        var result = PluginAuthLoginCookies.Enrich(Config(), Captured(), Snapshot(), ByHost());
        Assert.AreEqual("first-party", result.CookieMap[Parent]["SID"]);
        Assert.AreEqual("host-secret", result.CookieMap[Host]["LSID"]);
        Assert.AreEqual("host-proof", result.CookieMap[Host]["__Host-GAPS"]);
        Assert.IsFalse(result.CookieMap[Parent].ContainsKey("LSID"));
        Assert.IsFalse(result.CookieMap[Parent].ContainsKey("__Host-session"));
        Assert.AreEqual("retained", result.CookieMap[Parent]["legacy"]);
        Assert.AreEqual("captured-header", result.Headers[Parent]["Authorization"]);
        Assert.IsFalse(Captured().CookieMap.ContainsKey(Host));
    }
    [TestMethod] public void HostScopeRequiresObservedIdentityAndExplicitPolicy()
    {
        foreach (var byHost in new[] { new Dictionary<string, Dictionary<string, string>>(), new() { [Host] = new() { ["__Host-session"] = "other" } } })
            Assert.IsFalse(PluginAuthLoginCookies.Enrich(Config(), Captured(), Snapshot(), byHost).CookieMap.ContainsKey(Host));
        var config = Config(); config.Authentication.CookieRefresh.Remove(Host);
        Assert.IsFalse(PluginAuthLoginCookies.Enrich(config, Captured(), Snapshot(), ByHost()).CookieMap.ContainsKey(Host));
    }
    [TestMethod] public void HostIdentityMismatchNeverImportsSnapshotCredentials()
    {
        var snapshot = Snapshot(); snapshot.CookieMap[Host]["__Host-session"] = "other";
        Assert.IsFalse(PluginAuthLoginCookies.Enrich(Config(), Captured(), snapshot, ByHost()).CookieMap.ContainsKey(Host));
    }
    [TestMethod] public void ExistingParentCookieWithSameNameIsNotDeleted()
    {
        var snapshot = Snapshot(); snapshot.CookieMap[Parent]["LSID"] = "parent-secret";
        var result = PluginAuthLoginCookies.Enrich(Config(), Captured(), snapshot, ByHost());
        Assert.AreEqual("parent-secret", result.CookieMap[Parent]["LSID"]);
        Assert.AreEqual("host-secret", result.CookieMap[Host]["LSID"]);
    }
    [TestMethod] public void ExplicitCookieCaptureRestrictionIsPreserved()
    {
        var config = Config(); config.Authentication.CookiesExclOthers = true; config.Authentication.CookiesToFind = new() { "identity" };
        var result = PluginAuthLoginCookies.Enrich(config, Captured(), Snapshot(), ByHost());
        Assert.IsFalse(result.CookieMap[Parent].ContainsKey("SID"));
        Assert.IsFalse(result.CookieMap[Host].ContainsKey("__Host-GAPS"));
    }
    [TestMethod] public void UnavailableSnapshotPreservesCapturedCredentials()
    {
        var captured = Captured(); var result = PluginAuthLoginCookies.Enrich(Config(), captured, null, ByHost());
        Assert.AreEqual("retained", result.CookieMap[Parent]["legacy"]);
        Assert.IsFalse(result.CookieMap.ContainsKey(Host));
    }
}
