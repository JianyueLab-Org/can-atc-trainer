using System.Collections.Concurrent;
using System.Text.Json;
using AtcTrainer.Core;
using AtcTrainer.Core.Net;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Sim;

public class NetLinkTests : IDisposable
{
    private static readonly FsdTiming Fast = new()
    {
        LoginSpacing = TimeSpan.FromMilliseconds(5), Greeting = TimeSpan.FromMilliseconds(500), LoginTimeout = TimeSpan.FromSeconds(3),
        Frame = TimeSpan.FromMilliseconds(20), Position = TimeSpan.FromMilliseconds(40), SlowPosition = TimeSpan.FromMilliseconds(80),
        ReconnectDelays = [TimeSpan.FromMilliseconds(50)], ReconnectWindow = TimeSpan.FromSeconds(10)
    };

    private readonly FakeFsd _server = new();
    private readonly ConcurrentQueue<LinkStatus> _status = new();
    private readonly ConcurrentQueue<TextMessage> _texts = new();
    private readonly ConcurrentQueue<string> _notices = new();
    private FsdLink _link;

    public NetLinkTests() => _link = Create(Fast);

    private FsdLink Create(FsdTiming timing, bool debug = true, Func<Task<IReadOnlyList<ServerEntry>?>>? list = null)
    {
        var link = new FsdLink(timing, () => debug, _ => list?.Invoke() ?? Task.FromResult<IReadOnlyList<ServerEntry>?>(null));
        link.StatusChanged += _status.Enqueue;
        link.TextReceived += _texts.Enqueue;
        link.Notice += _notices.Enqueue;
        return link;
    }

    private AppSettings Settings() => new()
    {
        Cid = "990001", Password = "s3cret-pw", RealName = "Trainer", FsdHost = "127.0.0.1", FsdPort = _server.Port, CommandFrequency = "120.600"
    };

    private static Aircraft Plane(string callsign) => new()
    {
        Callsign = callsign, Type = "A320", Squawk = "0123", Position = new LatLon(39.5, 116.4), AltitudeFt = 17700, HeadingTrue = 90, GroundSpeedKt = 420,
        Plan = new FlightPlan { AircraftType = "A320", CruiseSpeed = "420", Departure = "ZGGG", Destination = "ZBAA", CruiseAltitude = "35100", Route = "DUGEB AA444" }
    };

