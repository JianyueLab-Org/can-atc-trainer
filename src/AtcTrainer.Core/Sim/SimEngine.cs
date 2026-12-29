using System.Text.RegularExpressions;
using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Units;

namespace AtcTrainer.Core.Sim;

/// <summary>仿真引擎。单线程：所有成员只在同一个线程（界面线程）上调用。</summary>
public sealed partial class SimEngine
{
    public SimEngine() => BuiltInCommands.Register(Commands);

    public CommandRegistry Commands { get; } = new();
    public NavDatabase Nav { get; private set; } = new();
    public Scenario Scenario { get; private set; } = new();
    /// <summary>指令输入和回复文字用的单位制。</summary>
    public IUnitSystem Units { get; set; } = FeetKnots.Instance;

    /// <summary>全部航空器，含待入场的（Phase == Pending）。</summary>
    public IReadOnlyList<Aircraft> Aircraft => _aircraft;
    private readonly List<Aircraft> _aircraft = [];
    private readonly Dictionary<Aircraft, Pilot> _pilots = [];
    private int _batch;

    public TimeSpan Time { get; private set; }
    public bool Paused { get; set; } = true;
    public double Rate { get; set; } = 1;
    /// <summary>风：来向（真）和风速。</summary>
    public double WindFromTrue { get; set; }
    public double WindKt { get; set; }
    /// <summary>true 时可延迟的指令按剧本 DELAY 随机延迟后执行；false 立即执行。</summary>
    public bool UseReactionDelay { get; set; } = true;
    /// <summary>反应延迟用的随机数，测试可换成固定种子。</summary>
    internal Random Random { get; set; } = new();

    /// <summary>入场（Pending → 在场）或直接新增到场。</summary>
    public event Action<Aircraft>? Spawned;
    /// <summary>被删除、落地后离场。</summary>
    public event Action<Aircraft>? Removed;
    /// <summary>机组报告 / 复诵（呼号, 文字），如 “CCA123 已截获航向道”。</summary>
    public event Action<Aircraft, string>? PilotMessage;

    /// <summary>载入剧本以来的落地和起飞架次。</summary>
    public int Landings { get; private set; }
    public int Takeoffs { get; private set; }

    /// <summary>航路里还没解析出来的点；有的话飞机会跳过它们直飞下一个点。</summary>
    public IReadOnlyList<string> MissingFixes(Aircraft aircraft) =>
        _pilots.TryGetValue(aircraft, out var p) ? p.Tokens.Where(t => t.Leg is null).Select(t => t.Name).ToArray() : [];

    internal Pilot PilotOf(Aircraft aircraft) => _pilots[aircraft];
    internal void Say(Aircraft aircraft, string text) => PilotMessage?.Invoke(aircraft, text);

    // —— 载入 ——

    /// <summary>换导航数据，并重新解析在场航空器剩余航路中没解析出来的点。</summary>
    public void SetNav(NavDatabase nav)
    {
        Nav = nav;
        UseLocalVariation();
        foreach (var ac in _aircraft)
        {
            var p = _pilots[ac];
            if (p.Tokens.Any(t => t.Leg is null)) ReresolveRoute(ac, p);
            if (p.RouteRunwayId is { } id && p.RouteRunway is null)
            {
                p.RouteRunway = LookupRunway(ac, id);
                if (ac.Lateral == LateralMode.Route) ac.AssignedRunway = p.RouteRunway;
            }
        }
        UpdateStatus();
    }

    /// <summary>没有扇区时，磁差取剧本所在机场的。</summary>
    private void UseLocalVariation()
    {
        var at = Scenario.Runways.Count > 0 ? Scenario.Runways[0].Threshold : Scenario.Aircraft.Count > 0 ? Scenario.Aircraft[0].Position : (LatLon?)null;
        if (Nav is { Points.Count: 0, Extra: { } extra } && at is { } here) Nav.MagneticVariation = extra.VariationAt(here);
    }

    private void ReresolveRoute(Aircraft ac, Pilot p)
    {
        var current = ac.RouteIndex < ac.Route.Count ? ac.Route[ac.RouteIndex] : null;
        var last = ac.Route.Count > 0 ? ac.Route[^1] : null;
        ResolveTokens(ac, p);
        ac.Route = Legs(p);
        ac.RouteIndex = current is not null ? Math.Max(0, ac.Route.IndexOf(current))
            : last is not null ? ac.Route.IndexOf(last) + 1 : 0;
        if (ac.RouteIndex < ac.Route.Count) p.RouteEndReported = false;
    }

