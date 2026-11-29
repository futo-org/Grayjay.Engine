namespace Grayjay.Engine.Tests
{
    [TestClass]
    public class PluginMinAppVersionTests
    {
        private static PluginConfig Config(string? minAppVersion)
        {
            var field = minAppVersion != null ? $", \"minAppVersion\": {minAppVersion}" : "";
            return PluginConfig.FromJson($"{{\"name\": \"Test\", \"id\": \"test\", \"version\": 2{field}}}");
        }

        [TestMethod]
        public void MissingFieldIsSupported()
        {
            var c = Config(null);
            Assert.IsNull(c.GetRequiredAppVersion());
            Assert.IsTrue(c.IsSupportedByApp(1));
        }

        [TestMethod]
        public void OtherPlatformOnlyIsSupported()
        {
            var c = Config("{\"android\": 999999}");
            Assert.IsNull(c.GetRequiredAppVersion());
            Assert.IsTrue(c.IsSupportedByApp(1));
        }

        [TestMethod]
        public void SameOrNewerAppIsSupported()
        {
            var c = Config("{\"android\": 413, \"desktop\": 14}");
            Assert.AreEqual(14, c.GetRequiredAppVersion());
            Assert.IsTrue(c.IsSupportedByApp(14));
            Assert.IsTrue(c.IsSupportedByApp(15));
        }

        [TestMethod]
        public void OlderAppIsNotSupported()
        {
            Assert.IsFalse(Config("{\"desktop\": 14}").IsSupportedByApp(13));
        }
    }
}