    /// <summary>像界面那样反复 Sync，直到条件成立。</summary>
    private async Task Until(IReadOnlyList<Aircraft> aircraft, Func<bool> condition, string what, int seconds = 8)
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "等不到：" + what + " | " + string.Join(" / ", _status.Concat<object>(_notices)));
            _link.Sync(aircraft);
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task LogsInFilesPlanAndSendsPosition()
    {
        Aircraft[] fleet = [Plane("CCA123")];
        _link.Start(Settings());
        FakeFsd.Peer? peer = null;
        await Until(fleet, () => _server.Online.TryGetValue("CCA123", out peer) && peer.Lines.Any(l => l.StartsWith("$FP")), "飞行计划");
        var lines = peer!.Lines.ToArray();
        Assert.StartsWith("$IDCCA123:SERVER:", lines[0]);
        Assert.Equal(8, lines[0].Split(':').Length); // 没有 challenge
        Assert.Equal("#APCCA123:SERVER:990001:s3cret-pw:1:101:10:Trainer", lines[1]);
        Assert.Equal(17, lines.First(l => l.StartsWith("$FP")).Split(':').Length);
        Assert.Contains(lines, l => l.StartsWith("@N:CCA123:0123:1:39.50000:116.40000:17700:420:"));

        fleet[0].Transponder = TransponderMode.Ident;
        await Until(fleet, () => peer.Lines.Any(l => l.StartsWith("@Y:CCA123")), "IDENT");
        Assert.Equal(1, _link.OnlineCount);
        Assert.Equal(LinkState.Online, _link.StateOf("CCA123"));
    }

    [Fact]
    public async Task AnswersQueriesAndPing()
    {
        Aircraft[] fleet = [Plane("CCA123")];
        _link.Start(Settings());
        await Until(fleet, () => _link.OnlineCount == 1, "上线");
        var peer = _server.Online["CCA123"];
        foreach (var q in new[] { "$PIZBAA_APP:CCA123:42", "$CQZBAA_APP:CCA123:RN", "$CQZBAA_APP:CCA123:C?", "$CQZBAA_APP:CCA123:CAPS", "$CQZBAA_APP:CCA123:ACC:{\"request\":\"full\"}", "$CQZBAA_APP:CCA123:ACC:{bad", "$SFSERVER:CCA123:1" }) peer.Send(q);
        await Until(fleet, () => peer.Lines.Any(l => l.StartsWith("^CCA123") || l.StartsWith("#STCCA123")), "快速位置");
        await Until(fleet, () => peer.Lines.Any(l => l.StartsWith("$CQCCA123:ZBAA_APP:ACC:")), "ACC");
        Assert.Contains("$POCCA123:ZBAA_APP:42", peer.Lines);
        Assert.Contains("$CRCCA123:ZBAA_APP:RN:Trainer::1", peer.Lines);
        Assert.Contains("$CRCCA123:ZBAA_APP:C?:120.600", peer.Lines);
        Assert.Contains(peer.Lines, l => l.StartsWith("$CRCCA123:ZBAA_APP:CAPS:"));
        Assert.Equal(1, _link.OnlineCount);
    }

    [Fact]
    public async Task FastPacketVelocityFollowsRealMotionAndPause()
    {
        Aircraft[] fleet = [Plane("CCA123")];
        _link.Start(Settings());
        await Until(fleet, () => _link.OnlineCount == 1, "上线");
        var peer = _server.Online["CCA123"];
        peer.Send("$SFSERVER:CCA123:1");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var start = fleet[0].Position;
        while (clock.ElapsedMilliseconds < 1500)
        {
            // 向北 200 米每秒
            fleet[0].Position = start with { Lat = start.Lat + 200 * clock.Elapsed.TotalSeconds / 1852 / 60 };
            _link.Sync(fleet);
            await Task.Delay(10);
        }
        var fast = peer.Lines.Last(l => l.StartsWith("^CCA123")).Split(':');
        Assert.Equal(13, fast.Length);
        Assert.InRange(double.Parse(fast[8], System.Globalization.CultureInfo.InvariantCulture), 150, 250);
        peer.Lines.Clear();
        await Until(fleet, () => peer.Lines.Any(l => l.StartsWith("#STCCA123")), "暂停后发停止包");
    }

    [Fact]
    public async Task WrongPasswordIsTriedOnlyOnce()
    {
        _server.Check = (_, _) => "006::Invalid CID/password";
        var fleet = Enumerable.Range(1, 30).Select(i => Plane($"CCA{i}")).ToArray();
        _link.Start(Settings());
        await Until(fleet, () => !_link.Active, "整批停止");
        for (var i = 0; i < 30; i++) { _link.Sync(fleet); await Task.Delay(10); }
        Assert.Single(_server.Logins);
        Assert.Equal(LinkState.Error, _link.StateOf("CCA7"));
        Assert.Single(_notices, n => n.Contains("密码错误"));
    }

    [Fact]
    public async Task ClosedGateLetsNobodyElseIn()
    {
        var gate = new LoginGate(TimeSpan.Zero);
        using var cancel = new CancellationTokenSource();
        var first = await gate.EnterAsync(cancel.Token);
        var second = gate.EnterAsync(cancel.Token);
        gate.Close();
        first.Dispose();
        await Task.Delay(100);
        Assert.False(second.IsCompleted);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => second);
    }

    [Fact]
    public async Task UnreachableServerStopsBatch()
    {
        var settings = Settings();
        _server.Dispose();
        _link.Start(settings);
        await Until([Plane("CCA1"), Plane("CCA2")], () => !_link.Active, "整批停止");
        Assert.Empty(_server.Logins);
    }

    [Fact]
    public async Task LoginsAreSpaced()
    {
        _link = Create(Fast with { LoginSpacing = TimeSpan.FromMilliseconds(120) });
        var fleet = Enumerable.Range(1, 6).Select(i => Plane($"CCA{i}")).ToArray();
        _link.Start(Settings());
        await Until(fleet, () => _link.OnlineCount == 6, "全部上线");
        var times = _server.Logins.Select(l => l.At).Order().ToArray();
        Assert.True((times[^1] - times[0]).TotalMilliseconds > 5 * 120 * 0.8, "登录太密");
    }

    [Fact]
    public void DefaultPaceStaysUnderServerLimit() => Assert.True(60 / new FsdTiming().LoginSpacing.TotalSeconds < 60);

    [Fact]
    public async Task ReconnectsAfterDropAndCallsignInUse()
    {
        Aircraft[] fleet = [Plane("CCA123")];
        _link.Start(Settings());
        await Until(fleet, () => _link.OnlineCount == 1, "上线");
        var refused = 0;
        _server.Check = (_, _) => Interlocked.Increment(ref refused) == 1 ? "001::Callsign already in use" : null;
        _server.Online["CCA123"].Drop();
        await Until(fleet, () => _server.Logins.Count == 3 && _link.OnlineCount == 1, "重连");
        Assert.Contains(_status, s => s.State == LinkState.Reconnecting);
        Assert.True(_link.Active);
    }

    [Fact]
    public async Task SyncAddsRemovesAndIgnoresPending()
    {
        var pending = Plane("CCA3");
        pending.Phase = FlightPhase.Pending;
        _link.Start(Settings());
        await Until([Plane("CCA1"), Plane("CCA2"), pending, Plane("BAD CALL")], () => _link.OnlineCount == 2, "两架上线");
        Assert.False(_server.Online.ContainsKey("CCA3"));
        Assert.Equal(LinkState.Error, _link.StateOf("BAD CALL")); // 呼号不合规只影响自己
        var peer = _server.Online["CCA1"];
        await Until([Plane("CCA2")], () => !_server.Online.ContainsKey("CCA1"), "CCA1 下线");
        Assert.Contains("#DPCCA1:990001", peer.Lines);
        Assert.True(_server.Online.ContainsKey("CCA2"));
        _link.Dispose();
        Assert.Equal(0, _link.OnlineCount);
        for (var i = 0; i < 100 && !_server.Online.IsEmpty; i++) await Task.Delay(10);
        Assert.Empty(_server.Online);
    }

    [Fact]
    public async Task OneFrequencyTextTriggersOneCommand()
    {
        Aircraft[] fleet = [Plane("CCA1"), Plane("CCA12"), Plane("CCA3")];
        _link.Start(Settings());
        await Until(fleet, () => _link.OnlineCount == 3, "上线");
        // 服务器把频率文字转发给每条连接；最后一条是本程序自己的机复诵
        foreach (var peer in _server.Online.Values)
        {
            peer.Send("#TMZBAA_APP:@20600:CCA12, FH 090");
            peer.Send("#TMCCA3:@20600:CCA1 FH 360");
        }
        await Until(fleet, () => _texts.Count >= 3, "文字");
        await Task.Delay(100);
        Assert.Equal(3, _texts.Count);
        var commands = _texts.Where(t => FsdText.TryParseCommand(t, FsdText.Recipient("120.600"), out _, out _)).ToArray();
        Assert.Equal("CCA12", Assert.Single(commands).Receiver);

        Assert.True(_link.SendText("CCA12", "120.600", "航向 090：CCA12"));
        await Until(fleet, () => _server.Online["CCA12"].Lines.Contains("#TMCCA12:@20600:航向 090：CCA12"), "复诵");
        Assert.False(_link.SendText("NOBODY", "120.600", "x"));
    }

    [Fact]
    public async Task ReleaseBuildIgnoresCustomServer()
    {
        // 默认服务器不能真连：令取列表的一步挂住，只验证在此之前没有连自定义地址
        var asked = new TaskCompletionSource();
        _link = Create(Fast, debug: false, () => { asked.TrySetResult(); return new TaskCompletionSource<IReadOnlyList<ServerEntry>?>().Task; });
        _link.Start(Settings());
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        for (var i = 0; i < 20; i++) { _link.Sync([Plane("CCA1")]); await Task.Delay(10); }
        Assert.Empty(_server.Logins);
    }

    [Fact]
    public async Task ReleaseBuildFallsBackToDefaultWhenServerNotListed()
    {
        // 不调用 Sync，就不会真的去连默认服务器
        _link = Create(Fast, debug: false, () => Task.FromResult<IReadOnlyList<ServerEntry>?>([ServerDirectory.Default]));
        _link.Start(Settings());
        for (var i = 0; i < 300 && _notices.IsEmpty; i++) await Task.Delay(10);
        Assert.Contains("默认服务器", Assert.Single(_notices));
    }

    [Fact]
    public async Task ReleaseBuildAllowsListedServer()
    {
        _link = Create(Fast, debug: false, () => Task.FromResult<IReadOnlyList<ServerEntry>?>([new("L", "127.0.0.1", _server.Port, "")]));
        _link.Start(Settings());
        await Until([Plane("CCA1")], () => _link.OnlineCount == 1, "上线");
    }

    [Fact]
    public async Task StatusAndLogsNeverContainCredentials()
    {
        var logs = new ConcurrentQueue<string>();
        void Add(AtcTrainer.Core.Util.LogLevel l, string n, string m) => logs.Enqueue(m);
        AtcTrainer.Core.Util.Log.Written += Add;
        try
        {
            _server.Check = (_, _) => "006::Invalid CID/password 990001 s3cret-pw";
            _link.Start(Settings());
            await Until([Plane("CCA1")], () => !_link.Active, "停止");
        }
        finally { AtcTrainer.Core.Util.Log.Written -= Add; }
        var all = string.Join('\n', logs.Concat(_notices).Concat(_status.Select(s => s.Message)));
        Assert.DoesNotContain("990001", all);
        Assert.DoesNotContain("s3cret-pw", all);
    }

    [Fact]
    public void StartNeedsCredentials() => Assert.Throws<InvalidOperationException>(() => _link.Start(new AppSettings()));

    public void Dispose()
    {
        _link.Dispose();
        _server.Dispose();
    }
}