    private static List<RouteLeg> Legs(Pilot p) => p.Tokens.Where(t => t.Leg is not null).Select(t => t.Leg!).ToList();

    /// <summary>载入剧本：清空现有航空器，时间归零，暂停。返回警告（找不到的航路点等）。</summary>
    public IReadOnlyList<string> Load(Scenario scenario)
    {
        foreach (var ac in _aircraft.ToArray()) Remove(ac);
        Scenario = scenario;
        UseLocalVariation();
        Time = TimeSpan.Zero;
        _accumulator = 0;
        Landings = Takeoffs = 0;
        Rate = 1;
        Paused = true;

        var warnings = new List<string>();
        foreach (var source in scenario.Aircraft)
        {
            if (Exists(source.Callsign)) warnings.Add(L.F($"{source.Callsign}：呼号重复，只保留第一架。"));
            else Create(source, warnings);
        }
        foreach (var ac in _aircraft.Where(a => a.SpawnAt <= Time).ToArray()) Enter(ac);
        UpdateStatus();
        return warnings;
    }

    private bool Exists(string callsign) => _aircraft.Exists(a => a.Callsign.Equals(callsign, StringComparison.OrdinalIgnoreCase));

    private Aircraft Create(ScenarioAircraft s, List<string>? warnings)
    {
        var type = Performance.CleanType(s.Type);
        if (type.Length == 0) type = Performance.CleanType(s.Plan?.AircraftType);
        if (type.Length == 0) type = "A320";
        var elevation = Scenario.AirportElevationFt;
        var grounded = s.AltitudeFt <= elevation + 100 && s.SpeedKt < 40;
        // REQALT 高出机场不少才是真正的目标高度；进近剧本把它写成机场标高，那只是进近末端高度，不能据此下降
        var requested = s.RequestedAltitudeFt is { } r && r >= elevation + 1000 ? r : (double?)null;
        var heading = Geo.Normalize360(s.HeadingTrue);

        var ac = new Aircraft
        {
            Callsign = s.Callsign.ToUpperInvariant(), Type = type, Plan = s.Plan ?? new FlightPlan { AircraftType = type },
            Squawk = s.Squawk, Transponder = s.Transponder, Phase = FlightPhase.Pending,
            SpawnAt = Time + TimeSpan.FromMinutes(Math.Max(0, s.StartMinutes)),
            // 地面机的剧本高度常写成 0，按机场标高算
            Position = s.Position, AltitudeFt = grounded ? elevation : s.AltitudeFt, HeadingTrue = heading, TrackTrue = heading,
            ReactionDelay = (s.DelayMin, Math.Max(s.DelayMin, s.DelayMax)),
            AssignedAltitudeFt = requested ?? (grounded ? RoundUp(elevation + 3000) : s.AltitudeFt),
        };
        var p = new Pilot
        {
            Source = s, Perf = Performance.For(type, Scenario.Performance), HoldHeadingTrue = heading, StartsOnGround = grounded
        };
        _aircraft.Add(ac);
        _pilots[ac] = p;
        ParseRoute(ac, p, s.Route, warnings);

        if (!grounded)
        {
            // 剧本速度是地速
            ac.IasKt = s.SpeedKt > 40
                ? Math.Min(Atmosphere.TasToIas(Math.Max(40, s.SpeedKt + Headwind(heading)), s.AltitudeFt), p.Perf.MaxIas)
                : Math.Min(AutoIas(ac, p), 250); // 没写速度：按进终端区的常见速度
            p.CarriedIas = ac.IasKt;
            UpdateGroundVector(ac);
        }
        return ac;
    }

    private static double RoundUp(double feet) => Math.Ceiling(feet / 100) * 100;

    private void Enter(Aircraft ac)
    {
        if (Time < ac.SpawnAt) ac.SpawnAt = Time;
        ac.Phase = _pilots[ac].StartsOnGround ? FlightPhase.Parked : FlightPhase.Airborne;
        Spawned?.Invoke(ac);
    }

    [GeneratedRegex(@"^ILS(\d{1,2}[LCRW]?)$")] private static partial Regex IlsToken();

