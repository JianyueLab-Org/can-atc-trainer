using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using AtcTrainer.Core.Util;

namespace AtcTrainer.Core.Net;

/// <summary>一次联网会话里所有连接共用的参数。</summary>
internal sealed record SessionOptions(string Host, int Port, string Cid, string Password, string RealName, int Rating,
    IpPreference IpPreference, string Com1, FsdTiming Timing);

/// <summary>时间参数，测试里会缩短。</summary>
internal sealed record FsdTiming
{
    /// <summary>两次登录的间隔。服务器上限是每分钟 60 次，1.2 秒留了余量。</summary>
    public TimeSpan LoginSpacing { get; init; } = TimeSpan.FromSeconds(1.2);
    public TimeSpan Greeting { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan LoginTimeout { get; init; } = TimeSpan.FromSeconds(10);
    public TimeSpan Frame { get; init; } = TimeSpan.FromMilliseconds(200);
    /// <summary>`@` 间隔。协议要求 5 秒一次；1 秒让雷达更平滑，几十架机的总量仍很小。</summary>
    public TimeSpan Position { get; init; } = TimeSpan.FromSeconds(1);
    public TimeSpan SlowPosition { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan[] ReconnectDelays { get; init; } = [.. new[] { 3, 5, 10, 15, 20, 30 }.Select(s => TimeSpan.FromSeconds(s))];
    /// <summary>比 pilot 的 150 秒长：几十架机要排队重新登录。</summary>
    public TimeSpan ReconnectWindow { get; init; } = TimeSpan.FromSeconds(300);
}

/// <summary>一架机的 FSD 连接。全程 async，不占线程。</summary>
internal sealed class PilotConnection(string callsign, SessionOptions options, LoginGate gate)
{
    /// <summary>Lost：网络问题；Busy：服务器暂时不收，密码没有问题；Callsign：只影响这一架；Account：账号级，其他机再试也一样。</summary>
    private enum Failure { Lost, Busy, Callsign, Account }

    private sealed record Outcome(Failure Failure, string Message, bool WasOnline = false);

    private static readonly Logger Log = Util.Log.For("fsd");

    private readonly CancellationTokenSource _stop = new();
    private volatile AircraftSnapshot? _snapshot;
    private volatile ChannelWriter<string>? _outbound;
    private volatile bool _sendFast;
    private volatile LinkState _state = LinkState.Offline;

    public string Callsign { get; } = callsign;
    public LinkState State => _state;
    public Task Completion { get; private set; } = Task.CompletedTask;

    public required Action<LinkState, string> StatusChanged { get; init; }
    public required Action<string, string, string> TextReceived { get; init; }
    public required Action<string> Notice { get; init; }
    /// <summary>整批都要停：账号被拒，或第一架就连不上服务器。</summary>
    public required Action<string> BatchFailed { get; init; }

    public void Start() => Completion = Task.Run(RunAsync);
    public void Stop() => _stop.Cancel();
    public void Update(AircraftSnapshot snapshot) => _snapshot = snapshot;
    public bool Send(string packet) => _outbound?.TryWrite(packet) == true;

    private void Report(LinkState state, string message)
    {
        _state = state;
        StatusChanged(state, message);
    }

    private async Task RunAsync()
    {
        var token = _stop.Token;
        try
        {
            if (FsdProtocol.CallsignProblem(Callsign) is { } problem)
            {
                Report(LinkState.Error, problem);
                return;
            }
            Report(LinkState.Connecting, L.T("排队登录"));
            var attempt = 0;
            var since = Stopwatch.StartNew();
            while (true)
            {
                var (failure, message, wasOnline) = await AttemptAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (wasOnline) { attempt = 0; since.Restart(); }

                // 还没有任何一架登录成功就连不上：不重试，让教员先检查网络
                if (StopsBatch(failure))
                {
                    Report(LinkState.Error, message);
                    BatchFailed(message);
                    return;
                }
                if (failure == Failure.Callsign || since.Elapsed >= options.Timing.ReconnectWindow)
                {
                    Report(LinkState.Error, message);
                    return;
                }
                var delays = options.Timing.ReconnectDelays;
                var delay = delays[Math.Min(attempt++, delays.Length - 1)];
                Report(LinkState.Reconnecting, L.F($"{message}{delay.TotalSeconds:F0} 秒后重试。"));
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { Report(LinkState.Offline, L.T("已下线")); }
        catch (Exception e)
        {
            Log.Error($"connection task failed: {e.GetType().Name}: {e.Message}");
            Report(LinkState.Error, L.T("连接内部错误，请查看日志。"));
        }
    }

    private async Task<Outcome> AttemptAsync(CancellationToken token)
    {
        var channel = Channel.CreateBounded<string>(new BoundedChannelOptions(200) { SingleReader = true });
        var output = channel.Writer;
        Socket? socket = null;
        var writer = Task.CompletedTask;
        var online = false;
        try
        {
            LineReader reader;
            using (await gate.EnterAsync(token).ConfigureAwait(false))
            {
                Report(LinkState.Connecting, L.T("正在登录"));
                try
                {
                    socket = await Task.Run(() => DualStack.Connect(options.Host, options.Port, options.IpPreference, Notice, token), token)
                        .ConfigureAwait(false);
                }
                catch (Exception e) when (e is SocketException or IOException or TimeoutException)
                {
                    return Refuse(new Outcome(Failure.Lost, L.F($"连不上 FSD 服务器：{e.Message}。")));
                }

                reader = new LineReader(socket);
                // 服务器可能不发问候，等不到就直接登录
                if (await reader.ReadAsync(options.Timing.Greeting, token).ConfigureAwait(false) is { Length: 0 })
                    return Refuse(new Outcome(Failure.Lost, L.T("服务器关闭了连接。")));
                writer = WriteLoopAsync(socket, channel.Reader);
                output.TryWrite(FsdProtocol.Ident(Callsign, options.Cid));
                output.TryWrite(FsdProtocol.AddPilot(Callsign, options.Cid, options.Password, options.Rating, options.RealName));
                output.TryWrite($"$CQ{Callsign}:SERVER:CAPS");

                var clock = Stopwatch.StartNew();
                while (true)
                {
                    var left = options.Timing.LoginTimeout - clock.Elapsed;
                    var line = left <= TimeSpan.Zero ? null : await reader.ReadAsync(left, token).ConfigureAwait(false);
                    if (line is null) return Refuse(new Outcome(Failure.Lost, L.T("登录超时，服务器没有回应。")));
                    if (line.Length == 0) return Refuse(new Outcome(Failure.Lost, L.T("服务器关闭了连接。")));
                    var fields = line.Split(':');
                    if (fields[0].StartsWith("$ER", StringComparison.Ordinal)) return Refuse(LoginRefused(fields));
                    // 与 pilot 相同：CAPS 回答或管制员离线广播都说明已经登录
                    if ((fields[0].StartsWith("$CR", StringComparison.Ordinal) && fields.Length > 2 && fields[2] == "CAPS")
                        || fields[0].StartsWith("#DA", StringComparison.Ordinal) || fields[0].StartsWith("#DL", StringComparison.Ordinal)) break;
                    Handle(line, output);
                }
                gate.Verified();
                online = true;
                _outbound = output;
                Report(LinkState.Online, L.T("已上线"));
            }

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token);
            var receive = ReceiveLoopAsync(reader, output, linked.Token);
            var send = SendLoopAsync(output, linked.Token);
            await Task.WhenAny(receive, send, writer).ConfigureAwait(false);
            linked.Cancel();
            await Quiet(receive).ConfigureAwait(false);
            await Quiet(send).ConfigureAwait(false);
            return new(Failure.Lost, L.T("与服务器的连接断开了。"), true);
        }
        finally
        {
            _outbound = null;
            _sendFast = false;
            if (socket is not null)
            {
                // 登录过就发 #DP，让服务器马上放出呼号
                if (online) output.TryWrite($"#DP{Callsign}:{options.Cid}");
                output.TryComplete();
                await Task.WhenAny(writer, Task.Delay(1500, CancellationToken.None)).ConfigureAwait(false);
                try { socket.Shutdown(SocketShutdown.Both); } catch (SocketException) { }
                socket.Dispose();
                await Quiet(writer).ConfigureAwait(false);
            }
        }
    }

    /// <summary>账号被拒，或还没有任何一架登录成功就连不上。</summary>
    private bool StopsBatch(Failure failure) => failure == Failure.Account || (failure == Failure.Lost && !gate.IsVerified);

    private Outcome Refuse(Outcome outcome)
    {
        if (StopsBatch(outcome.Failure)) gate.Close();
        return outcome;
    }

    private static async Task Quiet(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception e) when (e is OperationCanceledException or SocketException or IOException or ObjectDisposedException) { }
    }

    /// <summary>$ER 登录拒绝：错误码见 can-fsd 的 errors.go。</summary>
    private Outcome LoginRefused(string[] fields)
    {
        var code = fields.Length > 2 && int.TryParse(fields[2], out var c) ? c : 0;
        var text = fields.Length > 4 ? fields[4] : "";
        Log.Info($"login refused with code {code}");
        switch (code)
        {
            case 1 or 12: // 走到这一步说明密码已经通过
                gate.Verified();
                return new(Failure.Busy, code == 1 ? L.T("呼号还被占用，") : L.T("服务器已满，"));
            case 2 or 4 or 5:
                return new(Failure.Callsign, L.F($"服务器不接受这个呼号（错误 {code}）。"));
            case 6 when text.StartsWith("Too many login attempts", StringComparison.OrdinalIgnoreCase)
                        || text.StartsWith("Authentication unavailable", StringComparison.OrdinalIgnoreCase):
                return new(Failure.Busy, L.T("服务器登录繁忙，")); // 没有核对密码，稍后再试是安全的
            case 6 when text.StartsWith("Too many failed", StringComparison.OrdinalIgnoreCase):
                return new(Failure.Account, L.T("登录失败次数过多，服务器暂时拒绝登录。"));
            case 6: return new(Failure.Account, L.T("CID 或密码错误。"));
            case 11: return new(Failure.Account, L.T("设置里的等级高于账号等级。"));
            case 13: return new(Failure.Account, L.T("账号已停用，或刚被监督员断开。"));
            default: return new(Failure.Account, L.F($"服务器拒绝登录（错误 {code}）。"));
        }
    }

    private static async Task WriteLoopAsync(Socket socket, ChannelReader<string> packets)
    {
        await foreach (var packet in packets.ReadAllAsync().ConfigureAwait(false))
        {
            ReadOnlyMemory<byte> bytes = Encoding.UTF8.GetBytes(packet + "\r\n");
            while (bytes.Length > 0) bytes = bytes[await socket.SendAsync(bytes, SocketFlags.None).ConfigureAwait(false)..];
            // 服务器每连接每秒限 60 包，积压时放慢到 40
            if (packets.Count > 10) await Task.Delay(25).ConfigureAwait(false);
        }
    }

    private async Task ReceiveLoopAsync(LineReader reader, ChannelWriter<string> output, CancellationToken token)
    {
        while (await reader.ReadAsync(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false) is { Length: > 0 } line)
            Handle(line, output);
    }

    /// <summary>飞行计划、`@`、快速位置和外观配置。</summary>
    private async Task SendLoopAsync(ChannelWriter<string> output, CancellationToken token)
    {
        var timing = options.Timing;
        AircraftSnapshot? last = null;
        long nextPosition = 0, nextSlow = 0;
        using var timer = new PeriodicTimer(timing.Frame);
        do
        {
            if (_snapshot is not { } now) continue;
            var ticks = Environment.TickCount64;
            // 应答机变化立即发，IDENT 不等下一拍
            if (last is null || ticks >= nextPosition || now.Transponder != last.Transponder || now.Squawk != last.Squawk)
            {
                output.TryWrite(FsdProtocol.Position(now, options.Rating));
                nextPosition = ticks + (long)(now is { OnGround: true, Stopped: true } ? timing.SlowPosition : timing.Position).TotalMilliseconds;
            }
            if (now.Plan != (last?.Plan ?? EmptyPlan)) output.TryWrite(FsdProtocol.FlightPlan(now));
            if (_sendFast) output.TryWrite(FsdProtocol.FastPosition(now.Stopped ? "#ST" : "^", now));
            if (ticks >= nextSlow)
            {
                output.TryWrite(FsdProtocol.FastPosition(now.Stopped ? "#ST" : "#SL", now));
                nextSlow = ticks + (long)timing.SlowPosition.TotalMilliseconds;
            }
            if (last is null || now.OnGround != last.OnGround || now.GearDown != last.GearDown)
                output.TryWrite($"$CQ{Callsign}:{FsdProtocol.RangedAll}:ACC:{FullConfig(now)}");
            last = now;
        } while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false));
    }