public class NetTextTests
{
    [Theory]
    [InlineData("120.600", "@20600")]
    [InlineData("120.6", "@20600")]
    [InlineData("118.005", "@18005")]
    [InlineData("@20600", "@20600")]
    [InlineData("", "")]
    [InlineData("abc", "")]
    [InlineData("99.9", "")]
    public void Recipient(string frequency, string expected) => Assert.Equal(expected, FsdText.Recipient(frequency));

    [Theory]
    [InlineData("ZBAA_APP", "@20600", "CCA123 FH 090", "@20600", "FH 090")]
    [InlineData("ZBAA_APP", "@20600", "cca123, fh 090", "@20600", "fh 090")]
    [InlineData("ZBAA_APP", "@18100&@20600", "CCA123，FH 090", "@20600", "FH 090")]
    [InlineData("ZBAA_APP", "@18100", "CCA123 FH 090", "@20600", null)]
    [InlineData("ZBAA_APP", "@20600", "CCA1234 FH 090", "@20600", null)]
    [InlineData("ZBAA_APP", "@20600", "CCA123", "@20600", null)]
    [InlineData("ZBAA_APP", "@20600", "CCA123 FH 090", "", null)]
    [InlineData("ZBAA_APP", "CCA123", "FH 090", "", "FH 090")]
    [InlineData("ZBAA_APP", "CCA123", "CCA123 FH 090", "", "FH 090")]
    [InlineData("CSN1", "CCA123", "FH 090", "@20600", null)]
    [InlineData("SERVER", "CCA123", "Enjoy your flight!", "@20600", null)]
    public void Parse(string sender, string recipient, string text, string frequency, string? expected)
    {
        var ok = FsdText.TryParseCommand(new TextMessage("CCA123", sender, recipient, text), frequency, out var callsign, out var command);
        Assert.Equal(expected is not null, ok);
        if (ok) Assert.Equal(("CCA123", expected), (callsign, command));
    }

    [Fact]
    public void DirectoryKeepsOnlyValidFsdRows()
    {
        using var json = JsonDocument.Parse("""{"status":200,"data":{"fsd":[{"kind":"fsd","name":"A","host":"a.example","port":6809,"location":"X"},{"kind":"fsd","name":"A2","host":"a.example","port":6809},{"kind":"audio","name":"B","host":"b","port":1},{"kind":"fsd","name":"C","host":"http://c","port":1},{"kind":"fsd","name":"D","host":"d","port":0}]}}""");
        Assert.Equal(new ServerEntry("A", "a.example", 6809, "X"), Assert.Single(ServerDirectory.Parse(json.RootElement)));
    }
}