    private void ParseRoute(Aircraft ac, Pilot p, string route, List<string>? warnings)
    {
        foreach (var raw in route.ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var word = raw.Split('/')[0];
            if (word.Length == 0 || word == "DCT") continue;
            if (IlsToken().Match(word) is { Success: true } ils) p.RouteRunwayId = ils.Groups[1].Value;
            else if (!IsAirport(ac, word)) p.Tokens.Add(new RouteToken(word, null));
        }
        ResolveTokens(ac, p);
        ac.Route = Legs(p);
        ac.Lateral = LateralMode.Route;
        var missing = p.Tokens.Where(t => t.Leg is null).Select(t => t.Name).ToArray();
        if (missing.Length > 0) warnings?.Add(L.F($"{ac.Callsign}：找不到航路点 {string.Join(' ', missing)}。"));
        if (p.RouteRunwayId is { } id)
        {
            ac.AssignedRunway = p.RouteRunway = LookupRunway(ac, id);
            if (p.RouteRunway is null) warnings?.Add(L.F($"{ac.Callsign}：找不到跑道 {id}，不能自动进近。"));
        }
    }

    /// <summary>换掉整条航路（FP）。</summary>
    internal void ReplaceRoute(Aircraft ac, string route)
    {
        var p = _pilots[ac];
        p.Tokens.Clear();
        p.RouteRunway = null;
        p.RouteRunwayId = null;
        p.RouteEndReported = false;
        ac.AssignedRunway = null;
        ac.RouteIndex = 0;
        ParseRoute(ac, p, route, null);
    }

    /// <summary>把当前点之后的航路换成程序里 from 起的点（JARR）。</summary>
    internal void ReplaceAfter(Aircraft ac, int index, Procedure procedure, int from)
    {
        var p = _pilots[ac];
        var kept = ac.Route.Take(index + 1).ToList();
        p.Tokens.Clear();
        p.Tokens.AddRange(kept.Select(l => new RouteToken(l.Name, l)));
        p.Tokens.AddRange(ProcedureTokens(procedure, from, procedure.Points.Count));
        ResolveTokens(ac, p);
        ac.Route = Legs(p);
    }

    private bool IsAirport(Aircraft ac, string word) =>
        word.Equals(ac.Plan.Destination, StringComparison.OrdinalIgnoreCase) || word.Equals(ac.Plan.Departure, StringComparison.OrdinalIgnoreCase)
        || (word.Length == 4 && (Scenario.Runways.Any(r => r.Airport == word) || Nav.Find(word, ac.Position)?.Kind == NavKind.Airport));

    /// <summary>把航路代号和进离场程序名换成途经的点。</summary>
    private void ExpandRoute(Aircraft ac, Pilot p)
    {
        for (var i = 0; i < p.Tokens.Count; i++)
        {
            var name = p.Tokens[i].Name;
            if (p.Tokens[i].Leg is not null || Nav.Find(name, ac.Position) is not null) continue;
            var before = i > 0 ? p.Tokens[i - 1].Name : "";
            var after = i + 1 < p.Tokens.Count ? p.Tokens[i + 1].Name : "";
            List<RouteToken>? replacement = null;
            if (Nav.Extra is { } extra && extra.IsAirway(name))
                replacement = extra.Along(name, before, after, (i > 0 ? p.Tokens[i - 1].Leg?.Position : null) ?? ac.Position)
                    ?.Select(q => new RouteToken(q.Name, new RouteLeg(q.Name, q.Position))).ToList();
            else if (ProcedureNamed(ac, p, name, i == 0) is { } procedure)
            {
                var from = procedure.Points.ToList().FindLastIndex(q => q == before) + 1;
                var to = after.Length > 0 && procedure.Points.ToList().IndexOf(after, from) is >= 0 and var found ? found : procedure.Points.Count;
                replacement = ProcedureTokens(procedure, from, to);
            }
            if (replacement is null) continue;
            p.Tokens.RemoveAt(i);
            p.Tokens.InsertRange(i, replacement);
            i += replacement.Count - 1;
        }
    }

    private static List<RouteToken> ProcedureTokens(Procedure procedure, int from, int to) => Enumerable.Range(from, Math.Max(0, to - from))
        .Select(k => new RouteToken(procedure.Points[k], procedure.Legs.Count > 0 ? procedure.Legs[k] : null)).ToList();

