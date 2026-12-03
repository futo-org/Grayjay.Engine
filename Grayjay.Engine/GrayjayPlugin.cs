using Grayjay.Engine.Exceptions;
using Grayjay.Engine.Models.Capabilities;
using Grayjay.Engine.Models.Channel;
using Grayjay.Engine.Models.Comments;
using Grayjay.Engine.Models.Detail;
using Grayjay.Engine.Models.Feed;
using Grayjay.Engine.Models.General;
using Grayjay.Engine.Models.Live;
using Grayjay.Engine.Models.Playback;
using Grayjay.Engine.Models.Video.Additions;
using Grayjay.Engine.Models.Video.Sources;
using Grayjay.Engine.Packages;
using Grayjay.Engine.Pagers;
using Grayjay.Engine.V8;
using Grayjay.Engine.Web;
using Microsoft.ClearScript;
using Microsoft.ClearScript.JavaScript;
using Microsoft.ClearScript.V8;
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.SqlTypes;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using static Grayjay.Engine.GrayjayPlugin;
using static Microsoft.ClearScript.V8.V8CpuProfile;

using HttpHeaders = Grayjay.Engine.Models.HttpHeaders;

namespace Grayjay.Engine
{
    public class GrayjayPlugin : IDisposable
    {

        private static ConcurrentDictionary<ScriptEngine, GrayjayPlugin> _activePlugins = new ConcurrentDictionary<ScriptEngine, GrayjayPlugin>();

        private string _script;
        private V8ScriptEngine _engine = null;

        private object _busyLock = new object();
        private int _busyCount = 0;
        private CancellationTokenSource _stopped = new();
        internal CancellationToken StoppedToken => _stopped.Token;
        public bool IsBusy => Volatile.Read(ref _busyCount) > 0;
        // Cumulative: once a plugin has used promises, its pools can prefer reusing async clients.
        private long _promiseWaitCount;
        public long PromiseWaitCount => Interlocked.Read(ref _promiseWaitCount);
        internal void RecordPromiseWait() => Interlocked.Increment(ref _promiseWaitCount);

        public virtual string ID => Config?.ID;

        private SourceAuth _auth;
        private SourceCaptcha _captcha;

        private string? _savedState = null;

        private object _enableLock = new object();

        private Dictionary<string, string?> _settings => Descriptor?.GetSettingsWithDefaults() ?? new Dictionary<string, string>();

        private ConcurrentDictionary<string, string> _declareOnEnable = new ConcurrentDictionary<string, string>();

        private string _usedReloadData = null;

        private ResultCapabilities? _channelCapabilities = null;
        private ResultCapabilities? _searchCapabilities = null;
        private List<string> _peekChannelTypes = null;

        public PluginConfig Config { get; private set; }
        public PluginDescriptor Descriptor { get; private set; }

        public bool IsInitialized { get; private set; }
        public bool IsEnabled { get; private set; }
        
        public bool IsLoggedIn { get; private set; }

        private List<Package> _packages = new List<Package>();

        public virtual bool IsDevPlugin { get; } = false;

        public PlatformClientCapabilities Capabilities { get; private set; } = new PlatformClientCapabilities();

        public Options _options;

        public PluginHttpClient HttpClient { get; private set; }
        public PluginHttpClient HttpClientAuth { get; private set; }
        private readonly ThreadLocal<PluginHttpClient?> _authRenewalClient = new();
        internal PluginHttpClient? AuthRenewalClient
        {
            get => _authRenewalClient.Value;
            set => _authRenewalClient.Value = value;
        }
        internal bool HasAuthRenewalCallback => _engine != null && (bool)_engine.Evaluate("typeof source.renewAuthentication === 'function'");
        internal bool InvokeAuthRenewalCallback()
        {
            var previous = _engine.ContinuationCallback;
            var renewalClient = AuthRenewalClient;
            _engine.ContinuationCallback = () => renewalClient?.RenewalDeadlineExceeded != true && (previous?.Invoke() ?? true);
            try
            {
                return (bool)_engine.Evaluate("(function() { const result = source.renewAuthentication(); if (result && typeof result.then === 'function') throw new Error('Authentication renewal must be synchronous'); return result === true; })()");
            }
            finally { _engine.ContinuationCallback = previous; }
        }

        public Dictionary<string, PluginHttpClient> HttpClientOthers { get; private set; } = new Dictionary<string, PluginHttpClient>();
        public void RegisterHttpClient(PluginHttpClient httpClient)
        {
            lock (HttpClientOthers)
            {
                HttpClientOthers.Add(httpClient.ClientID, httpClient);
            }
        }

        public event Action<GrayjayPlugin> BeforeInitialize;
        public event Action<PluginConfig, string> OnLog;
        public event Action<PluginConfig, string> OnToast;
        public event Action<GrayjayPlugin> OnStopped;

        public event Action<PluginConfig, ScriptException> OnScriptException;

        public event Action<PluginConfig, string> OnBusyCallStart;
        public event Action<PluginConfig, string, long> OnBusyCallEnd;

        public class Options
        {
            public bool CaseInsensitive { get; set; } = false;
            public bool IncludeStandardTests { get; set; } = false;
        }

        public GrayjayPlugin(PluginConfig config, string script, Dictionary<string, string?>? settings = null, string savedState = null, Options options = null)
        {
            _options = options ?? new Options();
            Config = config;
            _script = script;
            _savedState = savedState;
            Descriptor = new PluginDescriptor(config, null, null, settings ?? new Dictionary<string, string?>());

            HttpClient = new PluginHttpClient(this, null, _captcha);
            HttpClientAuth = new PluginHttpClient(this, _auth, _captcha);
        }
        public GrayjayPlugin(PluginDescriptor descriptor, string script, string? savedState = null, PluginHttpClient client = null, PluginHttpClient clientAuth = null, Options options = null)
        {
            _options = options ?? new Options();
            Config = descriptor.Config;
            Descriptor = descriptor;
            _script = script;
            _savedState = savedState;

            _auth = descriptor.GetAuth();
            _captcha = descriptor.GetCaptchaData();

            IsLoggedIn = _auth != null;

            if (client != null)
                client.SetPlugin(this);
            if (clientAuth != null)
                clientAuth.SetPlugin(this);

            HttpClient = client ?? new PluginHttpClient(this, null, _captcha);
            HttpClientAuth = clientAuth ?? new PluginHttpClient(this, _auth, _captcha);
        }


        public List<Package> GetPackages()
        {
            return _packages;
        }

        public GrayjayTestSystem GetTestSystem()
        {
            return new GrayjayTestSystem(this);
        }

        public void ReplaceDescriptorSettings(Dictionary<string, string> settings)
        {
            Descriptor.Settings = settings;
        }

        public void UpdateDescriptor(PluginDescriptor descriptor)
        {
            Descriptor = descriptor;
        }

        public void TriggerToast(string toast)
        {
            OnToast?.Invoke(Config, toast);
        }

        public V8ScriptEngine? GetUnderlyingEngine()
        {
            return _engine;
        }

        public PluginHttpClient GetHttpClientById(string id)
        {
            if (HttpClient.ClientID == id)
                return HttpClient;
            if (HttpClientAuth.ClientID == id)
                return HttpClientAuth;
            if (HttpClientOthers.ContainsKey(id))
                return HttpClientOthers[id];
            return null;
        }

