using Grayjay.Engine.Setting;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace Grayjay.Engine
{
    public class PluginDescriptor
    {
        public PluginConfig Config { get; set; }
        public Dictionary<string, string?> Settings { get; set; } = new Dictionary<string, string?>();
        public PluginAppSettings AppSettings { get; set; } = new PluginAppSettings();

        public string AuthEncrypted { get; private set; } = null;
        private string _authEncryptedLast = null;
        public string CaptchaEncrypted { get; private set; } = null;
        private string _captchaEncryptedLast = null;

        public List<string> Flags { get; set; }

        public event Action OnAuthChanged;
        public event Action OnCaptchaChanged;
        public event Action OnAuthRefreshed;
        private readonly object _authLock = new();
        internal long AuthLoginGeneration { get; private set; }
        internal readonly object AuthRefreshLock = new();
        internal readonly object AuthRenewalLock = new();
        [System.Text.Json.Serialization.JsonInclude]
        public DateTimeOffset AuthRenewalNotBefore { get; private set; }
        public event Action OnAuthRenewalDeferred;

        internal void DeferAuthRenewal(TimeSpan delay)
        {
            var deadline = DateTimeOffset.UtcNow.AddSeconds(Math.Clamp(delay.TotalSeconds, 60, 86400));
            lock (_authLock)
            {
                if (deadline <= AuthRenewalNotBefore) return;
                AuthRenewalNotBefore = deadline;
            }
            OnAuthRenewalDeferred?.Invoke();
        }

        public bool HasLoggedIn => !string.IsNullOrEmpty(AuthEncrypted);
        public bool HasCaptcha => !string.IsNullOrEmpty(CaptchaEncrypted);

        public SourceAuth GetAuth()
        {
            lock (_authLock)
            {
                if (string.IsNullOrEmpty(AuthEncrypted)) return null;
                if (Encryption == null) throw new InvalidOperationException("No encryption provider set");
                try
                {
                    return JsonSerializer.Deserialize<SourceAuth>(Encryption.Decrypt(AuthEncrypted));
                }
                catch
                {
                    AuthEncrypted = null;
                    return null;
                }
            }
        }

        public sealed class LoginAuthCheckpoint
        {
            internal readonly PluginDescriptor Descriptor;
            internal readonly long Generation;
            internal readonly string? Ciphertext;
            internal LoginAuthCheckpoint(PluginDescriptor descriptor, long generation, string? ciphertext)
                => (Descriptor, Generation, Ciphertext) = (descriptor, generation, ciphertext);
        }

        public LoginAuthCheckpoint CaptureLoginAuthCheckpoint()
        {
            lock (_authLock) return new(this, AuthLoginGeneration, AuthEncrypted);
        }

        public bool TrySetLoginAuth(LoginAuthCheckpoint checkpoint, SourceAuth auth)
        {
            lock (_authLock)
            {
                if (!ReferenceEquals(checkpoint.Descriptor, this) || checkpoint.Generation != AuthLoginGeneration ||
                    checkpoint.Ciphertext != AuthEncrypted) return false;
                if (Encryption == null) throw new InvalidOperationException("No encryption provider set");
                var encrypted = Encryption.Encrypt(JsonSerializer.Serialize(auth));
                AuthLoginGeneration++;
                AuthEncrypted = encrypted;
            }
            OnAuthChanged?.Invoke();
            return true;
        }

        public void SetAuth(SourceAuth auth)
        {
            lock (_authLock)
            {
                if (Encryption == null) throw new InvalidOperationException("No encryption provider set");
                AuthLoginGeneration++;
                if (auth == null)
                {
                    AuthEncrypted = null;
                    return;
                }
                AuthEncrypted = Encryption.Encrypt(JsonSerializer.Serialize(auth));
            }
            OnAuthChanged?.Invoke();
        }

        internal bool TryRefreshAuth(string expected, SourceAuth? auth, Action apply, long? loginGeneration = null)
        {
            lock (_authLock)
            {
                if (expected == null || AuthEncrypted != expected || (loginGeneration.HasValue && loginGeneration != AuthLoginGeneration)) return false;
                if (auth != null) AuthEncrypted = Encryption.Encrypt(JsonSerializer.Serialize(auth));
                apply();
            }
            if (auth != null) OnAuthRefreshed?.Invoke();
            return true;
        }

        public Dictionary<string, string?> GetSettingsWithDefaults()
        {
            var map = new Dictionary<string, string?>(Settings);
            foreach(var field in Config.Settings)
            {
                if (!map.ContainsKey(field.VariableOrName) || map[field.VariableOrName] == null)
                    map[field.VariableOrName] = field.Default;
            }
            return map;
        }

        public SourceCaptcha GetCaptchaData()
        {
            if (string.IsNullOrEmpty(CaptchaEncrypted))
                return null;
            if (Encryption == null)
                throw new InvalidOperationException("No encryption provider set");
            try
            {
                var captcha = Encryption.Decrypt(CaptchaEncrypted);
                return JsonSerializer.Deserialize<SourceCaptcha>(captcha);
            }
            catch(Exception ex)
            {
                CaptchaEncrypted = null;
                return null;
            }
            finally
            {
                if (_captchaEncryptedLast != CaptchaEncrypted)
                    OnCaptchaChanged?.Invoke();
                _captchaEncryptedLast = CaptchaEncrypted;
            }
        }
        public void SetCaptchaData(SourceCaptcha captcha)
        {
            if (Encryption == null)
                throw new InvalidOperationException("No encryption provider set");
            string json = JsonSerializer.Serialize(captcha);
            CaptchaEncrypted = Encryption.Encrypt(json);
        }


        public PluginDescriptor(PluginConfig config, string authEncrypted = null, string captchaEncrypted = null, Dictionary<string, string?> settings = null, DateTimeOffset authRenewalNotBefore = default)
        {
            this.Config = config;
            this.AuthEncrypted = authEncrypted;
            this.AuthRenewalNotBefore = authRenewalNotBefore;
            this.CaptchaEncrypted = captchaEncrypted;
            this.Flags = new List<string>();
            this.Settings = settings ?? new Dictionary<string, string?>();
        }


        public SettingsObject<Dictionary<string, string>> GetSettingsObject()
        {
            List<SettingsField> fields = new List<SettingsField>();
            Dictionary<string, string> currentSettings = new Dictionary<string, string>();
            SettingsFieldGroup lastGroup = null;
            foreach(var setting in Config.Settings)
            {
                SettingsField field = null;
                switch (setting.Type)
                {
                    case "Boolean":
                        bool defaultBool = false;
                        bool.TryParse(setting.Default, out defaultBool);

                        field = new SettingsFieldToggle(setting.Name, setting.Description, setting.Variable, defaultBool);
                        if (!Settings.ContainsKey(setting.Variable))
                            Settings.Add(setting.Variable, defaultBool.ToString());
                        break;
                    case "Header":
                        lastGroup = new SettingsFieldGroupFlat(setting.Name, setting.Description, setting.Variable);
                        fields.Add(lastGroup);
                        break;
                    case "Dropdown":
                        int defaultIndex = 0;
                        int.TryParse(setting.Default, out defaultIndex);
                        field = new SettingsFieldDropDown(setting.Name, setting.Description, setting.Variable, defaultIndex, null, setting.Options?.ToArray() ?? new string[0]);
                        if (!Settings.ContainsKey(setting.Variable))
                            Settings.Add(setting.Variable, defaultIndex.ToString());
                        break;
                }
                if(field != null)
                {
                    field.Dependency = setting.Dependency;
                    field.WarningDialog = setting.WarningDialog;

                    if (lastGroup != null)
                        lastGroup.Fields = lastGroup.Fields.Concat(new[] { field }).ToArray();
                    else
                        fields.Add(field);
                }
            }

            return new SettingsObject<Dictionary<string, string>>()
            {
                ID = Config.ID,
                Fields = fields.ToArray(),
                Object = Settings ?? new Dictionary<string, string?>()
            };
        }

        public static IPluginEncryptionProvider Encryption { get; set; }
    }

    public interface IPluginEncryptionProvider
    {
        string Encrypt(string data);
        string Decrypt(string data);
    }

    public class SourceAuth
    {
        public Dictionary<string, Dictionary<string, string>> CookieMap { get; set; }
        public Dictionary<string, Dictionary<string, string>> Headers { get; set; }
        public string? UserAgent { get; set; }
        public Dictionary<string, Dictionary<string, string>> CookieSourceSeen { get; set; } = new();
        public Dictionary<string, string> Credentials { get; set; } = new();
        internal SourceAuth Copy() => new SourceAuth
        {
            CookieMap = CookieMap?.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value)),
            Headers = (Headers ?? new()).ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value)),
            UserAgent = UserAgent,
            CookieSourceSeen = CookieSourceSeen.ToDictionary(p => p.Key, p => new Dictionary<string, string>(p.Value)),
            Credentials = new(Credentials)
        };

    }
    public class SourceCaptcha
    {
        public Dictionary<string, Dictionary<string, string>> CookieMap { get; set; }
        public Dictionary<string, Dictionary<string, string>> Headers { get; set; }
        public string? UserAgent { get; set; }
    }
}
