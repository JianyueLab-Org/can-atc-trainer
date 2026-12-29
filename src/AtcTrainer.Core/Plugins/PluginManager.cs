using System.Reflection;
using System.Text.Json;
using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Core.Plugins;

/// <summary>扫描 Plugins 目录，按启用列表加载。单个插件出错不影响其他插件和主程序。</summary>
public sealed class PluginManager(SimEngine sim) : IDisposable
{
    public const int ApiVersion = 1;
    public const string ManifestName = "plugin.json";

    public SimEngine Sim { get; } = sim;
    public IReadOnlyList<PluginInfo> Plugins { get; private set; } = [];
    /// <summary>第一个永远是 FeetKnots。</summary>
    public IReadOnlyList<IUnitSystem> UnitSystems { get; private set; } = [FeetKnots.Instance];
    public IReadOnlyList<AircraftAction> AircraftActions { get; private set; } = [];
    public event Action<string>? Message;
    /// <summary>启用 / 停用后触发，界面据此刷新单位、按钮和列表。</summary>
    public event Action? Changed;

    private readonly Dictionary<string, Host> _loaded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>重新扫描；已加载的插件先全部卸载。目录不存在视为没有插件。</summary>
    public void Scan(string directory, IReadOnlySet<string> enabledIds)
    {
        UnloadAll();
        var found = new List<PluginInfo>();
        try
        {
            if (Directory.Exists(directory))
                foreach (var folder in Directory.EnumerateDirectories(directory).Order(StringComparer.OrdinalIgnoreCase))
                    if (File.Exists(Path.Combine(folder, ManifestName)))
                        found.Add(ReadManifest(Path.GetFullPath(folder), found));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Report(L.F($"无法读取插件目录：{e.Message}")); }

        Plugins = found;
        foreach (var bad in found.Where(p => p.Error is not null))
            Report(L.F($"插件 {bad.Manifest.Name} 不可用：{bad.Error}"));
        foreach (var info in found.Where(p => p.Error is null && enabledIds.Contains(p.Manifest.Id)).ToList())
            Load(info);
        Refresh();
    }

    /// <summary>立即启用或停用，不用重启。停用当前单位制所属的插件时 Sim.Units 回到 FeetKnots。</summary>
    public void SetEnabled(string id, bool enabled)
    {
        var info = Plugins.FirstOrDefault(p => p.Manifest.Id.Equals(id, StringComparison.OrdinalIgnoreCase));
        if (info is null) { Report(L.F($"没有插件 {id}。")); return; }
        if (enabled && !info.Loaded)
        {
            // 清单可能已经改好，重新读一遍再试
            var fresh = ReadManifest(info.Directory, Plugins.Where(p => p != info));
            Replace(info, fresh);
            if (fresh.Error is null) Load(fresh);
            else Report(L.F($"插件 {fresh.Manifest.Name} 不可用：{fresh.Error}"));
        }
        else if (!enabled)
        {
            Unload(info.Manifest.Id);
            Replace(info, info with { Enabled = false, Loaded = false, Error = null });
        }
        Refresh();
    }

    public void Dispose()
    {
        UnloadAll();
        Refresh();
    }