        public void SetReloadData(string data = null)
        {
            if (data != null)
            {
                if (_declareOnEnable.ContainsKey("__reloadData"))
                    _declareOnEnable.Remove("__reloadData", out _);
            }
            else
                _declareOnEnable["__reloadData"] = data;
        }
        public string GetReloadData(bool orLast = false)
        {
            if (_declareOnEnable.ContainsKey("__reloadData"))
                return _declareOnEnable["__reloadData"];
            else if (orLast)
                return _usedReloadData;
            return null;
        }

        public void Initialize()
        {
            if (_stopped.IsCancellationRequested)
                _stopped = new CancellationTokenSource();
            List<string> startupLogs = new List<string>();
            var startupLogging = (PluginConfig config, string logs) =>
            {
                startupLogs.Add(logs);
            };
            OnLog += startupLogging;

            var flags = V8ScriptEngineFlags.AddPerformanceObject;
            if (_options.CaseInsensitive)
                flags = flags | V8ScriptEngineFlags.UseCaseInsensitiveMemberBinding;

            _engine = new V8ScriptEngine(flags);
            SetupEngine(_engine);
            BeforeInitialize?.Invoke(this);
            _engine.Execute(Resources.ScriptPolyfil);
            _engine.Execute(Resources.ScriptSource);

            PackageBridge bridgePackage = new PackageBridge(this, (log) => OnLog?.Invoke(Config, log));
            bridgePackage.Initialize(_engine);
            _packages.Add(bridgePackage);

            foreach(string package in Config.Packages ?? new List<string>())
            {
                Package pack = GetPackage(package);
                pack.Initialize(_engine);
                _packages.Add(pack);
            }
            foreach (string package in Config.PackagesOptional ?? new List<string>())
            {
                Package pack = GetPackage(package, true);
                if (pack != null)
                {
                    pack.Initialize(_engine);
                    _packages.Add(pack);
                }
            }


            if (!string.IsNullOrEmpty(Config.ScriptPublicKey) && !(Descriptor?.AppSettings?.Advanced?.AllowTamper ?? false))
            {
                if (!Config.VerifySignature(_script))
                    throw new PluginException(Config, "Invalid script signature");
            }

            _engine.Execute(_script);
            if (_options.IncludeStandardTests)
                _engine.Execute(Resources.ScriptTests);
            Capabilities = new PlatformClientCapabilities()
            {
                HasChannelSearch = (bool)_engine.Evaluate("!!source.searchChannels"),
                HasGetUserSubscriptions = (bool)_engine.Evaluate("!!source.getUserSubscriptions"),
                HasGetComments = (bool)_engine.Evaluate("!!source.getComments"),
                HasSearchSuggestions = (bool)_engine.Evaluate("!!source.searchSuggestions"),
                HasSearchPlaylists = (bool)_engine.Evaluate("!!source.searchPlaylists"),
                HasGetPlaylist = (bool)_engine.Evaluate("!!source.getPlaylist"),
                HasGetUserPlaylists = (bool)_engine.Evaluate("!!source.getUserPlaylists"),
                HasGetUserHistory = (bool)_engine.Evaluate("!!source.getUserHistory"),
                HasSearchChannelContents = (bool)_engine.Evaluate("!!source.searchChannelContents"),
                HasSaveState = (bool)_engine.Evaluate("!!source.saveState"),
                HasGetPlaybackTracker = (bool)_engine.Evaluate("!!source.getPlaybackTracker"),
                HasGetChannelUrlByClaim = (bool)_engine.Evaluate("!!source.getChannelUrlByClaim"),
                HasGetChannelTemplateByClaimMap = (bool)_engine.Evaluate("!!source.getChannelTemplateByClaimMap"),
                HasGetSearchCapabilities = (bool)_engine.Evaluate("!!source.getSearchCapabilities"),
                HasGetChannelCapabilities = (bool)_engine.Evaluate("!!source.getChannelCapabilities"),
                HasGetLiveEvents = (bool)_engine.Evaluate("!!source.getLiveEvents"),
                HasGetLiveChatWindow = (bool)_engine.Evaluate("!!source.getLiveChatWindow"),
                HasGetContentChapters = (bool)_engine.Evaluate("!!source.getContentChapters"),
                HasPeekChannelContents = (bool)_engine.Evaluate("!!source.peekChannelContents"),
                HasGetContentRecommendations = (bool)_engine.Evaluate("!!source.getContentRecommendations"),
                HasGetChannelPlaylists = (bool)_engine.Evaluate("!!source.getChannelPlaylists")
            };

            _engine.Execute("plugin.config = " + SerializeConfig());
            _engine.Execute("plugin.settings = parseSettings(" + SerializeSettings() + ")");

            OnLog -= startupLogging;

            _activePlugins.AddOrUpdate(_engine, this, (key, obj) => this);
            IsInitialized = true;
        }

        private void SetupEngine(V8ScriptEngine engine)
        {
            var timeoutIdGenerator = 0;
            var timeouts = new ConcurrentDictionary<int, Timer>();
            engine.Script.___setTimeout = new Func<ScriptObject, int, int>((func, delay) =>
            {
                var id = Interlocked.Increment(ref timeoutIdGenerator);
                var timer = new Timer(_ => {
                    try
                    {
                        timeouts.TryRemove(id, out var _);
                        func.Invoke(false);
                    }
                    catch(Exception ex) 
                    {
                        if (ex is ScriptException scriptEx)
                            OnScriptException?.Invoke(Config, scriptEx);
                        else
                        {
                            Logger.Error<GrayjayPlugin>("Uncaught script exception in timeout callback", ex);
                        }
                    }
                });
                timer.Change(delay, Timeout.Infinite);
                timeouts[id] = timer;
                return id;
            });
            engine.Script.___clearTimeout = new Action<int>((id) =>
            {
                if (timeouts.TryRemove(id, out var timer))
                    timer.Change(Timeout.Infinite, Timeout.Infinite);
            });
            engine.Execute(@"
                function setTimeout(func, delay) {
                    let args = Array.prototype.slice.call(arguments, 2);
                    return ___setTimeout(func.bind(globalThis, ...args), delay || 0);
                }
            ");
            engine.Execute(@"
               function clearTimeout(id) {
                    ___clearTimeout(id);
                }
            ");
        }

        public Package GetPackage(string name, bool allowNull = false)
        {
            var isOfficial = Config.IsOfficialAuthor();


            switch (name)
            {
                case "Http":
                    return new PackageHttp(this);
                case "HttpImp":
                    return new PackageHttpImp(this);
                case "Utilities":
                    return new PackageUtilities(this);
                case "DOMParser":
                    return new PackageDOMParser(this);
                case "JSDOM":
                    return new PackageJSDOM(this);
                case "Browser":
#if DEBUG
                    return new PackageBrowser(this);
#else
                    if (Config.IsOfficialAuthor())
                        return new PackageBrowser(this);
                    if (this.IsDevPlugin)
                        return new PackageBrowser(this);
                    if (allowNull)
                        return null;
                    throw new NotImplementedException($"Browser is only allowed for debug and official plugins due to security");
#endif
                    
                default:
                    if (allowNull)
                        return null;
                    throw new NotImplementedException($"Package [{name}] is not implemented");
            }
        }
        public Package GetPackageByVariable(string variableName)
        {
            return _packages.FirstOrDefault(x => x.VariableName == variableName);
        }

        public List<string> GetPackageVariables()
        {
            return _packages.Where(x => x.VariableName != null).Select(x => x.VariableName).ToList();
        }

        public void Test()
        {
            Initialize();
            Enable();
        }

        public virtual GrayjayPlugin GetCopy(bool privateCopy = false, Options options = null)
        {
            if (!privateCopy)
                return new GrayjayPlugin(Descriptor, _script, GetSavedState(), null, null, options ?? _options);
            else
                return new GrayjayPlugin(Descriptor.Config, _script, _settings, GetSavedState(), options ?? _options);
        }

        [JSDocs(0, "enable", "source.enable(...)", "")]
        public virtual void Enable()
        {
            lock (_enableLock)
            {
                if (IsEnabled)
                    return;
                if (!IsInitialized)
                    throw new InvalidOperationException("Call Initialize first");

                foreach (var toDeclare in _declareOnEnable)
                    RawExecute($"var {toDeclare.Key} = " + SerializeParameter(toDeclare.Value));

                string config = JsonSerializer.Serialize(Config, new JsonSerializerOptions()
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.CamelCase
                });
                string enableCall = $"source.enable({SerializeConfig()}, parseSettings({SerializeSettings()}), {SerializeParameter(_savedState)})";
                Stopwatch w = Stopwatch.StartNew();
                var result = RawEvaluate(enableCall);
                if (result is IJavaScriptObject promise && promise.Kind == JavaScriptObjectKind.Promise)
                    promise.ToV8ValueObjectBlocking(Config);

                if(_declareOnEnable.ContainsKey("__reloadData"))
                {
                    _usedReloadData = _declareOnEnable["__reloadData"];
                    Logger.Info<GrayjayPlugin>($"Plugin [{Config.Name}] enabled with reload data: {_usedReloadData}");
                    _declareOnEnable.Remove("__reloadData", out _);
                }

                IsEnabled = true;
                OnLog?.Invoke(Config, $"Enabled in [{w.Elapsed.TotalMilliseconds}ms] {((!string.IsNullOrEmpty(_savedState)) ? "with saved state" : "")}");
                w.Stop();
            }
        }
        public void EnsureEnabled()
        {
            if (!IsEnabled)
                Enable();
        }

        public virtual void Disable()
        {
            _stopped.Cancel();
            try
            {
                OnStopped?.Invoke(this);
            }
            catch(Exception ex) { }
            IsInitialized = false;
            IsEnabled = false;
            if(_engine != null)
                _activePlugins.TryRemove(_engine, out _);
            foreach (Package package in _packages ?? new List<Package>())
                package.Dispose();
            _engine?.Dispose();
            _engine = null;
            _packages.Clear();
        }

        public string? GetSavedState()
        {
            if (!Capabilities.HasSaveState)
                return null;

            EnsureEnabled();

            var res = _engine.Evaluate($"source.saveState()");
            if (res is Undefined)
                return null;

            return (string)res;
        }

        [JSDocs(1, "getHome", "source.getHome()", "")]
        public virtual IPager<PlatformContent> GetHome() => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.getHome()", (content) => { content.ID.PluginID = Config.ID; });
        });