    private static readonly Sim.FlightPlan EmptyPlan = new();

    private static JsonObject Config(AircraftSnapshot s) => new()
    {
        ["lights"] = new JsonObject
        {
            ["beacon_on"] = true, ["landing_on"] = s.GearDown && !s.OnGround, ["taxi_on"] = s.OnGround,
            ["strobe_on"] = !s.OnGround, ["nav_on"] = true, ["logo_on"] = false
        },
        ["engines"] = new JsonObject { ["1"] = new JsonObject { ["on"] = true, ["is_reversing"] = false } },
        ["gear_down"] = s.GearDown,
        ["flaps_pct"] = s is { GearDown: true, OnGround: false } ? 100 : 0,
        ["spoilers_out"] = false,
        ["on_ground"] = s.OnGround
    };

    private static string FullConfig(AircraftSnapshot s)
    {
        var config = Config(s);
        config["is_full_data"] = true;
        return new JsonObject { ["config"] = config }.ToJsonString();
    }

    /// <summary>别人发来的畸形包只丢这一个，不能拖垮连接。</summary>
    private void Handle(string line, ChannelWriter<string> output)
    {
        try { HandlePacket(line, output); }
        catch (Exception e) { Log.Warning($"dropped a malformed packet ({e.GetType().Name})"); }
    }