    private Procedure? ProcedureNamed(Aircraft ac, Pilot p, string name, bool departure)
    {
        if (name.Length < 5 || !name.Any(char.IsAsciiDigit)) return null;
        var kind = departure ? ProcedureKind.Sid : ProcedureKind.Star;
        var runway = departure ? NearestRunway(ac)?.Id : p.RouteRunwayId;
        return Nav.ProceduresAt(departure ? ac.Plan.Departure : ac.Plan.Destination)
            .Where(q => q.Kind == kind && SameProcedure(q.Name, name)).OrderByDescending(q => runway is not null && SameRunway(q.Runway, runway)).FirstOrDefault();
    }

    /// <summary>NavData 的程序名最多 6 位：AVBOX7X 写作 AVBO7X。</summary>
    internal static bool SameProcedure(string a, string b)
    {
        static string Short(string s) => s.Length > 6 ? s[..4] + s[^2..] : s;
        return a.Equals(b, StringComparison.OrdinalIgnoreCase) || Short(a).Equals(Short(b), StringComparison.OrdinalIgnoreCase);
    }

    private void ResolveTokens(Aircraft ac, Pilot p)
    {
        ExpandRoute(ac, p);
        var near = ac.Position;
        foreach (var token in p.Tokens)
        {
            token.Leg ??= Nav.Find(token.Name, near) is { } point ? new RouteLeg(point.Name, point.Position) : null;
            if (token.Leg is { } leg) near = leg.Position;
        }
    }

    // —— 查找 ——

    /// <summary>着陆跑道：先剧本 ILS 行，再导航数据里目的地的，最后就近。</summary>
    internal Runway? LookupRunway(Aircraft ac, string id, string? at = null)
    {
        id = id.ToUpperInvariant();
        id = id.StartsWith("ILS", StringComparison.Ordinal) ? id[3..] : id.TrimStart('I');
        var airport = at ?? ac.Plan.Destination.ToUpperInvariant();
        return Scenario.Runways.Where(r => SameRunway(r.Id, id) && (r.Airport.Length == 0 || airport.Length == 0 || r.Airport == airport))
                .MinBy(r => Geo.DistanceNm(r.Threshold, ac.Position))
            ?? (airport.Length > 0 ? Nav.FindRunway(airport, id, ac.Position) : null)
            ?? Nav.FindRunway(null, id, ac.Position);
    }

    internal static bool SameRunway(string a, string b) => a.TrimStart('0') == b.TrimStart('0');

    /// <summary>离航空器最近的跑道方向，优先机头朝向一致的。起飞没说跑道时用。</summary>
    internal Runway? NearestRunway(Aircraft ac) => Scenario.Runways.Concat(Nav.Runways)
        .Where(r => Geo.DistanceNm(r.Threshold, ac.Position) < 4)
        .MinBy(r => Geo.DistanceNm(r.Threshold, ac.Position) + Math.Abs(Geo.TurnDelta(ac.HeadingTrue, r.HeadingTrue)) / 180);