    private static PluginInfo ReadManifest(string folder, IEnumerable<PluginInfo> others)
    {
        var name = Path.GetFileName(folder);
        var manifest = new PluginManifest(name, name, "", 0, "", "");
        string? error;
        try
        {
            manifest = JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(Path.Combine(folder, ManifestName)), JsonSerializerOptions.Web) ?? manifest;
            // 缺字段时反序列化得到 null，补成空串再检查
            manifest = manifest with
            {
                Id = manifest.Id ?? "", Name = string.IsNullOrWhiteSpace(manifest.Name) ? name : manifest.Name, Version = manifest.Version ?? "",
                Entry = manifest.Entry ?? "", Type = manifest.Type ?? "", Description = manifest.Description ?? ""
            };
            error = manifest switch
            {
                { Id: "" } or { Entry: "" } or { Type: "" } => L.T("plugin.json 缺少 id、entry 或 type。"),
                { ApiVersion: not ApiVersion } => L.F($"插件接口版本是 {manifest.ApiVersion}，本程序支持 {ApiVersion}。"),
                _ when others.Any(p => p.Manifest.Id.Equals(manifest.Id, StringComparison.OrdinalIgnoreCase)) => L.F($"插件 id {manifest.Id} 重复。"),
                _ => EntryPath(folder, manifest.Entry) is null ? L.T("entry 不在插件目录内。") : null
            };
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            error = L.F($"plugin.json 读不出来：{e.Message}");
        }
        return new PluginInfo(manifest, folder, false, false, error);
    }

    private static string? EntryPath(string folder, string entry)
    {
        if (Path.IsPathRooted(entry)) return null;
        var full = Path.GetFullPath(Path.Combine(folder, entry));
        return full.StartsWith(Path.TrimEndingDirectorySeparator(folder) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) ? full : null;
    }

    private void Load(PluginInfo info)
    {
        var host = new Host(this, info);
        try
        {
            host.Start(EntryPath(info.Directory, info.Manifest.Entry)!);
            _loaded[info.Manifest.Id] = host;
            Replace(info, info with { Enabled = true, Loaded = true, Error = null });
        }
        catch (Exception e)
        {
            var reason = e is TargetInvocationException { InnerException: { } inner } ? inner : e;
            host.Stop();
            Replace(info, info with { Enabled = true, Loaded = false, Error = reason.Message });
            Report(L.F($"插件 {info.Manifest.Name} 加载失败：{reason.Message}"));
        }
    }

    private void Unload(string id)
    {
        if (_loaded.Remove(id, out var host)) host.Stop();
    }

    private void UnloadAll()
    {
        foreach (var id in _loaded.Keys.ToList()) Unload(id);
        Plugins = Plugins.Select(p => p with { Loaded = false }).ToList();
    }

    private void Replace(PluginInfo old, PluginInfo value) =>
        Plugins = Plugins.Select(p => ReferenceEquals(p, old) ? value : p).ToList();

    private void Refresh()
    {
        UnitSystems = [FeetKnots.Instance, .. _loaded.Values.SelectMany(h => h.Units)];
        AircraftActions = _loaded.Values.SelectMany(h => h.Actions).ToList();
        if (!UnitSystems.Contains(Sim.Units)) Sim.Units = FeetKnots.Instance;
        Changed?.Invoke();
    }

    private void Report(string text) => Message?.Invoke(text);

    /// <summary>一个已加载插件的宿主：记下它登记过的东西，停用时全部撤回。</summary>
    private sealed class Host(PluginManager owner, PluginInfo info) : IPluginHost
    {
        private PluginLoadContext? _context;
        private IAtcPlugin? _plugin;
        private readonly List<Command> _commands = [];
        private bool _stopped, _started;

        public List<IUnitSystem> Units { get; } = [];
        public List<AircraftAction> Actions { get; } = [];
        public string PluginDirectory => info.Directory;
        public SimEngine Sim => owner.Sim;
        private string Name => info.Manifest.Name;

        public void Start(string entry)
        {
            if (!File.Exists(entry)) throw new FileNotFoundException(L.F($"找不到 {info.Manifest.Entry}。"));
            _context = new PluginLoadContext(entry);
            var type = _context.LoadFromAssemblyPath(entry).GetType(info.Manifest.Type)
                       ?? throw new TypeLoadException(L.F($"程序集里没有类型 {info.Manifest.Type}。"));
            if (!typeof(IAtcPlugin).IsAssignableFrom(type)) throw new InvalidCastException(L.F($"{info.Manifest.Type} 没有实现 IAtcPlugin。"));
            _plugin = (IAtcPlugin)Activator.CreateInstance(type)!;
            _plugin.Initialize(this);
            _started = true;
        }

        public void Stop()
        {
            if (_stopped) return;
            _stopped = true;
            foreach (var command in _commands) Sim.Commands.Remove(command);
            try { _plugin?.Dispose(); }
            catch (Exception e) { owner.Report(L.F($"插件 {Name} 停用时出错：{e.Message}")); }
            _commands.Clear();
            Units.Clear();
            Actions.Clear();
            _plugin = null;
            _context?.Unload();
            _context = null;
        }

        public void AddUnitSystem(IUnitSystem units)
        {
            Check();
            var guarded = new GuardedUnitSystem(units, owner.Report);
            if (guarded.Id == FeetKnots.Instance.Id || Units.Concat(owner._loaded.Values.SelectMany(h => h.Units)).Any(u => u.Id == guarded.Id))
                throw new ArgumentException(L.F($"单位制 {guarded.Id} 已存在。"));
            Units.Add(guarded);
            Late();
        }

        public void AddCommand(Command command)
        {
            Check();
            var wrapped = command with
            {
                Execute = context =>
                {
                    try { return command.Execute(context); }
                    catch (Exception e) { return CommandResult.Fail(L.F($"插件 {Name} 出错：{e.Message}")); }
                },
                Validate = command.Validate is not { } validate ? null : context =>
                {
                    try { return validate(context); }
                    catch (Exception e) { return L.F($"插件 {Name} 出错：{e.Message}"); }
                }
            };
            Sim.Commands.Add(wrapped);
            _commands.Add(wrapped);
            Late();
        }

        public void AddAircraftAction(string title, Action<Aircraft> action)
        {
            Check();
            Actions.Add(new AircraftAction(Name, title, aircraft =>
            {
                try { action(aircraft); }
                catch (Exception e) { owner.Report(L.F($"插件 {Name} 的“{title}”出错：{e.Message}")); }
            }));
            Late();
        }

        public void Log(string message) => owner.Report($"[{Name}] {message}");

        private void Check()
        {
            if (_stopped) throw new InvalidOperationException(L.T("插件已停用。"));
        }

        /// <summary>Initialize 之后才登记的，要单独通知界面。</summary>
        private void Late()
        {
            if (_started) owner.Refresh();
        }
    }
}