    private void HandlePacket(string line, ChannelWriter<string> output)
    {
        var fields = line.Split(':');
        if (fields[0].Length < 3 || fields.Length < 3) return;
        string kind = fields[0][..3], sender = fields[0][3..], recipient = fields[1];
        var mine = recipient.Equals(Callsign, StringComparison.OrdinalIgnoreCase);
        switch (kind)
        {
            case "#TM":
                TextReceived(sender, recipient, string.Join(':', fields[2..]));
                break;
            case "$SF" when mine:
                _sendFast = fields[2].Trim() == "1";
                break;
            case "$PI":
                output.TryWrite($"$PO{Callsign}:{sender}:{string.Join(':', fields[2..])}");
                break;
            case "$ER":
                Log.Warning($"the server returned an error ({fields[2]})");
                break;
            case "#SB" when mine && fields[2] == "PIR":
                var type = _snapshot?.Type is { Length: > 0 } t ? FsdProtocol.Sanitize(t) : "A320";
                var airline = Callsign.Length > 3 && Callsign[..3].All(char.IsAsciiLetter) ? $":AIRLINE={Callsign[..3]}" : "";
                output.TryWrite($"#SB{Callsign}:{sender}:PI:GEN:EQUIPMENT={type}{airline}");
                break;
            case "$CQ" when mine:
                Answer(sender, fields, output);
                break;
        }
    }

