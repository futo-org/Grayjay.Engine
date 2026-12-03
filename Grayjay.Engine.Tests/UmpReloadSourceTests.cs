using Grayjay.Engine.Models.Video.Sources;
using Grayjay.Engine.V8;
using Microsoft.ClearScript.JavaScript;

namespace Grayjay.Engine.Tests;

[TestClass]
public class UmpReloadSourceTests
{
    private static GrayjayPlugin Create(string method)
    {
        var plugin = new GrayjayPlugin(new PluginConfig { ID = "ump-reload-test", Name = "UMP reload test" }, """
            source.enable = function() {};
            globalThis.fallbackCalls = 0;
            function makeSource() { return {plugin_type:'UMPSource', name:'test', url:'https://test/media', ustreamerConfig:'AQ==', videoId:'test', videoFormats:[], audioFormats:[]}; }
            globalThis.item = makeSource();
            item.getFallbackSource = function() { fallbackCalls++; return null; };
            """ + method);
        plugin.Initialize();
        return plugin;
    }
    private static UMPSource Source(GrayjayPlugin plugin) => (UMPSource)V8Converter.ConvertValue<IVideoSource>(plugin, (IJavaScriptObject)plugin.GetUnderlyingEngine().Evaluate("item"));
    [TestMethod]
    public async Task ReloadCallbackSupportsPromisesAndReceivesOnlyItsProtocolContext()
    {
        using var plugin = Create("item.getReloadedSource = async function(context) { globalThis.seen = context; await Promise.resolve(); return makeSource(); };");
        var source = Source(plugin);
        Assert.IsTrue(source.HasReloadedSource);
        var updated = await source.GetReloadedSource("CgF4");
        Assert.IsNotNull(updated);
        Assert.AreEqual("test", updated.VideoId);
        Assert.AreEqual("CgF4", plugin.GetUnderlyingEngine().Evaluate("seen"));
        Assert.AreEqual(0, plugin.GetUnderlyingEngine().Evaluate("fallbackCalls"));
    }
    [TestMethod]
    public async Task MissingReloadCallbackKeepsTheOriginalFallback()
    {
        using var plugin = Create("");
        var source = Source(plugin);
        Assert.IsFalse(source.HasReloadedSource);
        Assert.IsNull(await source.GetReloadedSource(""));
        Assert.IsNull(source.GetFallbackSource());
        Assert.AreEqual(1, plugin.GetUnderlyingEngine().Evaluate("fallbackCalls"));
    }
    [TestMethod]
    public async Task PreparedUmpRebuildIsConsumedBeforeLastResortFallback()
    {
        using var plugin = Create("item.getReloadedSource = async function() { return makeSource(); };");
        var source = Source(plugin);
        var updated = await source.GetReloadedSource("");
        source.PrepareReloadedSource(updated!);
        var descriptor = source.GetFallbackSource();
        Assert.AreSame(updated, descriptor!.VideoSources.Single());
        Assert.AreEqual(0, plugin.GetUnderlyingEngine().Evaluate("fallbackCalls"));
        Assert.IsNull(source.GetFallbackSource());
        Assert.AreEqual(1, plugin.GetUnderlyingEngine().Evaluate("fallbackCalls"));
    }
}
