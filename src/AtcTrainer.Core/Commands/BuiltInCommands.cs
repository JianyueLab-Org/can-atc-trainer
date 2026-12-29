using System.Globalization;
using System.Text.RegularExpressions;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Commands;

/// <summary>主程序自带的指令。</summary>
public static partial class BuiltInCommands
{
    private const string Lateral = "航向", Vertical = "高度", Speed = "速度", Approach = "进近", Transponder = "应答机", Ground = "地面", Other = "其他", Global = "全局";

    // 同一槽位的新指令作废排队中的旧指令；没有槽位的（含插件指令）互不影响
    private static readonly Dictionary<string, string> Slots = new()
    {
        ["FH"] = "lat", ["TL"] = "lat", ["TR"] = "lat", ["LT"] = "lat", ["RT"] = "lat", ["PH"] = "lat", ["DCT"] = "lat", ["RR"] = "lat",
        ["HOLD"] = "lat", ["ORBIT"] = "lat", ["T"] = "lat", ["ML3"] = "lat", ["MR3"] = "lat",
        ["ELD"] = "lat", ["ERD"] = "lat", ["ELB"] = "lat", ["ERB"] = "lat", ["ELC"] = "lat", ["ERC"] = "lat", ["EF"] = "lat", ["C"] = "alt", ["D"] = "alt", ["A"] = "alt", ["VS"] = "vs", ["EX"] = "vs", ["EXP"] = "vs", ["NORM"] = "vs", ["AD"] = "alt", ["DVIA"] = "alt", ["CVIA"] = "alt", ["AS"] = "spd", ["AAP"] = "app",
        ["S"] = "spd", ["M"] = "spd", ["NS"] = "spd", ["RFAS"] = "spd", ["ILS"] = "app", ["JFAC"] = "app", ["XAPP"] = "app", ["GA"] = "app",
        ["SQ"] = "sq", ["SQI"] = "sq", ["SQV"] = "sq", ["TG"] = "opt", ["SG"] = "opt", ["LA"] = "opt", ["FS"] = "opt",
        ["HP"] = "gnd", ["RES"] = "gnd", ["CTO"] = "gnd", ["TAXI"] = "gnd",
        ["RWY"] = "gnd", ["LUAW"] = "gnd", ["CTOC"] = "gnd", ["CTOMLT"] = "gnd", ["CTOMRT"] = "gnd", ["PUSH"] = "gnd",
    };

    internal static string Slot(Command command) => Slots.GetValueOrDefault(command.Names[0], "");