    /// <summary>按完整呼号或唯一的部分呼号找机；找不到或不唯一返回 null。</summary>
    public Aircraft? Find(string callsignPart)
    {
        var part = callsignPart.Trim();
        if (part.Length == 0) return null;
        if (_aircraft.Find(a => a.Callsign.Equals(part, StringComparison.OrdinalIgnoreCase)) is { } exact) return exact;
        var matches = _aircraft.Where(a => a.Callsign.Contains(part, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    // —— 增删 ——

    /// <summary>加一架机；StartMinutes 从现在算起。呼号已存在时抛 ArgumentException。</summary>
    public Aircraft Add(ScenarioAircraft aircraft)
    {
        if (Exists(aircraft.Callsign)) throw new ArgumentException(L.F($"呼号 {aircraft.Callsign} 已存在。"));
        var ac = Create(aircraft, null);
        if (ac.SpawnAt <= Time) Enter(ac);
        UpdateStatus(ac);
        return ac;
    }

    public void SpawnNow(Aircraft aircraft)
    {
        if (aircraft.Phase != FlightPhase.Pending || !_pilots.ContainsKey(aircraft)) return;
        Enter(aircraft);
        UpdateStatus(aircraft);
    }

    public void Remove(Aircraft aircraft)
    {
        if (!_aircraft.Remove(aircraft)) return;
        _pilots.Remove(aircraft);
        aircraft.PendingCommands = 0;
        Removed?.Invoke(aircraft);
    }

    /// <summary>当前局面导出成剧本，给“另存为”用。时间以现在为零点。</summary>
    public Scenario Snapshot() => Scenario with
    {
        Warnings = [],
        Aircraft = _aircraft.Select(ac =>
        {
            var p = _pilots[ac];
            var words = p.Tokens.Where(t => t.Leg is null || ac.Route.IndexOf(t.Leg) >= ac.RouteIndex).Select(t => t.Name).ToList();
            if (ac.Plan.Destination.Length > 0) words.Add(ac.Plan.Destination);
            if ((ac.AssignedRunway?.Id ?? p.RouteRunwayId) is { } runway) words.Add("ILS" + runway);
            var pending = ac.Phase == FlightPhase.Pending;
            return p.Source with
            {
                Callsign = ac.Callsign, Type = ac.Type, Squawk = ac.Squawk, Transponder = ac.Transponder, Position = ac.Position,
                AltitudeFt = ac.AltitudeFt, HeadingTrue = ac.HeadingTrue, Plan = ac.Plan, Route = string.Join(' ', words),
                SpeedKt = pending ? p.Source.SpeedKt : ac.GroundSpeedKt,
                RequestedAltitudeFt = ac.AssignedAltitudeFt,
                StartMinutes = pending ? Math.Max(0, (ac.SpawnAt - Time).TotalMinutes) : 0,
            };
        }).ToArray()
    };

    public double ToMagnetic(double headingTrue) => Geo.Normalize360(headingTrue - Nav.MagneticVariation);
    public double ToTrue(double headingMag) => Geo.Normalize360(headingMag + Nav.MagneticVariation);

    /// <summary>三位航向文字，正北写 360。</summary>
    public static string HeadingText(double heading)
    {
        var n = (int)Math.Round(Geo.Normalize360(heading)) % 360;
        return (n == 0 ? 360 : n).ToString("000");
    }

    // —— 指令 ——

    [GeneratedRegex(@"^([A-Z]+)([\d.].*)$")] private static partial Regex Compact();

    private sealed record Parsed(string Text, Command Command, IReadOnlyList<string> Args, string RawArgs);

    /// <summary>执行一条或多条（逗号或分号分隔）指令。target 为 null 时只接受全局指令。</summary>
    public CommandResult Execute(Aircraft? target, string text)
    {
        var parsed = new List<Parsed>();
        foreach (var part in SplitCommands(text))
        {
            if (Parse(part, target) is not { } item) return CommandResult.Fail(Unknown(part));
            if (!item.Command.Global)
            {
                if (target is null) return CommandResult.Fail(L.F($"{item.Command.Names[0]} 需要先选择航空器。"));
                if (!_pilots.ContainsKey(target)) return CommandResult.Fail(L.F($"{target.Callsign} 已不在场。"));
            }
            if (item.Command.Validate?.Invoke(Context(target, item)) is { } error)
                return CommandResult.Fail(L.F($"{item.Command.Names[0]}：{error}（用法：{L.T(item.Command.Usage)}）"));
            parsed.Add(item);
        }
        if (parsed.Count == 0) return CommandResult.Fail(L.T("没有输入指令。"));

        var batch = ++_batch;
        double? delay = null;
        var replies = new List<string>();
        foreach (var item in parsed)
        {
            // 同一批里前面的 DEL 会让目标机消失
            if (!item.Command.Global && !_pilots.ContainsKey(target!)) return Failure(L.F($"{target!.Callsign} 已不在场。"));
            var delayed = !item.Command.Global && item.Command.Delayable && UseReactionDelay
                && target!.Phase != FlightPhase.Pending && target.ReactionDelay.Max > 0;
            if (delayed)
            {
                delay ??= target!.ReactionDelay.Min + Random.NextDouble() * (target.ReactionDelay.Max - target.ReactionDelay.Min);
                Enqueue(target!, item, batch, delay.Value);
                replies.Add(L.F($"{item.Text}（约 {delay:0} 秒后执行）"));
                continue;
            }
            // 立即执行的新指令同样作废排队中的同类旧指令
            if (!item.Command.Global) DropQueued(target!, BuiltInCommands.Slot(item.Command), batch);
            var result = item.Command.Execute(Context(target, item));
            if (!result.Ok) return Failure(result.Message);
            replies.Add(result.Message);
        }
        UpdateStatus();
        return CommandResult.Success(string.Join("；", replies));

        CommandResult Failure(string message)
        {
            UpdateStatus();
            return CommandResult.Fail(string.Join("；", replies.Append(message)));
        }
    }

    private CommandContext Context(Aircraft? target, Parsed p) => new(this, p.Command.Global ? null : target, p.Args, p.RawArgs);

    private static string Unknown(string part)
    {
        var name = part.Trim().Split(' ')[0].ToUpperInvariant();
        return BuiltInCommands.Unsupported.TryGetValue(name, out var reason) ? L.F($"{name} 不支持：{L.T(reason)}") : L.F($"未知指令：{part}");
    }

    [GeneratedRegex(@"^((AT|WAIT|DELAY)\s+\S+\s+)*(SAYF?|REMARKS)\s", RegexOptions.IgnoreCase)] private static partial Regex FreeText();

    /// <summary>SAY、REMARKS 后面的内容整段保留，不按逗号拆。</summary>
    private static IEnumerable<string> SplitCommands(string text)
    {
        var rest = text.Trim();
        while (rest.Length > 0)
        {
            var cut = FreeText().IsMatch(rest) ? -1 : rest.IndexOfAny([',', ';', '，', '；']);
            var part = (cut < 0 ? rest : rest[..cut]).Trim();
            rest = cut < 0 ? "" : rest[(cut + 1)..].Trim();
            if (part.Length > 0) yield return part;
        }
    }

    private Parsed? Parse(string part, Aircraft? target)
    {
        var pieces = part.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        var name = pieces[0].ToUpperInvariant();
        var raw = pieces.Length > 1 ? pieces[1].Trim() : "";
        var command = Commands.Find(name);
        // 连写：C120、FH090、ILS36L
        if (command is null && Compact().Match(name) is { Success: true } m && (command = Commands.Find(m.Groups[1].Value)) is not null)
            raw = (m.Groups[2].Value + " " + raw).Trim();
        if (command is null) return null;
        var args = raw.ToUpperInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        // 同一个词在地面和空中意思不同
        var ground = target?.Phase is FlightPhase.Parked or FlightPhase.Taxi;
        if (ground && name == "PH") command = Commands.Find("LUAW")!;
        else if (ground && name == "HOLD" && args.Length == 0) command = Commands.Find("HP")!;
        else if (name == "D" && args.Length == 2) command = Commands.Find("DEPART")!;
        return new Parsed(part.ToUpperInvariant(), command, args, raw);
    }

    private void DropQueued(Aircraft ac, string slot, int batch)
    {
        var queue = _pilots[ac].Queue;
        if (slot.Length > 0) queue.RemoveAll(q => q.Slot == slot && q.Batch != batch);
        CountPending(ac, _pilots[ac]);
    }

    private void Enqueue(Aircraft ac, Parsed item, int batch, double delay)
    {
        var slot = BuiltInCommands.Slot(item.Command);
        DropQueued(ac, slot, batch);
        var queue = _pilots[ac].Queue;
        var due = Time + TimeSpan.FromSeconds(delay);
        // 后下的指令不能抢在先下的前面执行
        if (queue.Count > 0 && queue[^1].Due > due) due = queue[^1].Due;
        queue.Add(new QueuedCommand(due, slot, batch, item.Text, item.Command, item.Args, item.RawArgs, Units));
        CountPending(ac, _pilots[ac]);
    }

    private void RunQueue(Aircraft ac, Pilot p)
    {
        while (p.Queue.Count > 0 && p.Queue[0].Due <= Time)
        {
            var q = p.Queue[0];
            p.Queue.RemoveAt(0);
            CountPending(ac, p);
            var result = InUnits(q.Units, () => q.Command.Execute(new CommandContext(this, ac, q.Args, q.RawArgs)));
            if (!result.Ok) Say(ac, L.F($"无法执行 {q.Text}：{result.Message}"));
            if (!_pilots.ContainsKey(ac)) return;
        }
    }
}