        public virtual PlatformPlaylistDetails GetPlaylist(string url) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluateObject<PlatformPlaylistDetails>($"source.getPlaylist({SerializeParameter(url)})");
        });

        public virtual ResultCapabilities GetSearchCapabilities()
        {
            if (!Capabilities.HasGetSearchCapabilities)
            {
                return new ResultCapabilities()
                {
                    Types = new List<string>() { ResultCapabilities.TYPE_MIXED }
                };
            }

            try
            {
                if (_searchCapabilities == null)
                    _searchCapabilities = EvaluateObject<ResultCapabilities>("source.getSearchCapabilities()");
                return _searchCapabilities;
            }
            catch (Exception ex)
            {
                Logger.Error<GrayjayPlugin>($"Failed [{Config.Name}].getSearchCapabilities", ex);
                return new ResultCapabilities()
                {
                    Types = new List<string>() { ResultCapabilities.TYPE_MIXED }
                };
            }
        }

        [JSDocs(2, "search", "source.search()", "")]
        [JSDocsParameter("query", "", 0)]
        [JSDocsParameter("type", "", 1)]
        [JSDocsParameter("order", "", 2)]
        [JSDocsParameter("filters", "", 3)]
        public virtual IPager<PlatformContent> Search(string query, string? type = null, string? order = null, Dictionary<string, string[]>? filters = null) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.search({SerializeParameter(query)}, {SerializeParameter(type)}, {SerializeParameter(order)}, {SerializeParameter(filters)})", (content) => { content.ID.PluginID = Config.ID; });
        });

        [JSDocs(3, "searchChannels", "source.searchChannels()", "")]
        [JSDocsParameter("query", "", 0)]
        [JSDocsParameter("type", "", 1)]
        [JSDocsParameter("order", "", 2)]
        [JSDocsParameter("filters", "", 3)]
        public virtual IPager<PlatformAuthorLink> SearchChannels(string query, string? type = null, string? order = null, Dictionary<string, string[]>? filters = null) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformAuthorLink>($"source.searchChannels({SerializeParameter(query)}, {SerializeParameter(type)}, {SerializeParameter(order)}, {SerializeParameter(filters)})", (content) => { content.ID.PluginID = Config.ID; });
        });
        public virtual IPager<PlatformContent> SearchChannelsAsContent(string query) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformAuthorLink, PlatformContent>($"source.searchChannels({SerializeParameter(query)})", (content) =>
            {
                content.ID.PluginID = Config.ID;
                return new PlatformAuthorContent(content);
            });
        });


        [JSDocs(4, "searchPlaylists", "source.searchPlaylists()", "")]
        [JSDocsParameter("query", "", 0)]
        public virtual IPager<PlatformContent> SearchPlaylists(string query) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.searchPlaylists({SerializeParameter(query)})", (content) => { content.ID.PluginID = Config.ID; });
        });

        public virtual List<string> SearchSuggestions(string query) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluateObject<List<string>>($"source.searchSuggestions({SerializeParameter(query)})");
        });

        [JSDocs(5, "isContentDetailsUrl", "source.isContentDetailsUrl()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual bool IsContentDetailsUrl(string url)
        {
            EnsureEnabled();
            return (bool)_engine.Evaluate($"source.isContentDetailsUrl({SerializeParameter(url)})");
        }
        [JSDocs(6, "getContentDetails", "source.getContentDetails()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual IPlatformContentDetails GetContentDetails(string url) => WithIsBusy(() =>
        {
            EnsureEnabled();
            var result = EvaluateObject<IPlatformContentDetails>($"source.getContentDetails({SerializeParameter(url)})");
            result.ID.PluginID = Config.ID;
            return result;
        });
        [JSDocs(7, "getContentChapters", "source.getContentChapters()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual List<Chapter> GetContentChapters(string url) => WithIsBusy(() =>
        {
            if (!Capabilities.HasGetContentChapters)
                return new List<Chapter>();
            EnsureEnabled();
            return EvaluateObject<List<Chapter>>($"source.getContentChapters({SerializeParameter(url)})");
        });

        public virtual LiveChatWindowDescriptor GetLiveChatWindow(string url)
        {
            if (!Capabilities.HasGetLiveChatWindow)
                return null;
            EnsureEnabled();
            return EvaluateObject<LiveChatWindowDescriptor>($"source.getLiveChatWindow({SerializeParameter(url)})");
        }


        [JSDocs(8, "getContentRecommendations", "source.getContentRecommendations()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual IPager<PlatformContent> getContentRecommendations(string url)
        {
            if (!Capabilities.HasGetContentRecommendations)
                return null;
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.getContentRecommendations({SerializeParameter(url)})", (content) =>
            {
                content.ID.PluginID = Config.ID;
            });
        }



        [JSDocs(8, "isChannelUrl", "source.isChannelUrl()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual bool IsChannelUrl(string url)
            => (bool)_engine.Evaluate($"source.isChannelUrl({SerializeParameter(url)})");
        [JSDocs(9, "isPlaylistUrl", "source.isPlaylistUrl()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual bool IsPlaylistUrl(string url)
        {
            if (!Capabilities.HasGetPlaylist)
                return false;
            return (bool)_engine.Evaluate($"source.isPlaylistUrl({SerializeParameter(url)})");
        }
        [JSDocs(10, "getChannel", "source.getChannel()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual PlatformChannel GetChannel(string url) => WithIsBusy(() =>
        {
            EnsureEnabled();
            var channel = EvaluateObject<PlatformChannel>($"source.getChannel({SerializeParameter(url)})");
            channel.ID.PluginID = Config.ID;
            return channel;
        });

        public virtual ResultCapabilities GetChannelCapabilities()
        {
            if (!Capabilities.HasGetChannelCapabilities)
                return new ResultCapabilities()
                {
                    Types = new List<string>() { ResultCapabilities.TYPE_MIXED }
                };
            try
            {
                if (_channelCapabilities == null)
                    _channelCapabilities = EvaluateObject<ResultCapabilities>("source.getChannelCapabilities()");
                return _channelCapabilities;
            }
            catch(Exception ex)
            {
                Logger.Error<GrayjayPlugin>($"Failed [{Config.Name}].getChannelCapabilities", ex);
                return new ResultCapabilities()
                {
                    Types = new List<string>() { ResultCapabilities.TYPE_MIXED }
                };
            }
        }
        [JSDocs(11, "searchChannelContents", "source.searchChannelContents()", "")]
        [JSDocsParameter("channelUrl", "", 0)]
        [JSDocsParameter("query", "", 1)]
        public virtual IPager<PlatformContent> SearchChannelContents(string channelUrl, string query) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.searchChannelContents({SerializeParameter(channelUrl)}, {SerializeParameter(query)})", (content) =>
            {
                content.ID.PluginID = Config.ID;
            });
        });
        [JSDocs(12, "getChannelContents", "source.getChannelContents()", "")]
        [JSDocsParameter("channelUrl", "", 0)]
        [JSDocsParameter("type", "", 1)]
        [JSDocsParameter("order", "", 2)]
        [JSDocsParameter("filters", "", 3)]
        public virtual IPager<PlatformContent> GetChannelContents(string channelUrl, string? type = null, string? order = null, Dictionary<string, List<string>>? filters = null) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.getChannelContents({SerializeParameter(channelUrl)}, {SerializeParameter(type)}, {SerializeParameter(order)}, {SerializeParameter(filters)})", (content) =>
            {
                content.ID.PluginID = Config.ID;
            });
        });
        [JSDocs(12, "getChannelPlaylists", "source.getChannelPlaylists()", "")]
        [JSDocsParameter("channelUrl", "", 0)]
        public virtual IPager<PlatformContent> getChannelPlaylists(string channelUrl) => WithIsBusy(() =>
        {
            EnsureEnabled();
            if (!Capabilities.HasGetChannelPlaylists)
                return null;
            return EvaluatePager<PlatformContent>($"source.getChannelPlaylists({SerializeParameter(channelUrl)})", (content) =>
            {
                content.ID.PluginID = Config.ID;
            });
        });

        public virtual List<string> GetPeekChannelTypes()
        {
            if (!Capabilities.HasPeekChannelContents)
                return new List<string>();
            try
            {
                if (_peekChannelTypes != null)
                    return _peekChannelTypes;
                var arr = EvaluateObject<List<string>>("source.getPeekChannelTypes()");
                _peekChannelTypes = arr;
                return arr ?? new List<string>();
            }
            catch(Exception ex)
            {
                Logger.Error<GrayjayPlugin>("Peek channel contents getTypes failed", ex);
                return new List<string>();
            }
        }
        [JSDocs(13, "peekChannelContents", "source.peekChannelContents()", "")]
        [JSDocsParameter("channelUrl", "", 0)]
        [JSDocsParameter("type", "", 1)]
        public virtual List<PlatformContent> PeekChannelContents(string channelUrl, string type) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluateObject<List<PlatformContent>>($"source.peekChannelContents({SerializeParameter(channelUrl)}, {SerializeParameter(type)})");
        });

        [JSDocs(14, "getComments", "source.getcomments()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual IPager<PlatformComment> GetComments(string url) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return EvaluatePager<PlatformComment>($"source.getComments({SerializeParameter(url)})", (content) => { content.Author.ID.PluginID = Config.ID; });
        });

        public virtual IPager<PlatformComment> GetSubComments(PlatformComment comment) => WithIsBusy(() =>
        {
            EnsureEnabled();
            return comment.GetReplies() ?? EvaluatePager<PlatformComment>($"source.getSubComments({SerializeParameter(comment)})", (content) => { content.Author.ID.PluginID = Config.ID; });
        });

        public virtual PlaybackTracker? GetPlaybackTracker(string url) => WithIsBusy(() =>
        {
            EnsureEnabled();
            if (!Capabilities.HasGetPlaybackTracker)
                return null;
            return EvaluateObject<PlaybackTracker>($"source.getPlaybackTracker({SerializeParameter(url)})", true);
        });


        [JSDocs(15, "getUserSubscriptions", "source.getUserSubscriptions()", "")]
        public virtual List<string> GetUserSubscriptions() => WithIsBusy(() =>
        {
            if (!Capabilities.HasGetUserSubscriptions)
                return null;
            EnsureEnabled();
            return EvaluateObject<List<string>>($"source.getUserSubscriptions()");
        });
        [JSDocs(15, "getUserPlaylists", "source.getUserPlaylists()", "")]
        public virtual List<string> GetUserPlaylists() => WithIsBusy(() =>
        {
            if (!Capabilities.HasGetUserPlaylists)
                return null;
            EnsureEnabled();
            return EvaluateObject<List<string>>($"source.getUserPlaylists()");
        });
        [JSDocs(16, "getUserHistory", "source.getUserHistory()", "")]
        public virtual IPager<PlatformContent> getUserHistory() => WithIsBusy(() =>
        {
            if (!Capabilities.HasGetUserHistory)
                return null;
            EnsureEnabled();
            return EvaluatePager<PlatformContent>($"source.getUserHistory()", (content) =>
            {
                content.ID.PluginID = Config.ID;
            });
        });


        [JSDocs(17, "getLiveEvents", "source.getLiveEvents()", "")]
        [JSDocsParameter("url", "", 0)]
        public virtual IPager<PlatformLiveEvent> GetLiveEvents(string url) => WithIsBusy(() =>
        {
            if (!Capabilities.HasGetLiveEvents)
                return null;
            EnsureEnabled();
            var obj = EvaluateRawObject($"source.getLiveEvents({SerializeParameter(url)})");
            return new LiveEventPager(this, obj);
        });

        public int GetSubscriptionRateLimit()
        {
            var pluginRateLimit = Config.SubscriptionRateLimit;
            var settingsRateLimit = Descriptor.AppSettings.RateLimit.GetSubRateLimit();
            if (settingsRateLimit > 0)
            {
                if (pluginRateLimit > 0)
                    return Math.Min(pluginRateLimit, settingsRateLimit);
                else
                    return settingsRateLimit;

            }
            else
                return pluginRateLimit;
        }

        public T InterceptExceptions<T>(Func<T> act, string script = "")
        {
            try
            {
                return act();
            }
            catch (ScriptEngineException ex)
            {
                if(ex.ScriptExceptionAsObject != null && ex.ScriptExceptionAsObject is IJavaScriptObject jex)
                {
                    if(jex.PropertyNames.Contains("plugin_type"))
                    {
                        string pluginType = (string)jex.GetProperty("plugin_type");
                        ScriptException scriptEx;
                        switch(pluginType)
                        {
                            case "ReloadRequiredException":
                                scriptEx = ScriptReloadRequiredException.FromV8(this, ex, jex);
                                break;
                            case "CaptchaRequiredException":
                                scriptEx = ScriptCaptchaRequiredException.FromV8(this, ex, jex);
                                break;
                            default:
                                scriptEx = GetExceptionFromV8(pluginType, ExtractJSExceptionMessage(ex, jex));
                                break;
                        }
                        if(scriptEx != null)
                        {
                            OnScriptException?.Invoke(Config, scriptEx);
                            throw scriptEx;
                        }
                    }
                }
                string codeStripped = script;
                if (codeStripped != null)
                {
                    if (codeStripped.Contains("(") && codeStripped.Contains(")"))
                    {
                        int start = codeStripped.IndexOf("(");
                        int end = codeStripped.LastIndexOf(")");
                        codeStripped = codeStripped.Substring(0, start) + "(...)" + codeStripped.Substring(end + 1);
                    }
                }
                string stack = (ex.ErrorDetails.StartsWith(ex.Message) ? ex.ErrorDetails.Substring(ex.Message.Length).Trim() : null);
                throw new ScriptException(Config,
                    ((ex.Message.StartsWith("Error: ")) ? ex.Message.Substring("Error: ".Length) : ex.Message),
                    ex, stack, codeStripped);
            }
        }

        private string ExtractJSExceptionMessage(ScriptEngineException ex, IJavaScriptObject obj)
        {
            string lineInfo = $" (Unknown)[Unknown-Unknown]";
            if (!string.IsNullOrEmpty(ex.ErrorDetails))
            {
                return ex.ErrorDetails;
            }
            else
                return ex.Message;
        }

        private static Regex _regexScriptMessage = new Regex("Error:(.*?)\\n\\s*?at .*?\\[([0-9]*)\\]:([0-9]*):([0-9]*)");
        private static Regex _regexScriptStacktrace = new Regex("Error:(.*?)\\n\\s*?(at .*)");

        //TODO: move this to a different location
        public static ScriptException GetExceptionFromV8(PluginConfig config, IJavaScriptObject obj)
        {
            string ReadString(string property)
            {
                try { return obj.GetProperty(property) as string; }
                catch { return null; }
            }

            string pluginType = ReadString("plugin_type");
            string message = ReadString("msg") ?? ReadString("message");
            string stack = ReadString("stack");
            if (message == null)
            {
                try { message = obj.InvokeMethod("toString") as string; }
                catch { }
            }
            message ??= "Promise was rejected with a JavaScript object without an error message";

            return pluginType != null
                ? GetExceptionFromV8(config, pluginType, message, stack: stack)
                : new ScriptException(config, "P: " + message, stack: stack);
        }
        private ScriptException GetExceptionFromV8(string pluginType, string msg, Exception innerEx = null, string stack = null, string code = null) => GetExceptionFromV8(Config, pluginType, msg, innerEx, stack, code);
        private static ScriptException GetExceptionFromV8(PluginConfig config, string pluginType, string msg, Exception innerEx = null, string stack = null, string code = null)
        {
            Match m = _regexScriptMessage.Match(msg);
            int line = -1;
            int col = -1;
            if (m.Success)
            {
                msg = m.Groups[1].Value.Trim();
                var u = m.Groups[2].Value;
                if (int.TryParse(m.Groups[3].Value, out line))
                    if (int.TryParse(m.Groups[4].Value, out col))
                        msg = msg + $" (Line {line}, Col {col})";
                Match stackRegex = _regexScriptStacktrace.Match(msg);
                if (stackRegex.Success)
                    stack = stackRegex.Groups[1].Value.Trim();
            }
            switch(pluginType)
            {
                case "ScriptException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "CriticalException":
                    return new ScriptCriticalException(config, msg, innerEx, stack, code);
                case "AgeException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "UnavailableException":
                    return new ScriptUnavailableException(config, msg, innerEx, stack, code);
                case "ScriptLoginRequiredException":
                    return new ScriptLoginRequiredException(config, msg, innerEx, stack, code);
                case "ScriptExecutionException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "ScriptCompilationException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "ScriptImplementationException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "ScriptTimeoutException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                case "NoInternetException":
                    return new ScriptException(config, msg, innerEx, stack, code);
                default:
                    return new ScriptException(config, msg, innerEx, stack, code);

            }
        }

        public void RawExecute(string script)
        {
            InterceptExceptions<object>(() =>
            {
                _engine.Execute(script);
                return null;
            });
        }
        public dynamic RawEvaluate(string script)
        {
            return InterceptExceptions<dynamic>(() =>
            {
                return _engine.Evaluate(script);
            });
        }

        private Task<IJavaScriptObject> EvaluateRawObjectAsync(string script, bool nullable = false)
        {
            var obj = InterceptExceptions<IJavaScriptObject>(() =>
            {
                var obj = (IJavaScriptObject)_engine.Evaluate(script);
                if (obj == null && nullable)
                    return obj;
                if (!(obj is IJavaScriptObject))
                    throw new InvalidCastException($"Found {obj?.GetType()?.Name}, expected IJavaScriptObject");
                return obj;
            }, script);
            if(obj.Kind == JavaScriptObjectKind.Promise)
            {
                return obj.ToV8ValueObjectAsync<IJavaScriptObject>(Config);
            }
            return Task.FromResult(obj);
        }
        public IJavaScriptObject EvaluateRawObject(string script, bool nullable = false)
        {
            return InterceptExceptions<IJavaScriptObject>(() =>
            {
                var obj = (IJavaScriptObject)_engine.Evaluate(script);
                if (obj == null && nullable)
                    return obj;
                if (!(obj is IJavaScriptObject))
                    throw new InvalidCastException($"Found {obj?.GetType()?.Name}, expected IJavaScriptObject");

                if(obj.Kind == JavaScriptObjectKind.Promise)
                {
                    return obj.ToV8ValueObjectBlocking<IJavaScriptObject>(Config);
                }

                return obj;
            }, script);
        }
        private T EvaluateObject<T>(string js, bool nullable = false)
        {
            var obj = EvaluateRawObject(js, nullable);
            if (obj == null && nullable)
                return default(T);
            return V8Converter.ConvertValue<T>(this, obj);
        }
        private IPager<T> EvaluatePager<T>(string js, Action<T> modifier = null)
        {
            var obj = EvaluateRawObject(js);
            return new V8Pager<T>(this, obj, modifier);
        }
        private IPager<R> EvaluatePager<T, R>(string js, Func<T, R> modifier)
        {
            var obj = EvaluateRawObject(js);
            return new V8Pager<T, R>(this, obj, modifier);
        }


        public void ValidateUrlOrThrow(string url)
        {
            var allowed = Config.IsUrlAllowed(url);
            if (!allowed)
                throw new ScriptException(Config, "Attempted to access non-whitelisted url: " + url);
        }

        private T WithIsBusy<T>(Func<T> work)
        {
            Stopwatch sw = (OnBusyCallEnd != null) ? Stopwatch.StartNew() : null;
            string caller = (OnBusyCallStart != null || OnBusyCallEnd != null) ? (new System.Diagnostics.StackTrace()).GetFrame(1).GetMethod().Name : null;

            try
            {
                if (OnBusyCallStart != null) OnBusyCallStart?.Invoke(Config, caller);

                lock (_busyLock)
                {
                    _busyCount++;
                }
                return work();
            }
            finally
            {
                lock(_busyLock)
                {
                    _busyCount--;
                }

                if (OnBusyCallEnd != null) OnBusyCallEnd?.Invoke(Config, caller, (long)sw.Elapsed.TotalMilliseconds);
                sw?.Stop();
            }
        }

        public void Dispose()
        {
            Disable();
        }


        private string SerializeConfig()
        {
            return JsonSerializer.Serialize(Config, new JsonSerializerOptions()
            {
                WriteIndented = true,
                PropertyNamingPolicy = JsonNamingPolicy.CamelCase
            });
        }
        private string SerializeSettings()
        {
            return SerializeParameter(_settings.ToDictionary(x => x.Key, y =>
            {
                if (y.Value == "")
                    return null;
                //TODO: Workaround..
                if (y.Value == "True")
                    return "true";
                if (y.Value == "False")
                    return "false";
                return y.Value;
            }));
        }
        private static string SerializeParameter(object? obj)
        {
            if (obj == null)
                return "null";
            string parameterJson = JsonSerializer.Serialize(obj, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            return parameterJson;
        }

        public static GrayjayPlugin FromFiles(string configPath, string scriptPath, Dictionary<string, string> settings = null)
        {
            PluginConfig config = JsonSerializer.Deserialize<PluginConfig>(File.ReadAllText(configPath), new JsonSerializerOptions()
            {
                PropertyNameCaseInsensitive = true
            });
            string script = File.ReadAllText(scriptPath);

            return new GrayjayPlugin(config, script, settings);
        }
        public static GrayjayPlugin FromUrl(string configUrl)
        {
            PluginConfig config = null;

            using (WebClient client = new WebClient())
            {
                string configJson = client.DownloadString(configUrl);
                if (string.IsNullOrEmpty(configJson.Trim()))
                    throw new ArgumentException($"No config found on url {configUrl}");
                config = JsonSerializer.Deserialize<PluginConfig>(configJson, new JsonSerializerOptions()
                {
                    PropertyNameCaseInsensitive = true
                })!;
            }

            return FromConfig(config);
        }
        public static GrayjayPlugin FromConfig(PluginConfig config, Options options = null)
        {
            if (config.ScriptUrl == null)
                throw new ArgumentException("No script url configured");

            string scriptUrl = config.ScriptUrl;
            if (scriptUrl.StartsWith(".")) //TODO: proper parsing
                scriptUrl = config.AbsoluteScriptUrl;

            string script = null;
            using (WebClient client = new WebClient())
                script = client.DownloadString(scriptUrl);

            return new GrayjayPlugin(config, script, null, null, options);
        }


        public static GrayjayPlugin GetObjectPlugin(IJavaScriptObject obj)
        {
            return GetObjectPlugin(obj);
        }
        public static GrayjayPlugin GetEnginePlugin(ScriptEngine engine)
        {
            GrayjayPlugin plugin = null;
            if (_activePlugins.TryGetValue(engine, out plugin))
                return plugin;
            return null;
        }

        public static List<JSCallDocs> GetJSDocs()
        {
            return typeof(GrayjayPlugin).GetMethods().Select(x =>
            {
                var attr = x.GetCustomAttribute<JSDocsAttribute>();
                var parameters = x.GetCustomAttributes<JSDocsParameterAttribute>().OrderBy(x => x.Order).ToArray();

                return (x, attr, parameters);
            }).Where(x => x.attr != null)
            .OrderBy(x => x.attr.Order)
            .Select(y => new JSCallDocs(y.attr?.Name ?? y.x.Name, y.attr.Code, y.attr.Description, 
                y.parameters?.Select(z=>new JSParameterDocs(z.Name, z.Description))?.ToList() ?? new List<JSParameterDocs>(), 
                y.x.GetCustomAttribute<JSOptionalAttribute>() != null, null))
            .ToList();
        }

        private static List<(JSCallDocs, MethodInfo)> _jsDocsMethodsCache = null;
        public static List<(JSCallDocs, MethodInfo)> GetJSDocsMethods()
        {
            if(_jsDocsMethodsCache == null)
                _jsDocsMethodsCache = typeof(GrayjayPlugin).GetMethods().Select(x =>
                {
                    var attr = x.GetCustomAttribute<JSDocsAttribute>();
                    var parameters = x.GetCustomAttributes<JSDocsParameterAttribute>().OrderBy(x => x.Order).ToArray();

                    return (x, attr, parameters);
                }).Where(x => x.attr != null)
                .OrderBy(x => x.attr.Order)
                .Select(y => (new JSCallDocs(y.attr?.Name ?? y.x.Name, y.attr.Code, y.attr.Description,
                    y.parameters?.Select(z => new JSParameterDocs(z.Name, z.Description))?.ToList() ?? new List<JSParameterDocs>(),
                    y.x.GetCustomAttribute<JSOptionalAttribute>() != null, null), y.x))
                .ToList();
            return _jsDocsMethodsCache;
        }

        [Serializable]
        public class JSCallDocs
        {
            public string Title { get; set; }
            public string Code { get; set; }
            public string Description { get; set; }
            public List<JSParameterDocs> Parameters { get; set; }
            public bool IsOptional { get; set; } = false;
            public string DocsUrl { get; set; } = null;

            public JSCallDocs(string title, string code, string description, List<JSParameterDocs> parameters, bool isOptional = false, string docsUrl = null)
            {
                Title = title;
                Code = code;
                Description = description;
                Parameters = parameters;
                IsOptional = isOptional;
                DocsUrl = docsUrl;
            }
        }

        [Serializable]
        public class JSParameterDocs
        {
            public string Name { get; set; }
            public string Description { get; set; }

            public JSParameterDocs(string name, string description)
            {
                Name = name;
                Description = description;
            }
        }

        public class PlatformClientCapabilities
        {
            public bool HasChannelSearch { get; set; }
            public bool HasGetComments { get; set; }
            public bool HasGetUserSubscriptions { get; set; }
            public bool HasSearchSuggestions { get; set; }
            public bool HasSearchPlaylists { get; set; }
            public bool HasGetPlaylist { get; set; }
            public bool HasGetUserPlaylists { get; set; }
            public bool HasGetUserHistory { get; set; }
            public bool HasSearchChannelContents { get; set; }
            public bool HasSaveState { get; set; }
            public bool HasGetPlaybackTracker { get; set; }
            public bool HasGetChannelUrlByClaim { get; set; }
            public bool HasGetChannelTemplateByClaimMap { get; set; }
            public bool HasGetSearchCapabilities { get; set; }
            public bool HasGetChannelCapabilities { get; set; }
            public bool HasGetLiveEvents { get; set; }
            public bool HasGetLiveChatWindow { get; set; }
            public bool HasGetContentChapters { get; set; }
            public bool HasPeekChannelContents { get; set; }
            public bool HasGetContentRecommendations { get; set; }
            public bool HasGetChannelPlaylists { get; set; }
        }
    }

    public partial class PluginHttpClient : ManagedHttpClient
    {
        private readonly HttpMessageHandler? _renewalHandler;
        private long? _authLoginGeneration;
        private GrayjayPlugin _plugin;
        private ManagedHttpClient _client = new ManagedHttpClient();
        private SourceAuth _auth;
        private SourceCaptcha _captcha;


        public string ClientID { get; } = Guid.NewGuid().ToString();

        public bool DoUpdateCookies { get; set; } = true;
        public bool DoApplyCookies { get; set; } = true;
        public bool DoAllowNewCookies { get; set; } = true;

        public bool IsLoggedIn => _auth != null && (_plugin?.Descriptor == null ||
            (_authLoginGeneration == _plugin.Descriptor.AuthLoginGeneration));

        private Dictionary<string, Dictionary<string, string>> _currentCookieMap = null;
        private Dictionary<string, Dictionary<string, string>> _otherCookieMap = null;

        public void SetPlugin(GrayjayPlugin plugin)
        {
            _plugin = plugin;
            _authLoginGeneration ??= plugin.Descriptor.AuthLoginGeneration;
        }

        public PluginHttpClient(GrayjayPlugin plugin, SourceAuth auth = null, SourceCaptcha captcha = null, HttpMessageHandler? renewalHandler = null)
        {
            _plugin = plugin;
            _renewalHandler = renewalHandler;
            _authLoginGeneration = plugin?.Descriptor.AuthLoginGeneration;
            UseCookies = auth == null;
            _auth = auth;
            _currentHeaderMap = (auth?.Headers ?? new()).ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value));
            _captcha = captcha;

            _currentCookieMap = new Dictionary<string, Dictionary<string, string>>();
            _otherCookieMap = new Dictionary<string, Dictionary<string, string>>();
            if (auth?.CookieMap?.Any() ?? false)
            {
                foreach (var domainCookies in auth.CookieMap)
                    _currentCookieMap[domainCookies.Key] = new Dictionary<string, string>(domainCookies.Value);
            }
            if (captcha?.CookieMap?.Any() ?? false)
            {
                foreach (var domainCookies in captcha.CookieMap)
                {
                    if (_currentCookieMap.ContainsKey(domainCookies.Key))
                    {
                        foreach (var cookie in domainCookies.Value)
                            _currentCookieMap[domainCookies.Key][cookie.Key] = cookie.Value;
                    }
                    else
                        _currentCookieMap[domainCookies.Key] = new Dictionary<string, string>(domainCookies.Value);
                }
            }
        }

        private static Dictionary<string, string> ParseCookies(IEnumerable<string> headerValues)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);

            foreach (var hv in headerValues)
            {
                foreach (var part in hv.Split(';'))
                {
                    var s = part.Trim();
                    if (s.Length == 0) continue;

                    var eq = s.IndexOf('=');
                    if (eq <= 0) continue;

                    var name = s.Substring(0, eq).Trim();
                    var value = s.Substring(eq + 1).Trim();

                    if (name.Length == 0) continue;
                    dict[name] = value;
                }
            }

            return dict;
        }

        public static IPluginAuthCookieSource? AuthCookieSource { get; set; }

        private bool SyncStoredAuthCookies(Uri uri)
        {
            var descriptor = _plugin?.Descriptor;
            var rules = _plugin?.Config.GetPlatformAuthentication()?.CookieRefresh;
            if (!IsLoggedIn || !DoApplyCookies || !DoUpdateCookies || descriptor == null || rules == null ||
                uri.Scheme != Uri.UriSchemeHttps || !_plugin.Config.IsUrlAllowed(uri.AbsoluteUri)) return false;
            lock (descriptor.AuthRefreshLock)
            {
                var expected = descriptor.AuthEncrypted;
                if (expected == null) return false;
                var current = descriptor.GetAuth();
                if (current == null) return false;
                bool renewed = false;
                var applied = descriptor.TryRefreshAuth(expected, null, () =>
                {
                    lock (_currentCookieMap)
                        foreach (var (domain, rule) in rules)
                        {
                            if (!uri.Host.MatchesDomain(domain) || !PluginAuthCookieRefresh.MatchesLogin(_auth, current, domain, rule) ||
                                !current.CookieMap.TryGetValue(domain, out var source) || !_currentCookieMap.TryGetValue(domain, out var target)) continue;
                            foreach (var name in rule.Cookies)
                                if (source.TryGetValue(name, out var value))
                                {
                                    if (!DoAllowNewCookies && !target.ContainsKey(name)) continue;
                                    renewed |= !target.TryGetValue(name, out var previous) || previous != value;
                                    target[name] = value;
                                }
                                else target.Remove(name);
                        }
                }, _authLoginGeneration);
                return applied && renewed;
            }
        }

        public override void BeforeRequest(HttpRequestMessage request)
        {
            if (_auth != null && !IsLoggedIn) return;
            SyncStoredAuthCookies(request.RequestUri);
            var domain = request.RequestUri.Host.ToLower();
            var auth = _auth;

            if (auth != null && (request.Options.TryGetValue(new HttpRequestOptionsKey<bool>("Grayjay.AuthHeaders"), out var applyHeaders) ? applyHeaders : DoApplyAuthHeaders))
            {
                foreach (var header in CurrentAuthHeaders().Where(x => domain.MatchesDomain(x.Key)).SelectMany(x => x.Value).ToList())
                {
                    if (request.Headers.Contains(header.Key))
                        request.Headers.Remove(header.Key);
                    request.Headers.Add(header.Key, header.Value);
                }
            }

            if (DoApplyCookies)
            {
                if (_currentCookieMap.Any())
                {
                    var cookiesToApply = new Dictionary<string, string>();
                    lock (_currentCookieMap)
                    {
                        foreach (var cookie in _currentCookieMap.Where(x => domain.MatchesDomain(x.Key)).SelectMany(x => x.Value))
                            cookiesToApply[cookie.Key] = cookie.Value;
                    }

                    if (cookiesToApply.Count > 0)
                    {
                        var existing = request.Headers.TryGetValues("Cookie", out var values)
                            ? ParseCookies(values)
                            : new Dictionary<string, string>(StringComparer.Ordinal);

                        foreach (var kv in cookiesToApply)
                            existing[kv.Key] = kv.Value;

                        request.Headers.Remove("Cookie");
                        var cookieString = string.Join("; ", existing.Select(kv => $"{kv.Key}={kv.Value}"));
                        request.Headers.Add("Cookie", cookieString);
                    }
                }
            }

            if (_plugin != null)
                _plugin.ValidateUrlOrThrow(request.RequestUri.AbsoluteUri);
            else
                throw new NotImplementedException();
        }

        
        public void ApplyHeaders(Uri url, HttpHeaders headers, bool applyAuth = false, bool applyOtherCookies = false, bool? authHeaders = null)
        {
            if (applyAuth && _auth != null && !IsLoggedIn) return;
            if (applyAuth) SyncStoredAuthCookies(url);
            var domain = url.Host.ToLower();
            var auth = _auth;

            if (applyAuth && auth != null && (authHeaders ?? DoApplyAuthHeaders))
            {
                foreach (var header in CurrentAuthHeaders().Where(x => domain.MatchesDomain(x.Key)).SelectMany(x => x.Value).ToList())
                    headers[header.Key] = header.Value;
            }

            if (DoApplyCookies && (applyAuth || applyOtherCookies))
            {
                var cookiesToApply = new Dictionary<string, string>();

                if(applyOtherCookies)
                {
                    lock(_otherCookieMap)
                    {
                        foreach (var cookie in _otherCookieMap.Where(x => domain.MatchesDomain(x.Key)).SelectMany(x => x.Value))
                            cookiesToApply[cookie.Key] = cookie.Value;
                    }
                }

                if (applyAuth)
                {
                    lock (_currentCookieMap)
                    {
                        foreach (var cookie in _currentCookieMap.Where(x => domain.MatchesDomain(x.Key)).SelectMany(x => x.Value))
                            cookiesToApply[cookie.Key] = cookie.Value;
                    }
                }

                if (cookiesToApply?.Any() ?? false)
                {
                    var cookieString = string.Join("; ", cookiesToApply.Select(x => x.Key + "=" + x.Value));

                    var existingCookies = headers.Contains("Cookie") ? headers["Cookie"] : null;
                    if (!string.IsNullOrEmpty(existingCookies))
                    {
                        var merged = ParseCookies(new[] { existingCookies });
                        foreach (var cookie in cookiesToApply) merged[cookie.Key] = cookie.Value;
                        headers["Cookie"] = string.Join(";", merged.Select(c => c.Key + "=" + c.Value));
                    }
                    else
                        headers.Add("Cookie", cookieString);
                    /*
                    var existingCookies = request.Headers[HttpRequestHeader.Cookie];
                    if (existingCookies?.Any() ?? false)
                        request.Headers[HttpRequestHeader.Cookie] = existingCookies.Trim(';') + ";" + cookieString;
                    else
                        request.Headers[HttpRequestHeader.Cookie] = cookieString;
                    */
                }
            }
        }
        public void ProcessRequest(string method, int responseCode, Uri url, HttpHeaders headers)
        {
            ProcessResponseCookies(method, responseCode, url, headers);
        }

        private bool ProcessResponseCookies(string method, int responseCode, Uri url, HttpHeaders headers)
        {
            if (_auth != null && !IsLoggedIn) return false;
            if (!DoUpdateCookies) return true;
            var domain = url.Host.ToLowerInvariant();
            var defaultDomain = domain;
            var authChanges = new List<PluginAuthCookie>();
            lock (_currentCookieMap)
            lock (_otherCookieMap)
            {
                foreach (var header in headers.Where(h => h.Key.Equals("set-cookie", StringComparison.OrdinalIgnoreCase)))
                {
                    var fields = header.Value?.Split(';');
                    if (fields == null || fields.Length == 0) continue;
                    var equals = fields[0].IndexOf('=');
                    if (equals <= 0) continue;
                    var name = fields[0].Substring(0, equals).Trim();
                    var value = fields[0].Substring(equals + 1).Trim();
                    var attributes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var field in fields.Skip(1))
                    {
                        var index = field.IndexOf('=');
                        attributes[(index < 0 ? field : field.Substring(0, index)).Trim()] = index < 0 ? "" : field.Substring(index + 1).Trim();
                    }
                    var scope = attributes.TryGetValue("domain", out var declared) ? "." + declared.TrimStart('.').ToLowerInvariant() : defaultDomain;
                    try { if (!domain.MatchesDomain(scope)) continue; }
                    catch (InvalidOperationException) { continue; }
                    var expired = value.Length == 0 ||
                        (attributes.TryGetValue("max-age", out var age) && long.TryParse(age, out var seconds) && seconds <= 0) ||
                        (!attributes.ContainsKey("max-age") && attributes.TryGetValue("expires", out var expiry) &&
                            DateTimeOffset.TryParse(expiry, out var until) && until <= DateTimeOffset.UtcNow);
                    var cookiePolicy = _plugin?.Config.GetPlatformAuthentication()?.CookieRefresh;
                    var protectedCookie = _auth != null && cookiePolicy?.Any(p => domain.MatchesDomain(p.Key) &&
                        (p.Value.Cookies.Contains(name) || p.Value.IdentityCookies.Contains(name))) == true;
                    if (protectedCookie)
                    {
                        if (attributes.ContainsKey("partitioned")) continue;
                        var defaultPath = url.AbsolutePath.Substring(0, Math.Max(0, url.AbsolutePath.LastIndexOf('/')));
                        var path = attributes.TryGetValue("path", out var declaredPath) ? declaredPath : defaultPath;
                        double? expiresAt = null;
                        if (attributes.TryGetValue("max-age", out var lifetime) && long.TryParse(lifetime, out var maxAge))
                            expiresAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + Math.Clamp(maxAge, -1, 60L * 60 * 24 * 366 * 10);
                        else if (attributes.TryGetValue("expires", out var expiryText) && DateTimeOffset.TryParse(expiryText, out var expiryDate))
                            expiresAt = expiryDate.ToUnixTimeSeconds();
                        var sameSite = attributes.GetValueOrDefault("samesite")?.ToLowerInvariant() switch
                        { "none" => "None", "lax" => "Lax", "strict" => "Strict", _ => null };
                        authChanges.Add(new(scope, name, expired ? null : value, path.Length == 0 ? "/" : path,
                            Secure: attributes.ContainsKey("secure"), HttpOnly: attributes.ContainsKey("httponly"),
                            ExpiresUnixSeconds: expiresAt, SameSite: sameSite));
                        continue;
                    }
                    var jar = _auth != null || _currentCookieMap.Count != 0 ? _currentCookieMap : _otherCookieMap;
                    if (!jar.TryGetValue(scope, out var cookies)) jar[scope] = cookies = new();
                    if (expired) cookies.Remove(name);
                    else if (cookies.ContainsKey(name) || DoAllowNewCookies) cookies[name] = value;
                }
            }
            if (_auth != null && PluginAuthCookieRefresh.ChangesIdentity(_plugin.Config, url, _auth, authChanges)) return false;
            PersistResponseAuthCookies(url, authChanges);
            SyncStoredAuthCookies(url);
            return true;
        }

        public override void AfterRequest(HttpResponseMessage response)
        {
            ProcessRequest(response.RequestMessage.Method.Method, (int)response.StatusCode,
                response.RequestMessage.RequestUri, new HttpHeaders(response.Headers));
        }

        private void PersistResponseAuthCookies(Uri uri, IReadOnlyList<PluginAuthCookie> changes)
        {
            var descriptor = _plugin?.Descriptor;
            if (!IsLoggedIn || descriptor == null || !DoApplyCookies || !DoUpdateCookies ||
                _plugin.Config.GetPlatformAuthentication()?.CookieRefresh == null) return;
            lock (descriptor.AuthRefreshLock)
            {
                var expected = descriptor.AuthEncrypted;
                if (expected == null) return;
                var current = descriptor.GetAuth();
                if (current == null) return;
                var updated = PluginAuthCookieRefresh.MergeResponseCookies(_plugin.Config, uri, _auth, current, changes, DoAllowNewCookies);
                if (updated != null && descriptor.TryRefreshAuth(expected, updated, () => { }, _authLoginGeneration))
                {
                    var committed = descriptor.AuthEncrypted;
                    try
                    {
                        AuthCookieSource?.ApplyCookies(_plugin.Config, _auth, updated, changes,
                            () => IsLoggedIn && descriptor.AuthEncrypted == committed);
                    }
                    catch { }
                }
            }
        }



    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
    public class JSDocsAttribute : Attribute
    {
        public int Order { get; }
        public string Name { get; set; }
        public string Code { get; }
        public string Description { get; }

        public JSDocsAttribute(int order, string name, string code, string description)
        {
            Order = order;
            Name = name;
            Code = code;
            Description = description;
        }
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = false)]
    public class JSOptionalAttribute : Attribute
    {
    }

    [AttributeUsage(AttributeTargets.Method, Inherited = false, AllowMultiple = true)]
    public class JSDocsParameterAttribute : Attribute
    {
        public string Name { get; }
        public string Description { get; }
        public int Order { get; }

        public JSDocsParameterAttribute(string name, string description, int order = 0)
        {
            Name = name;
            Description = description;
            Order = order;
        }
    }
}
