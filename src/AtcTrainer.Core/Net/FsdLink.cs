using System.Collections.Concurrent;
using System.Diagnostics;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Util;

namespace AtcTrainer.Core.Net;

/// <summary>
/// 把仿真里的在场航空器各自作为一名飞行员连到 FSD，连接方式与 can-pilot-client 相同。
/// 方法都在界面线程调用；事件在后台线程触发，界面自己切回。
/// </summary>
public sealed class FsdLink : IDisposable
{
    private const string Unicom = "122.800";
    private static readonly Logger Log = Util.Log.For("fsd-link");

    private readonly FsdTiming _timing;
    private readonly Func<bool> _allowCustomServer;
    private readonly Func<CancellationToken, Task<IReadOnlyList<ServerEntry>?>> _directory;
    private volatile Session? _session;
    /// <summary>上一轮的收尾（发 #DP）；新一轮等它结束再登录，免得呼号还占着。</summary>
    private Task _draining = Task.CompletedTask;

    public FsdLink() : this(new FsdTiming(), () => DebugOptions.Load().ShowServerEndpoints, ServerDirectory.FetchFsdAsync) { }

    internal FsdLink(FsdTiming timing, Func<bool> allowCustomServer, Func<CancellationToken, Task<IReadOnlyList<ServerEntry>?>> directory) =>
        (_timing, _allowCustomServer, _directory) = (timing, allowCustomServer, directory);

    /// <summary>正在联网。账号被拒或第一架就连不上服务器时会自己变回 false，原因见 Notice。</summary>
    public bool Active => _session is { Failed: false };
    public int OnlineCount => _session?.Connections.Values.Count(c => c.Link.State == LinkState.Online) ?? 0;
    /// <summary>机场标高（英尺），用来算离地高。</summary>
    public double AirportElevationFt { get; set; }

    public event Action<LinkStatus>? StatusChanged;
    /// <summary>收到的文字；本程序自己的机发出的不触发，避免复诵被当成指令。</summary>
    public event Action<TextMessage>? TextReceived;
    public event Action<string>? Notice;

    /// <summary>
    /// 开始联网。之后每次 Sync 出现的在场航空器都会排队登录。缺少 CID 或密码时抛 InvalidOperationException。
    /// 不在调试模式时只连公共列表里的服务器或内置默认服务器，设置文件里手改的其他地址会被忽略。
    /// </summary>
    public void Start(AppSettings settings)
    {
        string cid = FsdProtocol.Sanitize(settings.Cid), password = FsdProtocol.Sanitize(settings.Password);
        if (cid.Length == 0 || password.Length == 0) throw new InvalidOperationException(L.T("请先填写 CID 和密码。"));
        Stop();
        Privacy.Protect(cid, password);
        var name = FsdProtocol.Sanitize(settings.RealName);
        var frequency = FsdText.Recipient(settings.CommandFrequency);
        var options = new SessionOptions(settings.FsdHost.Trim(), settings.FsdPort, cid, password, name.Length > 0 ? name : cid,
            settings.Rating, settings.IpPreference, frequency.Length > 0 ? FsdText.Display(frequency) : Unicom, _timing);
        var session = new Session(new LoginGate(_timing.LoginSpacing));
        _session = session;
        session.Options = PrepareAsync(options, _draining, session.Cancel.Token);
    }

    /// <summary>确定连哪台服务器，并等上一轮下线完。</summary>
    private async Task<SessionOptions> PrepareAsync(SessionOptions options, Task draining, CancellationToken token)
    {
        await Task.WhenAny(draining, Task.Delay(TimeSpan.FromSeconds(3), token)).ConfigureAwait(false);
        bool Is(ServerEntry entry) => entry.Port == options.Port && entry.Host.Equals(options.Host, StringComparison.OrdinalIgnoreCase);
        if (Is(ServerDirectory.Default) || _allowCustomServer()) return options;
        var list = await _directory(token).ConfigureAwait(false);
        if (list?.Any(Is) == true) return options;
        token.ThrowIfCancellationRequested();
        Raise(Notice, list is null ? L.T("取不到服务器列表，已改用默认服务器。") : L.T("所选服务器不在公共列表里，已改用默认服务器。"));
        return options with { Host = ServerDirectory.Default.Host, Port = ServerDirectory.Default.Port };
    }

    /// <summary>全部下线。不等待；程序退出时用 Dispose。</summary>
    public void Stop()
    {
        if (_session is not { } session) return;
        _session = null;
        session.Cancel.Cancel();
        foreach (var entry in session.Connections.Values) entry.Link.Stop();
        _draining = Task.WhenAll([_draining, .. session.Retired, .. session.Connections.Values.Select(c => c.Link.Completion)]);
    }

    /// <summary>每个仿真帧调用（暂停时也要调用，否则对方看到的速度不会归零）：复制状态快照，新机排队登录，消失的机下线。不阻塞。</summary>
    public void Sync(IReadOnlyList<Aircraft> aircraft)
    {
        if (_session is not { Failed: false } session || !session.Options.IsCompletedSuccessfully) return;
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (var a in aircraft)
        {
            if (a.Phase == FlightPhase.Pending) continue;
            var callsign = a.Callsign.Trim().ToUpperInvariant();
            if (!present.Add(callsign)) continue;
            if (!session.Connections.TryGetValue(callsign, out var entry))
            {
                entry = new Entry(CreateLink(session, callsign));
                entry.Link.Update(entry.Motion.Snapshot(a, callsign, AirportElevationFt));
                session.Connections[callsign] = entry;
                entry.Link.Start();
            }
            else entry.Link.Update(entry.Motion.Snapshot(a, callsign, AirportElevationFt));
        }
        foreach (var (callsign, entry) in session.Connections)
        {
            if (present.Contains(callsign) || !session.Connections.TryRemove(callsign, out _)) continue;
            entry.Link.Stop();
            session.Retired.RemoveAll(t => t.IsCompleted);
            session.Retired.Add(entry.Link.Completion);
        }
    }