    public static void Register(CommandRegistry registry)
    {
        void Add(string names, string usage, string description, string category, Func<CommandContext, CommandResult> run,
            Func<CommandContext, string?> validate, bool delay = true) =>
            registry.Add(new Command(names.Split(' '), usage, description, run, category == Global, delay && category != Global, validate, category));

        // —— 航向 / 航路 ——
        Add("FH H HDG", "FH 090", "飞指定磁航向，走最短方向；会取消进近许可", Lateral, x => FlyHeading(x, TurnDirection.Shortest), HeadingError);
        Add("TL", "TL 090", "左转到磁航向", Lateral, x => FlyHeading(x, TurnDirection.Left), HeadingError);
        Add("TR", "TR 090", "右转到磁航向", Lateral, x => FlyHeading(x, TurnDirection.Right), HeadingError);
        Add("LT", "LT 20", "左转指定度数", Lateral, x => TurnBy(x, -1), DegreesError);
        Add("RT", "RT 20", "右转指定度数", Lateral, x => TurnBy(x, 1), DegreesError);
        Add("PH FPH FCH", "PH", "保持当前航向", Lateral, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            var heading = CurrentHeading(x.Sim, x.Aircraft!);
            SetHeading(x.Sim, x.Aircraft!, heading, TurnDirection.Shortest);
            return Ok(L.F($"保持航向 {SimEngine.HeadingText(heading)}"));
        }, NoArgs);
        Add("DCT", "DCT AA443", "直飞航路点；在航路中则跳到该点，否则飞到后接剩余航路", Lateral, Direct, PointError);
        Add("RR ROUTE", "RR", "恢复沿航路飞行", Lateral, x =>
        {
            var ac = x.Aircraft!;
            if (ac.RouteIndex >= ac.Route.Count) return Fail(L.T("没有剩余航路"));
            FollowRoute(x.Sim, ac);
            return Ok(L.F($"恢复航路，飞往 {ac.Route[ac.RouteIndex].Name}"));
        }, NoArgs);
        Add("HOLD", "HOLD AA443 [入航航迹] [边长] L", "在航路点等待（缺省右等待）；航迹为磁航迹，边长单位海里。不写点则在当前位置等待", Lateral, Hold, HoldError);
        Add("ORBIT", "ORBIT L", "原地盘旋，L 左 / R 右", Lateral, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            var left = x.Args[0] == "L";
            x.Sim.EnterLateral(x.Aircraft!, LateralMode.Orbit);
            x.Sim.PilotOf(x.Aircraft!).OrbitLeft = left;
            return Ok(left ? L.T("左盘旋") : L.T("右盘旋"));
        }, x => x.Args is ["L"] or ["R"] ? null : L.T("要写 L 或 R"));

        // —— 进近 ——
        Add("ILS CAPP CTL APP", "ILS 36L [机场]", "许可 ILS 进近；截获前保持原航向或航路。已指定过跑道时可以不写", Approach, x => ClearApproach(x, false), ApproachError);
        Add("XAPP", "XAPP", "取消进近许可，保持当前航向（或继续航路）和高度", Approach, CancelIls, NoArgs);
        Add("GA", "GA [高度]", "复飞：保持航迹，爬升到指定高度（缺省机场标高 + 3000 英尺）", Approach, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            double? altitude = x.Args.Count > 0 && x.Sim.Units.TryParseAltitude(x.Args[0], out var feet) ? feet : null;
            x.Sim.GoAround(x.Aircraft!, altitude);
            return Ok(L.F($"复飞，上升到 {Alt(x.Sim, x.Aircraft!.AssignedAltitudeFt)}"));
        }, x => x.Args.Count == 0 ? null : AltitudeError(x));

        // —— 高度 ——
        Add("C CLIMB", "C 120", "上升到高度", Vertical, x => ChangeAltitude(x, 1), AltitudeError);
        Add("D DESCEND", "D 60", "下降到高度", Vertical, x => ChangeAltitude(x, -1), AltitudeError);
        Add("A ALT CM DM", "A 80", "上升或下降到高度", Vertical, x => ChangeAltitude(x, 0), AltitudeError);
        Add("VS", "VS 1500", "指定升降率（英尺 / 分），0 恢复正常；到达高度后自动取消", Vertical, x =>
        {
            var fpm = Math.Abs(Number(x.Args[0])!.Value);
            x.Aircraft!.AssignedVsFpm = fpm > 0 ? fpm : null;
            x.Aircraft.Expedite = false;
            return Ok(fpm > 0 ? L.F($"升降率 {fpm:0}") : L.T("升降率恢复正常"));
        }, x => x.Args.Count == 1 && Number(x.Args[0]) is { } v && Math.Abs(v) is 0 or (>= 100 and <= 6000) ? null : L.T("升降率要在 100 到 6000 之间，或 0"));
        Add("EX", "EX", "加速升降（升降率提高一半），到达高度后自动取消；再发一次取消", Vertical, x =>
        {
            x.Aircraft!.Expedite = !x.Aircraft.Expedite;
            x.Aircraft.AssignedVsFpm = null;
            return Ok(x.Aircraft.Expedite ? L.T("加速升降") : L.T("取消加速升降"));
        }, NoArgs);

        // —— 速度 ——
        Add("S SPD SPEED DS IS SL SLOW", "S 210 [航路点]", "指定表速，0 恢复正常；写了航路点则过点后恢复正常。五边最后 4.5 海里仍会减到进近速度", Speed, AssignSpeed, SpeedError);
        Add("M MACH", "M .78", "指定马赫数，也可写 78", Speed, x =>
        {
            x.Aircraft!.AssignedMach = Mach(x.Args[0]);
            x.Aircraft.AssignedIasKt = null;
            x.Aircraft.AutoSpeed = false;
            x.Sim.DropTriggers(x.Aircraft, "spd");
            return Ok(L.F($"马赫 {Mach(x.Args[0]):0.00}"));
        }, x => x.Args.Count == 1 && Mach(x.Args[0]) is >= 0.3 and <= 0.92 ? null : L.T("马赫数要在 0.30 到 0.92 之间"));
        Add("NS RNS", "NS", "恢复正常速度", Speed, NormalSpeed, NoArgs);

        // —— 应答机 ——
        Add("SQ SQUAWK", "SQ 2101", "应答机编码", Transponder, x =>
        {
            x.Aircraft!.Squawk = x.Args[0];
            return Ok(L.F($"应答机 {x.Args[0]}"));
        }, SquawkError);
        Add("SQC SN", "SQC", "应答机 C 模式", Transponder, x => SetMode(x, TransponderMode.ModeC, L.T("应答机 C 模式")), NoArgs);
        Add("SQS SS", "SQS", "应答机待机", Transponder, x => SetMode(x, TransponderMode.Standby, L.T("应答机待机")), NoArgs);
        Add("ID IDENT", "ID", "应答机识别，持续 15 秒", Transponder, x =>
        {
            x.Sim.PilotOf(x.Aircraft!).IdentUntil = x.Sim.Time + TimeSpan.FromSeconds(15);
            return SetMode(x, TransponderMode.Ident, L.T("识别"));
        }, NoArgs);

        // —— 地面 ——
        Add("HP", "HP", "滑行中停住；地面上也可写 HOLD", Ground, x =>
        {
            if (x.Aircraft!.Phase != FlightPhase.Taxi) return Fail(L.T("不在滑行"));
            x.Sim.PilotOf(x.Aircraft).TaxiHeld = true;
            return Ok(L.T("原地等待"));
        }, NoArgs);
        Add("RES", "RES", "继续滑行；在跑道外等待时表示穿越", Ground, Resume, NoArgs);
        Add("TAXI", "TAXI A1 A2 36R [HS 36L]", "依次滑到各点；最后写跑道号则在该跑道外等待，HS 后写途中要停的跑道", Ground, Taxi, TaxiError);
        Add("CTO", "CTO [跑道] [航向] [高度]", "许可起飞；不在跑道上会先滑进去。三位数是离场航向，高度写 5900 或 FL120", Ground, Takeoff, TakeoffError);

        // —— 其他 ——
        Add("SAY SAYF", "SAY 文字", "让机组在频率上说一句话", Other, x =>
        {
            x.Sim.Say(x.Aircraft!, x.RawArgs);
            return Ok(L.F($"已发送：{x.RawArgs}"));
        }, x => x.RawArgs.Length > 0 ? null : L.T("没有内容"), delay: false);
        Add("SPAWN", "SPAWN", "待入场的航空器立即入场", Other, x =>
        {
            if (x.Aircraft!.Phase != FlightPhase.Pending) return Fail(L.T("已经在场"));
            x.Sim.SpawnNow(x.Aircraft);
            return Ok(L.F($"{x.Aircraft.Callsign} 入场"));
        }, NoArgs, delay: false);
        Add("DEL", "DEL", "删除航空器", Other, x =>
        {
            x.Sim.Remove(x.Aircraft!);
            return Ok(L.F($"已删除 {x.Aircraft!.Callsign}"));
        }, NoArgs, delay: false);

        // —— 全局 ——
        Add("PAUSE P", "PAUSE", "暂停仿真", Global, x => { x.Sim.Paused = true; return Ok(L.T("已暂停")); }, NoArgs);
        Add("RUN UNPAUSE U UN UNP UP", "RUN", "继续仿真", Global, x => { x.Sim.Paused = false; return Ok(L.T("继续运行")); }, NoArgs);
        Add("RATE SIMRATE", "RATE 2", "仿真倍率，0.25 到 16", Global, x =>
        {
            x.Sim.Rate = Number(x.Args[0])!.Value;
            return Ok(L.F($"倍率 {x.Sim.Rate:0.##}x"));
        }, x => x.Args.Count == 1 && Number(x.Args[0]) is >= 0.25 and <= 16 ? null : L.T("倍率要在 0.25 到 16 之间"));
        Add("WIND", "WIND 270/15", "风：来向（真）/ 风速；WIND 0 为静风", Global, x =>
        {
            var (from, speed) = Wind(x)!.Value;
            x.Sim.WindFromTrue = Geo.Normalize360(from);
            x.Sim.WindKt = speed;
            return Ok(speed > 0 ? L.F($"风 {SimEngine.HeadingText(from)}/{Spd(x.Sim, speed)}") : L.T("静风"));
        }, x => Wind(x) is null ? L.T("格式不对") : null);
        Add("ADD", "ADD CCA123 A320 AA443 9800 [航向] [航路…]", "新增航空器。位置可写航路点、点/磁方位/距离，或 36L/10（五边 10 海里，高度可省）。也可用 ATCTrainer 写法：ADD I L J 36L 10", Global,
            x => NewAircraft(x) is ({ } spec, _) ? Ok(L.F($"已加入 {x.Sim.Add(spec).Callsign}")) : Fail(NewAircraft(x).Error!), x => NewAircraft(x).Error);
        RegisterAuto(Add);
        RegisterClassic(registry);
    }

    // —— 小工具 ——

    private static CommandResult Ok(string message) => CommandResult.Success(message);
    private static CommandResult Fail(string message) => CommandResult.Fail(message);
    private static string Alt(SimEngine sim, double feet) => $"{sim.Units.FormatAltitude(feet)} {sim.Units.AltitudeUnit}";
    private static string Spd(SimEngine sim, double knots) => $"{sim.Units.FormatSpeed(knots)} {sim.Units.SpeedUnit}";
    private static double? Number(string text) => double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) ? v : null;
    private static double? Mach(string text) => Number(text) is not { } v ? null : v >= 10 ? v / 100 : v;
    private static double CurrentHeading(SimEngine sim, Aircraft ac) => Math.Round(sim.ToMagnetic(ac.HeadingTrue));

    [GeneratedRegex("^[0-7]{4}$")] private static partial Regex SquawkCode();
    [GeneratedRegex(@"^\d{1,2}[LCR]?$")] private static partial Regex RunwayId();

    // —— 预检 ——

    private static string? NoArgs(CommandContext x) => x.Args.Count == 0 ? null : L.T("不需要参数");
    private static string? HeadingError(CommandContext x) => x.Args.Count == 1 && Number(x.Args[0]) is >= 0 and <= 360 ? null : L.T("航向要在 001 到 360 之间");
    private static string? DegreesError(CommandContext x) => x.Args.Count == 1 && Number(x.Args[0]) is > 0 and < 360 ? null : L.T("度数要在 1 到 359 之间");
    private static string? AltitudeError(CommandContext x) => x.Args.Count == 1 && x.Sim.Units.TryParseAltitude(x.Args[0], out _) ? null : L.T("高度不对");

    // —— 执行时的状态检查（待入场的机可以预先设航向、高度等） ——

    private static string? NotFlying(CommandContext x) => x.Aircraft!.Phase is FlightPhase.Airborne or FlightPhase.Approach ? null : L.T("不在空中");
    private static string? NotOnGround(CommandContext x) => x.Aircraft!.Phase is FlightPhase.Parked or FlightPhase.Taxi ? null : L.T("不在地面等待或滑行");
    private static string? Landing(CommandContext x) => x.Aircraft!.Phase == FlightPhase.Rollout ? L.T("正在着陆滑跑") : null;

    // —— 横向 ——

    private static void SetHeading(SimEngine sim, Aircraft ac, double magnetic, TurnDirection direction)
    {
        sim.EnterLateral(ac, LateralMode.Heading);
        magnetic = Geo.Normalize360(magnetic);
        ac.AssignedHeadingMag = magnetic == 0 ? 360 : magnetic;
        SimEngine.StartTurn(ac, sim.PilotOf(ac), sim.ToTrue(magnetic), direction);
    }

    private static CommandResult FlyHeading(CommandContext x, TurnDirection direction)
    {
        if (Landing(x) is { } error) return Fail(error);
        var heading = Number(x.Args[0])!.Value;
        var note = x.Aircraft!.Lateral == LateralMode.Approach ? L.T("（已取消进近）") : "";
        SetHeading(x.Sim, x.Aircraft, heading, direction);
        var verb = direction switch { TurnDirection.Left => L.T("左转航向"), TurnDirection.Right => L.T("右转航向"), _ => L.T("航向") };
        return Ok($"{verb} {SimEngine.HeadingText(heading)}{note}");
    }

    private static CommandResult TurnBy(CommandContext x, int sign)
    {
        if (NotFlying(x) is { } error) return Fail(error);
        var degrees = Number(x.Args[0])!.Value;
        var heading = CurrentHeading(x.Sim, x.Aircraft!) + sign * degrees;
        SetHeading(x.Sim, x.Aircraft!, heading, sign < 0 ? TurnDirection.Left : TurnDirection.Right);
        return Ok(L.F($"{(sign < 0 ? L.T("左") : L.T("右"))}转 {degrees:0} 度，航向 {SimEngine.HeadingText(heading)}"));
    }

    private static void FollowRoute(SimEngine sim, Aircraft ac)
    {
        sim.EnterLateral(ac, LateralMode.Route);
        ac.AssignedRunway = sim.PilotOf(ac).RouteRunway;
    }

    /// <summary>先在航路里找（前方优先），再查导航数据。</summary>
    private static RouteLeg? Point(CommandContext x, string name)
    {
        var ac = x.Aircraft!;
        return ac.Route.Skip(ac.RouteIndex).Concat(ac.Route).FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            ?? (x.Sim.Nav.Find(name, ac.Position) is { } p ? new RouteLeg(p.Name, p.Position) : null);
    }

    private static string? PointError(CommandContext x) => x.Args.Count != 1 ? L.T("要写一个航路点") : Point(x, x.Args[0]) is null ? L.F($"找不到航路点 {x.Args[0]}") : null;

    private static CommandResult Direct(CommandContext x)
    {
        if (Landing(x) is { } error) return Fail(error);
        var ac = x.Aircraft!;
        if (Point(x, x.Args[0]) is not { } leg) return Fail(L.F($"找不到航路点 {x.Args[0]}"));
        var pilot = x.Sim.PilotOf(ac);
        var index = ac.Route.IndexOf(leg, ac.RouteIndex);
        if (index < 0) index = ac.Route.IndexOf(leg);
        if (index < 0)
        {
            index = ac.RouteIndex;
            var at = index < ac.Route.Count ? pilot.Tokens.FindIndex(t => t.Leg == ac.Route[index]) : -1;
            pilot.Tokens.Insert(at < 0 ? pilot.Tokens.Count : at, new RouteToken(leg.Name, leg));
            ac.Route.Insert(index, leg);
        }
        FollowRoute(x.Sim, ac);
        ac.RouteIndex = index;
        pilot.RouteEndReported = false;
        return Ok(L.F($"直飞 {leg.Name}"));
    }

    private sealed record HoldOrder(string? Fix, bool Left, double? CourseMag, double? LegNm);

    private static HoldOrder? HoldArgs(CommandContext x)
    {
        var args = x.Args.ToList();
        var left = args.Count > 0 && IsLeft(args[^1]);
        if (args.Count > 0 && Side(args[^1]) is not null) args.RemoveAt(args.Count - 1);
        if (args.Count == 0) return new HoldOrder(null, left, null, null);
        if (args.Count > 3) return null;
        double? course = args.Count > 1 ? Number(args[1]) : null, leg = args.Count > 2 ? Number(args[2]) : null;
        if (args.Count > 1 && course is not (>= 0 and <= 360) || args.Count > 2 && leg is not (>= 1 and <= 50)) return null;
        return new HoldOrder(args[0], left, course, leg);
    }

    private static string? HoldError(CommandContext x) => HoldArgs(x) is not { } args ? L.T("格式不对")
        : args.Fix is { } fix && Point(x, fix) is null ? L.F($"找不到航路点 {fix}") : null;

    private static CommandResult Hold(CommandContext x)
    {
        if (NotFlying(x) is { } error) return Fail(error);
        var ac = x.Aircraft!;
        var (name, left, course, leg) = HoldArgs(x)!;
        var fix = name is null ? new RouteLeg(L.T("当前位置"), ac.Position) : Point(x, name);
        if (fix is null) return Fail(L.F($"找不到航路点 {name}"));
        // 等待点在航路上时，恢复航路要从它后面接着飞
        var index = ac.Route.IndexOf(fix);
        if (index >= ac.RouteIndex) ac.RouteIndex = index + 1;
        x.Sim.EnterLateral(ac, LateralMode.Hold);
        x.Sim.PilotOf(ac).Hold = new HoldState
        {
            Fix = fix, Left = left, FixedCourse = course is not null, InboundTrue = course is { } c ? x.Sim.ToTrue(c) : 0, LegNm = leg
        };
        return Ok(L.F($"在 {fix.Name} {(left ? L.T("左") : L.T("右"))}等待{(course is { } m ? L.F($"，入航 {SimEngine.HeadingText(m)}") : "")}{(leg is { } nm ? L.F($"，边长 {nm:0.#} 海里") : "")}"));
    }

    // —— 进近 ——

    private static Runway? ApproachRunway(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (x.Args.Count == 0) return ac.AssignedRunway ?? x.Sim.PilotOf(ac).RouteRunway ?? x.Sim.PilotOf(ac).Pattern?.Runway;
        var airport = x.Args.Count > 1 ? x.Args[1] : null;
        var runway = x.Sim.LookupRunway(ac, x.Args[0], airport);
        return airport is not null && runway?.Airport != airport ? null : runway;
    }

    private static string? ApproachError(CommandContext x) =>
        x.Args.Count > 2 ? L.T("只要跑道号和机场") : ApproachRunway(x) is not null ? null : x.Args.Count == 0 ? L.T("还没有指定过跑道，要写跑道号") : L.F($"找不到跑道 {string.Join(' ', x.Args)}");

    private static CommandResult ClearApproach(CommandContext x, bool localizerOnly)
    {
        if (NotFlying(x) is { } error) return Fail(error);
        var ac = x.Aircraft!;
        if (ApproachRunway(x) is not { } runway) return Fail(L.F($"找不到跑道 {string.Join(' ', x.Args)}"));
        if (x.Args.Count > 1) ac.Plan = ac.Plan with { Destination = x.Args[1] };
        if (ac.Lateral is LateralMode.Hold or LateralMode.Orbit or LateralMode.Pattern) SetHeading(x.Sim, ac, CurrentHeading(x.Sim, ac), TurnDirection.Shortest);
        else if (ac.AssignedRunway != runway || localizerOnly && ac.GlideslopeCaptured) x.Sim.CancelApproach(ac); // 换跑道，重新截获
        var pilot = x.Sim.PilotOf(ac);
        pilot.Pattern = null;
        pilot.LocalizerOnly = localizerOnly;
        ac.Lateral = LateralMode.Approach;
        ac.AssignedRunway = runway;
        return Ok(localizerOnly ? L.F($"加入 {runway.Id} 航向道，保持高度") : L.F($"许可 ILS{runway.Id} 进近"));
    }

    private static CommandResult CancelIls(CommandContext x)
    {
        var ac = x.Aircraft!;
        var pilot = x.Sim.PilotOf(ac);
        if (Landing(x) is { } error) return Fail(error);
        if (ac.Lateral != LateralMode.Approach && pilot.RouteRunwayId is null) return Fail(L.T("没有进近许可"));
        pilot.RouteRunway = null;
        pilot.RouteRunwayId = null;
        if (ac.Lateral != LateralMode.Approach) ac.AssignedRunway = null;
        else if (ac.AssignedHeadingMag is null && ac.RouteIndex < ac.Route.Count) FollowRoute(x.Sim, ac);
        else SetHeading(x.Sim, ac, ac.AssignedHeadingMag ?? CurrentHeading(x.Sim, ac), TurnDirection.Shortest);
        return Ok(L.T("取消进近"));
    }

    // —— 高度 / 应答机 ——

    private static CommandResult ChangeAltitude(CommandContext x, int direction)
    {
        var ac = x.Aircraft!;
        if (Landing(x) is { } error) return Fail(error);
        if (ac.GlideslopeCaptured) return Fail(L.T("已在下滑道上，先取消进近（XAPP）或复飞（GA）"));
        x.Sim.Units.TryParseAltitude(x.Args[0], out var feet);
        if (feet < x.Sim.Scenario.AirportElevationFt) return Fail(L.T("低于机场标高"));
        if (direction > 0 && feet < ac.AltitudeFt - 50) return Fail(L.F($"{Alt(x.Sim, feet)} 低于当前高度，下降用 D"));
        if (direction < 0 && feet > ac.AltitudeFt + 50) return Fail(L.F($"{Alt(x.Sim, feet)} 高于当前高度，上升用 C"));
        StopAutoAltitude(x);
        ac.AssignedAltitudeFt = feet;
        ac.Expedite = false;
        ac.AssignedVsFpm = null;
        var verb = Math.Abs(feet - ac.AltitudeFt) < 50 ? L.T("保持") : feet > ac.AltitudeFt ? L.T("上升到") : L.T("下降到");
        return Ok($"{verb} {Alt(x.Sim, feet)}");
    }

    private static CommandResult SetMode(CommandContext x, TransponderMode mode, string message)
    {
        x.Aircraft!.Transponder = mode;
        return Ok(message);
    }

    // —— 地面 ——

    private static LatLon? GroundPoint(CommandContext x, string name) => RunwayId().IsMatch(name)
        ? GroundRunway(x, name)?.Threshold
        : x.Sim.Nav.Find(name, x.Aircraft!.Position)?.Position;

    /// <summary>地面用的跑道：离飞机最近的同号跑道，不看目的地。</summary>
    private static Runway? GroundRunway(CommandContext x, string id)
    {
        var position = x.Aircraft!.Position;
        var runway = x.Sim.Scenario.Runways.Where(r => SimEngine.SameRunway(r.Id, id)).MinBy(r => Geo.DistanceNm(r.Threshold, position))
            ?? x.Sim.Nav.FindRunway(null, id, position);
        return runway is not null && Geo.DistanceNm(runway.Threshold, position) < 5 ? runway : null;
    }

    [GeneratedRegex(@"^\d{3}$")] private static partial Regex ThreeDigits();

    /// <summary>一两位数能对上附近跑道的按跑道；三位数按离场航向；其余按高度。写错返回 null。</summary>
    private static (Runway? Runway, double? Heading, double? Altitude)? TakeoffArgs(CommandContext x)
    {
        Runway? runway = null;
        double? heading = null, altitude = null;
        foreach (var arg in x.Args)
        {
            if (runway is null && heading is null && altitude is null && RunwayId().IsMatch(arg) && GroundRunway(x, arg) is { } found) runway = found;
            else if (heading is null && ThreeDigits().IsMatch(arg) && Number(arg) is <= 360 and var h) heading = h;
            else if (altitude is null && !ThreeDigits().IsMatch(arg) && x.Sim.Units.TryParseAltitude(arg, out var feet)) altitude = feet;
            else return null;
        }
        var pilot = x.Sim.PilotOf(x.Aircraft!);
        return (runway ?? pilot.DepartureRunway ?? pilot.TaxiRunway ?? x.Sim.NearestRunway(x.Aircraft!), heading, altitude);
    }

    private static string? TakeoffError(CommandContext x) =>
        TakeoffArgs(x) is not { } args ? L.T("跑道、航向或高度不对") : args.Runway is null ? L.T("附近没有跑道，请写明跑道号") : null;

    private static CommandResult Takeoff(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (NotOnGround(x) is { } error) return Fail(error);
        if (TakeoffArgs(x) is not ({ } runway, var heading, var altitude)) return Fail(L.T("找不到跑道"));
        if (altitude is { } feet) ac.AssignedAltitudeFt = feet;
        if (heading is { } h) SetHeading(x.Sim, ac, h, TurnDirection.Shortest);
        x.Sim.PilotOf(ac).Pattern = null;
        x.Sim.ClearTakeoff(ac, runway);
        return Ok(L.F($"跑道 {runway.Id} 可以起飞{(heading is { } m ? L.F($"，离场航向 {SimEngine.HeadingText(m)}") : "")}，上升到 {Alt(x.Sim, ac.AssignedAltitudeFt)}"));
    }

    // —— 全局 ——

    private static (double From, double Speed)? Wind(CommandContext x)
    {
        var parts = x.RawArgs.Split(['/', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["0"]) return (0, 0);
        if (parts.Length != 2 || Number(parts[0]) is not { } from || from is < 0 or > 360) return null;
        return x.Sim.Units.TryParseSpeed(parts[1], out var speed) && speed <= 150 ? (from, speed) : null;
    }

    private static (ScenarioAircraft? Aircraft, string? Error) NewAircraft(CommandContext x)
    {
        if (IsClassicAdd(x.Args)) return ClassicAircraft(x);
        var (sim, args) = (x.Sim, x.Args);
        if (args.Count < 3) return (null, L.T("至少要写呼号、机型和位置"));
        var callsign = args[0];
        if (callsign.Length is < 2 or > 10 || !callsign.All(char.IsAsciiLetterOrDigit)) return (null, L.F($"呼号 {callsign} 不对"));
        if (sim.Aircraft.Any(a => a.Callsign == callsign)) return (null, L.F($"呼号 {callsign} 已存在"));

        var near = sim.Scenario.Runways.FirstOrDefault()?.Threshold ?? sim.Nav.Center ?? sim.Aircraft.FirstOrDefault()?.Position ?? default;
        var place = args[2].Split('/');
        LatLon position;
        double? altitude = null, heading = null;
        Runway? final = null;
        if (place.Length == 2 && RunwayId().IsMatch(place[0]))
        {
            final = sim.Scenario.Runways.FirstOrDefault(r => SimEngine.SameRunway(r.Id, place[0])) ?? sim.Nav.FindRunway(null, place[0], near);
            if (final is null) return (null, L.F($"找不到跑道 {place[0]}"));
            if (Number(place[1]) is not { } distance || distance is < 2 or > 40) return (null, L.T("五边距离要在 2 到 40 海里之间"));
            position = Geo.Destination(final.Threshold, final.HeadingTrue + 180, distance);
            heading = final.HeadingTrue;
            altitude = sim.Scenario.AirportElevationFt + distance * 300; // 略低于 3 度下滑道
        }
        else
        {
            if (sim.Nav.Find(place[0], near) is not { } point) return (null, L.F($"找不到航路点 {place[0]}"));
            position = point.Position;
            if (place.Length == 3)
            {
                if (Number(place[1]) is not { } bearing || bearing is < 0 or > 360 || Number(place[2]) is not { } distance || distance is <= 0 or > 500)
                    return (null, L.T("方位或距离不对"));
                position = Geo.Destination(position, sim.ToTrue(bearing), distance);
            }
            else if (place.Length != 1) return (null, L.T("位置格式不对"));
        }

        var rest = args.Skip(3).ToList();
        if (rest.Count > 0 && sim.Units.TryParseAltitude(rest[0], out var feet)) { altitude = feet; rest.RemoveAt(0); }
        if (altitude is null) return (null, L.T("高度不对"));
        if (rest.Count > 0 && Number(rest[0]) is { } magnetic && magnetic is >= 0 and <= 360) { heading = sim.ToTrue(magnetic); rest.RemoveAt(0); }
        if (final is not null) rest = ["ILS" + final.Id];
        if (heading is null && rest.Count > 0 && sim.Nav.Find(rest[0], position) is { } first) heading = Geo.BearingTrue(position, first.Position);
        return (new ScenarioAircraft
        {
            Callsign = callsign, Type = args[1], Position = position, AltitudeFt = altitude.Value, HeadingTrue = heading ?? 0,
            Route = string.Join(' ', rest), Plan = new FlightPlan { AircraftType = args[1], Destination = final?.Airport ?? "" }
        }, null);
    }
}
