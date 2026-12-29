using System.Text.Json;
using System.Text.Json.Serialization;
using AtcTrainer.Core.Net;
using AtcTrainer.Core.Util;

namespace AtcTrainer.Core.Settings;

public sealed class AppSettings
{
    /// <summary>与 can-pilot-client 相同的默认服务器。</summary>
    public const string DefaultFsdHost = "fsd.ceruleanavi.net";
    public const int DefaultFsdPort = 6809;
    /// <summary>随程序分发的公制单位插件。</summary>
    private const string MetricPluginId = "metric-units";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private string? _path;
    /// <summary>凭据库里有本程序存过的密码，取消“记住密码”时要删掉。</summary>
    private bool _stored;

    public string Cid { get; set; } = "";
    /// <summary>只在内存里；RememberPassword 时存系统凭据库，绝不写进 JSON。</summary>
    [JsonIgnore] public string Password { get; set; } = "";
    public bool RememberPassword { get; set; }
    public string RealName { get; set; } = "";
    public int Rating { get; set; } = 1;
    public string FsdHost { get; set; } = DefaultFsdHost;
    public int FsdPort { get; set; } = DefaultFsdPort;
    [JsonConverter(typeof(LenientIpPreference))] public IpPreference IpPreference { get; set; }

    /// <summary>接受这个频率上以呼号开头的文字指令，如 "120.600"；空 = 不接受。</summary>
    public string CommandFrequency { get; set; } = "";
    /// <summary>true 时按剧本 DELAY 随机延迟执行。</summary>
    public bool UseReactionDelay { get; set; } = true;
    public string UnitSystemId { get; set; } = "ft-kt";
    public List<string> EnabledPlugins { get; set; } = [];
    /// <summary>自带插件已自动启用过一次，之后以用户的开关为准。</summary>
    public bool BundledPluginsEnabled { get; set; }
    /// <summary>界面语言：zh 或 en。</summary>
    public string Language { get; set; } = "zh";
    /// <summary>雷达标牌手动摆放，不自动避让。</summary>
    public bool ManualLabels { get; set; }
    public string LastScenario { get; set; } = "";
    /// <summary>.sct 文件或管制客户端配置包目录；空 = 按剧本机场自动选配置包。</summary>
    public string LastSector { get; set; } = "";
    /// <summary>can-controller-client 目录，空 = 自动找。</summary>
    public string ControllerClientDirectory { get; set; } = "";
    public List<string> RecentScenarios { get; set; } = [];

    /// <summary>出错回到默认值，不抛异常。Warning 说明原因（如凭据库不可用）。</summary>
    public static AppSettings Load(string? path = null)
    {
        path ??= AppPaths.SettingsFile;
        var settings = new AppSettings();
        try
        {
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path), Json) ?? settings;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            settings.Warning = L.T("设置文件读不出来，已使用默认设置。");
            Log.For("settings").Warning($"could not read the settings: {e.GetType().Name}");
        }
        settings._path = path;
        settings.Normalize();
        settings.EnableBundledPlugins();

        if (settings.RememberPassword)
        {
            // 即使这次读不出来，凭据库里也可能还有条目，之后取消记住时仍要删
            settings._stored = true;
            try
            {
                settings.Password = CredentialStore.Read() ?? "";
                if (settings.Password.Length == 0)
                {
                    settings.RememberPassword = false;
                    settings.Warning ??= L.T("这台电脑上没有保存的密码，请重新输入。");
                }
            }
            catch (Exception e) when (IsVaultError(e))
            {
                settings.RememberPassword = false;
                settings.Warning ??= L.T("系统凭据库不可用，请重新输入密码。");
            }
        }
        Privacy.Protect(settings.Cid, settings.Password);
        return settings;
    }

    /// <summary>
    /// 写设置文件，并按“记住密码”更新系统凭据库。不抛异常：失败原因写进 <see cref="Warning"/>，成功时 Warning 为 null。
    /// 凭据库不可用时取消记住，不会改存明文。
    /// </summary>
    public void Save()
    {
        Warning = null;
        Normalize();
        Privacy.Protect(Cid, Password);
        var remember = RememberPassword && Password.Length > 0;
        try
        {
            if (remember) CredentialStore.Save(Password);
            else if (_stored) CredentialStore.Save(null);
            _stored = remember;
            RememberPassword = remember;
        }
        catch (Exception e) when (IsVaultError(e))
        {
            Warning = remember ? L.T("系统凭据库不可用，密码没有保存。") : L.T("无法从系统凭据库删除已保存的密码，请手动删除。");
            RememberPassword = false;
        }

        var path = _path ??= AppPaths.SettingsFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            var temporary = path + ".tmp";
            PrivateFiles.Write(temporary, JsonSerializer.Serialize(this, Json));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Warning = string.Join(' ', new[] { Warning, L.T("设置文件写不进去，这次的修改没有保存。") }.Where(w => w is not null));
            Log.For("settings").Warning($"could not write the settings: {e.GetType().Name}");
        }
    }

    [JsonIgnore] public string? Warning { get; set; }

    private static bool IsVaultError(Exception e) => e is IOException or DllNotFoundException or EntryPointNotFoundException;

    /// <summary>新设置和没有标记的旧设置：把随程序分发的插件启用一次。</summary>
    private void EnableBundledPlugins()
    {
        if (BundledPluginsEnabled) return;
        if (!EnabledPlugins.Contains(MetricPluginId)) EnabledPlugins.Add(MetricPluginId);
        BundledPluginsEnabled = true;
    }

    /// <summary>手改出来的 null 和越界值回到默认。</summary>
    private void Normalize()
    {
        Cid = (Cid ?? "").Trim();
        Password ??= "";
        RealName ??= "";
        FsdHost = string.IsNullOrWhiteSpace(FsdHost) ? DefaultFsdHost : FsdHost.Trim();
        if (FsdPort is < 1 or > 65535) FsdPort = DefaultFsdPort;
        Rating = Math.Clamp(Rating, 1, 12);
        CommandFrequency = (CommandFrequency ?? "").Trim();
        UnitSystemId = string.IsNullOrWhiteSpace(UnitSystemId) ? "ft-kt" : UnitSystemId;
        EnabledPlugins ??= [];
        Language = Language == "en" ? "en" : "zh";
        LastScenario ??= "";
        LastSector ??= "";
        ControllerClientDirectory ??= "";
        RecentScenarios ??= [];
    }

    /// <summary>存成字符串；认不出的值只让这一项回到自动，不让整份设置作废。</summary>
    private sealed class LenientIpPreference : JsonConverter<IpPreference>
    {
        public override IpPreference Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
            if (reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray) reader.Skip();
            return Enum.TryParse<IpPreference>(text, true, out var value) && Enum.IsDefined(value) ? value : IpPreference.Auto;
        }

        public override void Write(Utf8JsonWriter writer, IpPreference value, JsonSerializerOptions options) =>
            writer.WriteStringValue(value.ToString());
    }
}
