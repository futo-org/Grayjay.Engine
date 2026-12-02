using System.Collections.Generic;
using System.Linq;

namespace Grayjay.Engine;

public partial class PluginHttpClient
{
    public bool DoApplyAuthHeaders { get; set; } = true;
    private Dictionary<string, Dictionary<string, string>> _currentHeaderMap = new();
    private bool SyncStoredAuthHeaders()
    {
        var descriptor = _plugin?.Descriptor;
        if (!IsLoggedIn || descriptor?.AuthEncrypted == null) return false;
        var expected = descriptor.AuthEncrypted;
        var current = descriptor.GetAuth();
        if (current == null) return false;
        bool changed = false;
        var applied = descriptor.TryRefreshAuth(expected, null, () =>
        {
            lock (_currentHeaderMap)
            {
                changed = current.Headers.Any(d => d.Value.Any(h => !string.IsNullOrEmpty(h.Value) &&
                    (!_currentHeaderMap.TryGetValue(d.Key, out var old) || old.GetValueOrDefault(h.Key) != h.Value)));
                _currentHeaderMap.Clear();
                foreach (var (domain, headers) in current.Headers) _currentHeaderMap[domain] = new(headers);
                if (DoApplyCookies && DoUpdateCookies)
                    lock (_currentCookieMap)
                        foreach (var binding in _plugin.Config.GetPlatformAuthentication()?.Credentials.Values ?? Enumerable.Empty<PluginAuthCredentialBinding>())
                        {
                            if (binding.Kind != "cookie") continue;
                            try
                            {
                                PluginAuthExchange.SameSelection(_auth, current, binding);
                                var name = PluginAuthExchange.CookieName(current, binding);
                                var source = current.CookieMap.Single(p => p.Key.Equals(binding.Domain, System.StringComparison.OrdinalIgnoreCase)).Value;
                                var target = _currentCookieMap.SingleOrDefault(p => p.Key.Equals(binding.Domain, System.StringComparison.OrdinalIgnoreCase)).Value;
                                if (target == null) continue;
                                if (source.TryGetValue(name, out var value))
                                { changed |= !target.TryGetValue(name, out var old) || old != value; target[name] = value; }
                                else target.Remove(name);
                            }
                            catch { }
                        }

            }
        }, _authLoginGeneration);
        return applied && changed;
    }
    private Dictionary<string, Dictionary<string, string>> CurrentAuthHeaders()
    {
        SyncStoredAuthHeaders();
        lock (_currentHeaderMap) return _currentHeaderMap.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value));
    }
}