    private void Answer(string sender, string[] fields, ChannelWriter<string> output)
    {
        void Reply(string body) => output.TryWrite($"$CR{Callsign}:{sender}:{body}");
        switch (fields[2])
        {
            case "CAPS": Reply("CAPS:ATCINFO=0:MODELDESC=1:ACCONFIG=1"); break;
            case "RN": Reply($"RN:{options.RealName}::{options.Rating}"); break;
            case "C?": Reply($"C?:{options.Com1}"); break;
            case "ACC" when _snapshot is { } s:
                var body = string.Join(':', fields[3..]);
                if (string.IsNullOrWhiteSpace(body)) Reply($"ACC:{Config(s).ToJsonString()}");
                else if (JsonNode.Parse(body)?["request"] is JsonValue value && value.TryGetValue<string>(out var what) && what == "full")
                    output.TryWrite($"$CQ{Callsign}:{sender}:ACC:{FullConfig(s)}");
                break;
        }
    }

    /// <summary>按行读。超时返回 null，连接关闭返回空串，空行跳过。</summary>
    private sealed class LineReader(Socket socket)
    {
        private const int MaxLine = 64 * 1024;
        private readonly byte[] _chunk = new byte[4096];
        private readonly List<byte> _buffer = [];
        private Task<int>? _pending;

        public async Task<string?> ReadAsync(TimeSpan timeout, CancellationToken token)
        {
            var clock = Stopwatch.StartNew();
            while (true)
            {
                int newline;
                while ((newline = _buffer.IndexOf((byte)'\n')) >= 0)
                {
                    var line = FsdProtocol.Decode(_buffer.GetRange(0, newline).ToArray()).Trim();
                    _buffer.RemoveRange(0, newline + 1);
                    if (line.Length > 0) return line;
                }
                if (_buffer.Count > MaxLine) return "";
                try
                {
                    // 超时只是不再等，这次接收留给下一次调用
                    _pending ??= socket.ReceiveAsync(_chunk.AsMemory(), SocketFlags.None).AsTask();
                    if (timeout == Timeout.InfiniteTimeSpan) await _pending.WaitAsync(token).ConfigureAwait(false);
                    else
                    {
                        var left = timeout - clock.Elapsed;
                        if (left <= TimeSpan.Zero) return null;
                        try { await _pending.WaitAsync(left, token).ConfigureAwait(false); }
                        catch (TimeoutException) { return null; }
                    }
                    var received = await _pending.ConfigureAwait(false);
                    _pending = null;
                    if (received == 0) return "";
                    _buffer.AddRange(_chunk.AsSpan(0, received));
                }
                catch (Exception e) when (e is SocketException or ObjectDisposedException) { return ""; }
            }
        }
    }
}