    private PilotConnection CreateLink(Session session, string callsign) =>
        new(callsign, session.Options.Result, session.Gate)
        {
            StatusChanged = (state, message) =>
            {
                // 换过一轮之后，旧连接的状态不能盖掉新的；整批失败后的“已下线”也不必再报
                if (_session != session && _session?.Connections.ContainsKey(callsign) == true) return;
                if (session.Failed && state == LinkState.Offline) return;
                Raise(StatusChanged, new LinkStatus(callsign, state, message));
            },
            TextReceived = (sender, recipient, text) =>
            {
                if (_session == session && !session.Connections.ContainsKey(sender.ToUpperInvariant()))
                    Raise(TextReceived, new TextMessage(callsign, sender, recipient, text));
            },
            Notice = message =>
            {
                // 每条连接都会遇到同样的 IP 回退，只说一次
                if (session.Notices.TryAdd(message, 0)) Raise(Notice, message);
            },
            BatchFailed = message =>
            {
                if (!session.Fail()) return;
                foreach (var entry in session.Connections.Values) entry.Link.Stop();
                if (_session == session) Raise(Notice, L.F($"联网已停止：{message}"));
            }
        };

    /// <summary>以某架机的身份发文字（复诵等）。recipient 是 "@20600"、"120.600" 或对方呼号。没在线返回 false。</summary>
    public bool SendText(string callsign, string recipient, string text)
    {
        text = FsdProtocol.Sanitize(text);
        var to = FsdText.Recipient(recipient) is { Length: > 0 } frequency ? frequency : FsdProtocol.Sanitize(recipient).ToUpperInvariant();
        callsign = callsign.Trim().ToUpperInvariant();
        return text.Length > 0 && to.Length > 0 && _session?.Connections.TryGetValue(callsign, out var entry) == true
            && entry.Link.Send($"#TM{callsign}:{to}:{text}");
    }

    public LinkState StateOf(string callsign)
    {
        if (_session is not { } session) return LinkState.Offline;
        if (session.Failed) return LinkState.Error;
        return session.Connections.TryGetValue(callsign.Trim().ToUpperInvariant(), out var entry) ? entry.Link.State : LinkState.Offline;
    }

    /// <summary>下线并最多等 2 秒，让 #DP 发出去。</summary>
    public void Dispose()
    {
        Stop();
        try { _draining.Wait(TimeSpan.FromSeconds(2)); }
        catch (AggregateException) { }
    }

    private static void Raise<T>(Action<T>? handler, T value)
    {
        try { handler?.Invoke(value); }
        catch (Exception e) { Log.Warning($"event handler raised {e.GetType().Name}: {e.Message}"); }
    }

    private sealed class Session(LoginGate gate)
    {
        private int _failed;
        public LoginGate Gate { get; } = gate;
        public CancellationTokenSource Cancel { get; } = new();
        public Task<SessionOptions> Options { get; set; } = null!;
        public ConcurrentDictionary<string, Entry> Connections { get; } = new(StringComparer.Ordinal);
        public List<Task> Retired { get; } = [];
        public ConcurrentDictionary<string, byte> Notices { get; } = new();
        public bool Failed => Volatile.Read(ref _failed) != 0;
        public bool Fail() => Interlocked.Exchange(ref _failed, 1) == 0;
    }

    private sealed record Entry(PilotConnection Link)
    {
        public Motion Motion { get; } = new();
    }

    /// <summary>用真实时间里的位移算速度，倍速、暂停、有风都不用另外处理。</summary>
    private sealed class Motion
    {
        private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(400);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private (LatLon Position, double Altitude, double Heading)? _anchor;
        private double _east, _up, _north, _turn;

        public AircraftSnapshot Snapshot(Aircraft a, string callsign, double elevationFt)
        {
            var elapsed = _clock.Elapsed;
            if (_anchor is null || elapsed >= Window)
            {
                if (_anchor is { } old)
                {
                    var seconds = elapsed.TotalSeconds;
                    _north = (a.Position.Lat - old.Position.Lat) * 60 * 1852 / seconds;
                    _east = Geo.TurnDelta(old.Position.Lon, a.Position.Lon) * 60 * 1852 * Math.Cos(a.Position.Lat * Math.PI / 180) / seconds;
                    _up = (a.AltitudeFt - old.Altitude) * 0.3048 / seconds;
                    _turn = Geo.TurnDelta(old.Heading, a.HeadingTrue) / seconds;
                    // 教员拖动位置之类的瞬移不是速度
                    if (Math.Abs(_north) + Math.Abs(_east) > 10000) _north = _east = _up = _turn = 0;
                }
                _anchor = (a.Position, a.AltitudeFt, a.HeadingTrue);
                _clock.Restart();
            }
            var agl = a.OnGround ? 0 : Math.Max(0, a.AltitudeFt - elevationFt);
            return new AircraftSnapshot(callsign, a.Type, a.Squawk, a.Transponder, a.Plan, a.Position, a.AltitudeFt, agl,
                a.PitchDeg, a.BankDeg, a.HeadingTrue, (int)Math.Round(a.GroundSpeedKt), a.OnGround,
                a.OnGround || (a.Phase == FlightPhase.Approach && agl < 2500))
            { East = _east, Up = _up, North = _north, HeadingRate = _turn };
        }
    }
}
