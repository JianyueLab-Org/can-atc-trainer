using System.Text.RegularExpressions;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Scenarios;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Commands;

/// <summary>ATCTrainer 用户习惯的指令：起落航线、条件指令、过点限制、塔台和地面。</summary>
public static partial class BuiltInCommands
{
    private const string Pattern = "起落航线", Later = "条件";

    /// <summary>ATCTrainer 有而这里做不到的指令，和原因。</summary>
    internal static readonly Dictionary<string, string> Unsupported = Reasons(
        ("没有滑行道数据", "EL ER EXIT LAHSO"),
        ("没有直升机模型", "CTOPP CTORH LAND"),
        ("请用 FP 写上航路代号，或用 DCT", "JAWY"),
        ("教员台只以机组身份连线，不能代替管制席位操作", "ACCEPT ACCEPTALL ANNOTATE AN BOX CANCEL CRUISE QZ DROP HO HOALL OK PO SCRATCHPAD SP STRIP TEMPALT TA TEMP QQ TRACK ONHO ONH OPENCHAT CLRD"),
        ("收不到管制分配的编码，请用 SQ 2101 写明，或用 RANDSQ", "SQALL"),
        ("选中航空器后雷达图上就有航路", "SHOWPATH HIDEPATH"));

    private static Dictionary<string, string> Reasons(params (string Reason, string Names)[] groups) =>
        groups.SelectMany(g => g.Names.Split(' ').Select(n => (n, g.Reason))).ToDictionary(x => x.n, x => x.Reason);

    private static void RegisterClassic(CommandRegistry registry)
    {
        void Add(string names, string usage, string description, string category, Func<CommandContext, CommandResult> run,
            Func<CommandContext, string?> validate, bool delay = true) =>
            registry.Add(new Command(names.Split(' '), usage, description, run, category == Global, delay && category != Global, validate, category));

        // —— 航向 / 航路 ——
        Add("T", "T 20 L", "向指定方向转指定度数", Lateral, x => TurnBy(x with { Args = [x.Args[0]] }, IsLeft(x.Args[1]) ? -1 : 1),
            x => x.Args.Count == 2 && Side(x.Args[1]) is not null ? DegreesError(x with { Args = [x.Args[0]] }) : L.T("要写度数和 L 或 R"));
        Add("DEPART DEP", "DEPART MINNK 030", "飞过航路点后改飞指定航向，也可写 D MINNK 030", Lateral, x =>
        {
            if (Ahead(x, x.Args[0]) is not { } leg) return Fail(L.F($"{x.Args[0]} 不在前方航路上"));
            x.Sim.AddTrigger(x.Aircraft!, new Trigger { Label = L.F($"过 {leg.Name}"), Text = $"FH {x.Args[1]}", Leg = leg, Slot = "depart" });
            return Ok(L.F($"过 {x.Args[0]} 后飞航向 {SimEngine.HeadingText(Number(x.Args[1])!.Value)}"));
        }, x => x.Args.Count != 2 ? L.T("要写航路点和航向") : AheadError(x, x.Args[0]) ?? HeadingError(x with { Args = [x.Args[1]] }));
        Add("JARR ARR STAR JSTAR", "JARR ROBUC3 [跑道]", "加入进场程序；要正飞往该程序上的点。不会自动下降", Lateral, JoinArrival,
            x => x.Args.Count is not (1 or 2) ? L.T("要写程序名") : Arrivals(x).Count == 0 ? L.F($"找不到进场程序 {string.Join(' ', x.Args)}") : null);
        Add("ML3 ML360", "ML3 [圈数]", "向左转 360 度，再继续原来的飞行", Lateral, x => Circle(x, true), CountError);
        Add("MR3 MR360", "MR3 [圈数]", "向右转 360 度，再继续原来的飞行", Lateral, x => Circle(x, false), CountError);

        // —— 高度 / 速度 ——
        Add("CFIX CF", "CFIX CCC 120 250", "过航路点时达到指定高度（和表速）；自动选下降时机，新的高度指令会取消它", Vertical, CrossFix, CrossFixError);
        Add("DVIA", "DVIA [最低高度]", "按程序的过点高度下降；可写 DVIA CFIX 点 高度。程序高度来自导航数据", Vertical, x => Via(x, true), ViaError);
        Add("CVIA", "CVIA [最高高度]", "按程序的过点高度上升", Vertical, x => Via(x, false), ViaError);
        Add("EXP", "EXP [高度]", "加速升降；写了高度则到那里恢复正常", Vertical, x =>
        {
            var ac = x.Aircraft!;
            ac.Expedite = true;
            ac.AssignedVsFpm = null;
            x.Sim.DropTriggers(ac, "vs");
            if (x.Args.Count == 0) return Ok(L.T("加速升降"));
            x.Sim.Units.TryParseAltitude(x.Args[0], out var feet);
            x.Sim.AddTrigger(ac, new Trigger { Label = L.F($"到 {Alt(x.Sim, feet)}"), Text = "NORM", AltitudeFt = feet, Side = Math.Sign(ac.AltitudeFt - feet), Slot = "vs" });
            return Ok(L.F($"加速升降，到 {Alt(x.Sim, feet)} 恢复正常"));
        }, x => x.Args.Count == 0 ? null : AltitudeError(x));
        Add("NORM", "NORM", "恢复正常升降率", Vertical, x =>
        {
            x.Aircraft!.Expedite = false;
            x.Aircraft.AssignedVsFpm = null;
            return Ok(L.T("升降率恢复正常"));
        }, NoArgs);
        Add("RFAS FAS", "RFAS", "减到五边进近速度", Speed, x =>
        {
            var speed = x.Sim.PilotOf(x.Aircraft!).Perf.ApproachIas;
            x.Aircraft!.AssignedIasKt = speed;
            x.Aircraft.AssignedMach = null;
            x.Aircraft.AutoSpeed = false;
            x.Sim.DropTriggers(x.Aircraft, "spd");
            return Ok(L.F($"减到进近速度 {Spd(x.Sim, speed)}"));
        }, NoArgs);

        // —— 进近 ——
        Add("JFAC JLOC JF", "JFAC 36L", "只加入航向道，保持高度；之后用 CAPP 许可进近", Approach, x => ClearApproach(x, true), ApproachError);
        Add("MLS STURN STURNS", "MLS [个数]", "五边上做 S 弯，先向左；要已截获航向道", Approach, x => STurns(x, -1), CountError);
        Add("MRS", "MRS [个数]", "五边上做 S 弯，先向右；要已截获航向道", Approach, x => STurns(x, 1), CountError);
        Add("APT DEST", "APT ZBAA", "更改目的地机场", Approach, x =>
        {
            x.Aircraft!.Plan = x.Aircraft.Plan with { Destination = x.Args[0] };
            return Ok(L.F($"目的地 {x.Args[0]}"));
        }, x => x.Args.Count == 1 && x.Args[0].Length is 3 or 4 ? null : L.T("要写机场代码"));

        // —— 起落航线 ——
        void Entry(string name, string side, bool left, PatternLeg leg) => Add(name, $"{name} 36L", $"加入{side}", Pattern, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            if (x.Sim.LookupRunway(x.Aircraft!, x.Args[0]) is not { } runway) return Fail(L.F($"找不到跑道 {x.Args[0]}"));
            x.Sim.EnterPattern(x.Aircraft!, runway, left, leg);
            return Ok(L.F($"加入{L.T(side)}，跑道 {runway.Id}"));
        }, RunwayError);
        Entry("ELD", "左三边", true, PatternLeg.Downwind);
        Entry("ERD", "右三边", false, PatternLeg.Downwind);
        Entry("ELB", "左四边", true, PatternLeg.Base);
        Entry("ERB", "右四边", false, PatternLeg.Base);
        Entry("ELC", "左二边", true, PatternLeg.Crosswind);
        Entry("ERC", "右二边", false, PatternLeg.Crosswind);
        Entry("EF", "五边", true, PatternLeg.Final);

        void InPattern(string names, string usage, string description, Func<PatternState, CommandContext, string?> change, string done,
            Func<CommandContext, string?>? validate = null) => Add(names, usage, description, Pattern, x =>
        {
            if (x.Sim.PilotOf(x.Aircraft!).Pattern is not { } s) return Fail(L.T("不在起落航线上"));
            return change(s, x) is { } error ? Fail(error) : Ok(done);
        }, validate ?? NoArgs);
        string? Turn(PatternState s, bool allowed, string error) { if (!allowed) return error; s.TurnNow = true; return null; }
        double Along(PatternState s, CommandContext x) => Geo.AlongTrackNm(s.Runway.Threshold, s.Runway.HeadingTrue, x.Aircraft!.Position);

        InPattern("TC", "TC", L.T("一边上立即转二边，要已过跑道中点"),
            (s, x) => Turn(s, s.Leg == PatternLeg.Upwind && Along(s, x) > s.Runway.LengthNm / 2, L.T("不在一边，或还没过跑道中点")), L.T("转二边"));
        InPattern("TD", "TD", L.T("二边上立即转三边"), (s, _) => Turn(s, s.Leg == PatternLeg.Crosswind, L.T("不在二边")), L.T("转三边"));
        InPattern("TB", "TB", L.T("三边上立即转四边，要已过跑道入口"),
            (s, x) => Turn(s, s.Leg == PatternLeg.Downwind && Along(s, x) < 0, L.T("不在三边，或还没过跑道入口")), L.T("转四边"));
        InPattern("EXT", "EXT", L.T("延长当前这一边，直到下 TC / TD / TB"), (s, _) =>
        {
            if (s.Leg is not (PatternLeg.Upwind or PatternLeg.Crosswind or PatternLeg.Downwind)) return L.T("只能延长一边、二边或三边");
            s.Extend = true;
            return null;
        }, L.T("延长当前边"));
        InPattern("MSA", "MSA", L.T("短五边：提前转四边"), (s, _) => { s.Short = true; return null; }, L.T("做短五边"));
        InPattern("MNA", "MNA", L.T("取消短五边"), (s, _) => { s.Short = false; return null; }, L.T("正常五边"));
        InPattern("M270 M2", "M270", L.T("下一个转弯改从反方向转 270 度"), (s, _) => { s.Make270 = true; return null; }, L.T("下一边转 270 度"));
        InPattern("NO270", "NO270", L.T("取消 270 度转弯"), (s, _) => { s.Make270 = false; return null; }, L.T("取消 270 度转弯"));
        InPattern("PS PATTSIZE PSIZE PATTS", "PS 2", L.T("起落航线宽度（海里），0.5 到 20；太小时按飞机转弯能力放宽"),
            (s, x) => { s.SizeNm = Number(x.Args[0]); return null; }, L.T("已改航线宽度"),
            x => x.Args.Count == 1 && Number(x.Args[0]) is >= 0.5 and <= 20 ? null : L.T("宽度要在 0.5 到 20 之间"));
        Add("MLT", "MLT", "起飞后或下一圈飞左航线", Pattern, x => Traffic(x, true), NoArgs);
        Add("MRT", "MRT", "起飞后或下一圈飞右航线", Pattern, x => Traffic(x, false), NoArgs);
        Add("TG", "TG", "触地复飞，之后每圈都这样，直到 FS", Pattern, x => Option(x, LandingOption.TouchAndGo, L.T("连续起落")), NoArgs);
        Add("SG", "SG [秒]", "落地停下再起飞；不写秒数则等 GO", Pattern, x => Option(x, LandingOption.StopAndGo, L.T("停止再起飞")),
            x => x.Args.Count == 0 || x.Args.Count == 1 && Number(x.Args[0]) is >= 0 and <= 3600 ? null : L.T("秒数不对"));
        Add("LA", "LA", "低空通场（离地 200 英尺），之后每圈都这样，直到 FS", Pattern, x => Option(x, LandingOption.LowApproach, L.T("低空通场")), NoArgs);
        Add("FS", "FS", "落地全停", Pattern, x => Option(x, LandingOption.FullStop, L.T("落地全停")), NoArgs);
        Add("GO", "GO", "停在跑道上的飞机开始滑跑", Pattern, x =>
        {
            var p = x.Sim.PilotOf(x.Aircraft!);
            if (p.Pattern is not { StoppedSeconds: > 0 } || x.Aircraft!.Phase != FlightPhase.Rollout) return Fail(L.T("没有停在跑道上"));
            x.Sim.RollAgain(x.Aircraft, p);
            return Ok(L.T("开始滑跑"));
        }, NoArgs);

        // —— 塔台 / 地面 ——
        Add("LUAW POS LU", "LUAW [跑道]", "进跑道等待；地面上也可写 PH", Ground, x =>
        {
            if (NotOnGround(x) is { } e) return Fail(e);
            if (TakeoffArgs(x)?.Runway is not { } runway) return Fail(L.T("找不到跑道"));
            x.Sim.ClearTakeoff(x.Aircraft!, runway, true);
            return Ok(L.F($"进跑道 {runway.Id} 等待"));
        }, x => x.Args.Count > 1 || TakeoffArgs(x)?.Runway is null ? L.T("附近没有这条跑道") : null);
        Add("CTOC", "CTOC", "取消起飞许可，原地停住", Ground, x =>
        {
            var ac = x.Aircraft!;
            if (ac.Phase == FlightPhase.Takeoff ? ac.IasKt > 100 : ac.Phase != FlightPhase.Taxi || x.Sim.PilotOf(ac).DepartureRunway is null)
                return Fail(ac.Phase == FlightPhase.Takeoff ? L.T("速度太大，无法中断起飞") : L.T("没有起飞许可"));
            x.Sim.CancelTakeoff(ac);
            return Ok(L.T("取消起飞，停住"));
        }, NoArgs, delay: false);
        Add("CTOMLT", "CTOMLT [跑道]", "许可起飞并飞左起落航线", Ground, x => ClosedTraffic(x, true), TakeoffError);
        Add("CTOMRT", "CTOMRT [跑道]", "许可起飞并飞右起落航线", Ground, x => ClosedTraffic(x, false), TakeoffError);
        Add("PUSH", "PUSH", "向后直推约 75 米", Ground, x =>
        {
            if (x.Aircraft!.Phase != FlightPhase.Parked) return Fail(L.T("不在停放状态"));
            var p = x.Sim.PilotOf(x.Aircraft);
            p.PushRemainingNm = 0.04;
            p.TaxiHeld = false;
            x.Aircraft.Phase = FlightPhase.Taxi;
            return Ok(L.T("推出"));
        }, x => x.Args.Count == 0 ? null : L.T("没有滑行道数据，只能直接向后推"));
        Add("RWY", "RWY 36L [TAXI] [点…] [HS 跑道]", "滑到跑道外等待，同 TAXI", Ground,
            x => Taxi(x with { Args = RunwayFirst(x) }), x => x.Args.Count == 0 ? L.T("要写跑道号") : TaxiError(x with { Args = RunwayFirst(x) }));
        Add("HS", "HS 36R", "滑行中在指定跑道外等待", Ground, x =>
        {
            if (NotOnGround(x) is { } e) return Fail(e);
            foreach (var id in x.Args) x.Sim.PilotOf(x.Aircraft!).HoldShort.Add(GroundRunway(x, id)!);
            return Ok(L.F($"在跑道 {string.Join(' ', x.Args)} 外等待"));
        }, x => x.Args.Count == 0 ? L.T("要写跑道号") : HoldShortError(x, x.Args));
        Add("CROSS", "CROSS [跑道]", "穿越跑道", Ground, x =>
        {
            var p = x.Sim.PilotOf(x.Aircraft!);
            if ((x.Args.Count > 0 ? GroundRunway(x, x.Args[0]) : p.HoldingShort) is not { } runway) return Fail(L.T("没有在跑道外等待"));
            return Cross(p, runway) is { } error ? Fail(error) : Ok(L.F($"穿越跑道 {runway.Id}"));
        }, x => x.Args.Count > 1 ? L.T("只能写一条跑道") : HoldShortError(x, x.Args));
        Add("GIVEWAY GW PB", "GIVEWAY CCA123", "让另一架滑行的飞机先过，再继续滑行", Ground, x =>
        {
            if (x.Aircraft!.Phase != FlightPhase.Taxi) return Fail(L.T("不在滑行"));
            var other = x.Sim.Find(x.Args[0])!;
            var p = x.Sim.PilotOf(x.Aircraft);
            (p.GiveWayTo, p.GiveWayNm) = (other, double.MaxValue);
            return Ok(L.F($"让 {other.Callsign} 先行"));
        }, x => x.Args.Count != 1 ? L.T("要写一个呼号") : x.Sim.Find(x.Args[0]) is not { } other || other == x.Aircraft ? L.F($"找不到 {x.Args[0]}") : null);
        Add("BREAK", "BREAK", "不再等待让行的飞机", Ground, x => { x.Sim.PilotOf(x.Aircraft!).GiveWayTo = null; return Ok(L.T("继续滑行")); }, NoArgs);
        Add("TAXIALL", "TAXIALL 36L", "全部停放的飞机按同一路线滑行", Global, x =>
        {
            var parked = x.Sim.Aircraft.Where(a => a.Phase == FlightPhase.Parked).ToArray();
            var results = parked.Select(a => (a.Callsign, Result: x.Sim.Execute(a, "TAXI " + x.RawArgs))).ToArray();
            var failed = results.Where(r => !r.Result.Ok).ToArray();
            var text = L.F($"{results.Length - failed.Length} 架开始滑行");
            return failed.Length == 0 ? Ok(text) : Fail($"{text}；{string.Join("；", failed.Select(f => $"{f.Callsign} {f.Result.Message}"))}");
        }, x => x.Args.Count == 0 ? L.T("要写滑行点或跑道") : x.Sim.Aircraft.Any(a => a.Phase == FlightPhase.Parked) ? null : L.T("没有停放的飞机"));

        // —— 应答机 ——
        Add("SQI SQID", "SQI 2101", "换应答机编码并识别", Transponder, x =>
        {
            x.Aircraft!.Squawk = x.Args[0];
            return x.Sim.Commands.Find("ID")!.Execute(x with { Args = [] }) with { Message = L.F($"应答机 {x.Args[0]}，识别") };
        }, SquawkError);
        Add("SQV", "SQV", "应答机 1200（VFR）", Transponder, x => { x.Aircraft!.Squawk = "1200"; return Ok(L.T("应答机 1200")); }, NoArgs);
        Add("SNALL", "SNALL", "全部应答机 C 模式", Global, x => All(x, a => a.Transponder = TransponderMode.ModeC, L.T("全部应答机 C 模式")), NoArgs);
        Add("SSALL", "SSALL", "全部应答机待机", Global, x => All(x, a => a.Transponder = TransponderMode.Standby, L.T("全部应答机待机")), NoArgs);
        Add("RANDSQ", "RANDSQ", "给每架机一个随机编码", Global, x =>
        {
            var used = new HashSet<string>();
            return All(x, a =>
            {
                string code;
                do code = Convert.ToString(x.Sim.Random.Next(Convert.ToInt32("0101", 8), Convert.ToInt32("7477", 8)), 8).PadLeft(4, '0');
                while (code is "1200" or "2000" || code.EndsWith("00") || !used.Add(code));
                a.Squawk = code;
            }, L.T("已随机分配编码"));
        }, NoArgs);

        // —— 条件 ——
        Add("AT", "AT MINNK FH 030", "到航路点、高度或表速时执行一条指令：1000 以上按高度，以下按表速", Later, x =>
        {
            var ac = x.Aircraft!;
            var (location, text) = Nested(x)!.Value;
            if (Condition(x, location, text) is not { } trigger) return Fail(L.F($"{location} 不在前方航路上"));
            x.Sim.AddTrigger(ac, trigger);
            return Ok(L.F($"{trigger.Label}时：{text}"));
        }, x => Nested(x) is not { } n ? L.T("要写条件和指令") : Condition(x, n.Head, n.Text) is null && Point(x, n.Head) is null ? L.F($"{n.Head} 不是前方航路点、高度或表速")
            : x.Sim.CheckNested(x.Aircraft!, n.Text), delay: false);
        Add("WAIT DELAY", "WAIT 120 FH 090", "过指定秒数后执行一条指令", Later, x =>
        {
            var (seconds, text) = Nested(x)!.Value;
            x.Sim.AddTrigger(x.Aircraft!, new Trigger { Label = L.F($"{seconds} 秒后"), Text = text, Due = x.Sim.Time + TimeSpan.FromSeconds(Number(seconds)!.Value) });
            return Ok(L.F($"{seconds} 秒后：{text}"));
        }, x => Nested(x) is not { } n || Number(n.Head) is not (>= 0 and <= 86400) ? L.T("要写秒数和指令") : x.Sim.CheckNested(x.Aircraft!, n.Text), delay: false);
        Add("SHOWAT", "SHOWAT", "列出还没执行的条件指令", Later, x =>
        {
            var p = x.Sim.PilotOf(x.Aircraft!);
            var lines = p.Triggers.Select(t => $"{t.Label}：{t.Text}")
                .Concat(p.Crossings.Select(c => L.F($"过 {c.Leg.Name}：{Alt(x.Sim, c.AltitudeFt)}{(c.IasKt is { } s ? " " + Spd(x.Sim, s) : "")}"))).ToArray();
            return Ok(lines.Length == 0 ? L.T("没有等待中的指令") : string.Join("；", lines));
        }, NoArgs, delay: false);
        Add("DELAT", "DELAT", "清除全部还没执行的指令", Later, x => Ok(L.F($"已清除 {x.Sim.ClearPending(x.Aircraft!)} 条")), NoArgs, delay: false);

        // —— 其他 ——
        Add("FP", "FP B738 220 ZBAA P1 P2 ZSSS", "改飞行计划（IFR）；还没起飞的飞机同时换航路", Other, x => FilePlan(x, "I"), FilePlanError, delay: false);
        Add("VP", "VP C172 5500 ZBAA P1 ZBTJ", "改飞行计划（VFR）", Other, x => FilePlan(x, "V"), FilePlanError, delay: false);
        Add("REMARKS", "REMARKS 文字", "改飞行计划备注", Other, x =>
        {
            x.Aircraft!.Plan = x.Aircraft.Plan with { Remarks = x.RawArgs };
            return Ok(L.F($"备注：{x.RawArgs}"));
        }, x => x.RawArgs.Length > 0 ? null : L.T("没有内容"), delay: false);
        Add("CMN DMN", "CMN 240", "立即变到指定高度", Other, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            var result = ChangeAltitude(x, 0);
            if (result.Ok) (x.Aircraft!.AltitudeFt, x.Aircraft.VerticalSpeedFpm) = (x.Aircraft.AssignedAltitudeFt, 0);
            return result;
        }, AltitudeError, delay: false);
        Add("FHN", "FHN 360", "立即变到指定航向", Other, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            var result = FlyHeading(x, TurnDirection.Shortest);
            (x.Aircraft!.HeadingTrue, x.Aircraft.BankDeg) = (x.Sim.ToTrue(Number(x.Args[0])!.Value), 0);
            return result;
        }, HeadingError, delay: false);
        Add("SLN ISN", "SLN 250", "立即变到指定表速", Other, x =>
        {
            if (NotFlying(x) is { } e) return Fail(e);
            var result = AssignSpeed(x);
            if (result.Ok) x.Aircraft!.IasKt = x.Aircraft.AssignedIasKt!.Value;
            return result;
        }, x => x.Args.Count == 1 && x.Sim.Units.TryParseSpeed(x.Args[0], out _) ? null : L.T("速度不对"), delay: false);
        Add("OPS STATS STAT", "OPS", "起降架次和每分钟平均", Global, x =>
        {
            var minutes = Math.Max(1, x.Sim.Time.TotalMinutes);
            return Ok(L.F($"落地 {x.Sim.Landings} 架（{x.Sim.Landings / minutes:0.00}/分），起飞 {x.Sim.Takeoffs} 架（{x.Sim.Takeoffs / minutes:0.00}/分）"));
        }, NoArgs);
        Add("APPS", "APPS", "列出剧本里可用的进近", Global, x =>
        {
            var names = x.Sim.Scenario.Runways.Select(r => $"{r.Airport} ILS{r.Id}".Trim()).ToArray();
            return Ok(names.Length == 0 ? L.T("剧本里没有 ILS；扇区里的跑道仍可直接写跑道号") : string.Join("；", names));
        }, NoArgs);
    }

    // —— 小工具 ——

    private static string? Side(string text) => text is "L" or "LEFT" ? "L" : text is "R" or "RIGHT" ? "R" : null;
    private static bool IsLeft(string text) => Side(text) == "L";
    private static string? CountError(CommandContext x) => x.Args.Count == 0 || x.Args.Count == 1 && Number(x.Args[0]) is >= 1 and <= 20 ? null : L.T("次数要在 1 到 20 之间");
    private static int Count(CommandContext x) => x.Args.Count == 0 ? 1 : (int)Number(x.Args[0])!.Value;
    private static string? SquawkError(CommandContext x) => x.Args.Count == 1 && SquawkCode().IsMatch(x.Args[0]) ? null : L.T("要写 4 位 0-7 的编码");
    private static string? RunwayError(CommandContext x) =>
        x.Args.Count != 1 ? L.T("要写跑道号") : x.Sim.LookupRunway(x.Aircraft!, x.Args[0]) is null ? L.F($"找不到跑道 {x.Args[0]}") : null;

    private static CommandResult All(CommandContext x, Action<Aircraft> change, string message)
    {
        foreach (var ac in x.Sim.Aircraft) change(ac);
        return Ok(message);
    }

    /// <summary>航路上还没飞到的点。</summary>
    private static RouteLeg? Ahead(CommandContext x, string name) =>
        x.Aircraft!.Route.Skip(x.Aircraft.RouteIndex).FirstOrDefault(l => l.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    /// <summary>预检只看点存不存在：同一批里前面的 DCT 可能还没执行，是否在前方留到执行时判断。</summary>
    private static string? AheadError(CommandContext x, string name) => Point(x, name) is null ? L.F($"找不到航路点 {name}") : null;

    // —— 速度 ——

    private static string? SpeedError(CommandContext x) => x.Args switch
    {
        ["0"] => null,
        [var speed] when x.Sim.Units.TryParseSpeed(speed, out _) => null,
        [var speed, var fix] when x.Sim.Units.TryParseSpeed(speed, out _) => AheadError(x, fix),
        _ => L.T("速度不对")
    };

    private static string? SpeedRange(CommandContext x, double knots)
    {
        var perf = x.Sim.PilotOf(x.Aircraft!).Perf;
        return knots < perf.ApproachIas - 1 ? L.F($"低于 {x.Aircraft!.Type} 最低速度 {Spd(x.Sim, perf.ApproachIas)}")
            : knots > perf.MaxIas + 1 ? L.F($"超过 {x.Aircraft!.Type} 最大速度 {Spd(x.Sim, perf.MaxIas)}") : null;
    }

    private static CommandResult NormalSpeed(CommandContext x)
    {
        x.Aircraft!.AssignedIasKt = x.Aircraft.AssignedMach = null;
        x.Sim.PilotOf(x.Aircraft).CarriedIas = null;
        x.Aircraft.AutoSpeed = false;
        x.Sim.DropTriggers(x.Aircraft, "spd");
        return Ok(L.T("恢复正常速度"));
    }

    private static CommandResult AssignSpeed(CommandContext x)
    {
        if (x.Args[0] == "0") return NormalSpeed(x);
        var ac = x.Aircraft!;
        x.Sim.Units.TryParseSpeed(x.Args[0], out var knots);
        if (SpeedRange(x, knots) is { } error) return Fail(error);
        x.Sim.DropTriggers(ac, "spd");
        ac.AssignedIasKt = knots;
        ac.AssignedMach = null;
        ac.AutoSpeed = false;
        if (x.Args.Count == 1) return Ok(L.F($"速度 {Spd(x.Sim, knots)}"));
        if (Ahead(x, x.Args[1]) is not { } leg) return Fail(L.F($"{x.Args[1]} 不在前方航路上"));
        x.Sim.AddTrigger(ac, new Trigger { Label = L.F($"过 {leg.Name}"), Text = "NS", Leg = leg, Slot = "spd" });
        return Ok(L.F($"速度 {Spd(x.Sim, knots)}，过 {leg.Name} 后恢复正常"));
    }

    // —— 过点限制 ——

    private static string? CrossFixError(CommandContext x) =>
        x.Args.Count is not (2 or 3) ? L.T("要写航路点和高度")
        : AheadError(x, x.Args[0]) ?? (!x.Sim.Units.TryParseAltitude(x.Args[1], out var feet) || feet < x.Sim.Scenario.AirportElevationFt ? L.T("高度不对")
        : x.Args.Count == 2 ? null : x.Sim.Units.TryParseSpeed(x.Args[2], out var knots) ? SpeedRange(x, knots) : L.T("速度不对"));

    private static CommandResult CrossFix(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (ac.Lateral != LateralMode.Route && !(ac is { Lateral: LateralMode.Approach, LocalizerCaptured: false })) return Fail(L.T("没有沿航路飞行"));
        if (Ahead(x, x.Args[0]) is not { } leg) return Fail(L.F($"{x.Args[0]} 不在前方航路上"));
        x.Sim.Units.TryParseAltitude(x.Args[1], out var feet);
        double? speed = x.Args.Count == 3 && x.Sim.Units.TryParseSpeed(x.Args[2], out var knots) ? knots : null;
        var crossings = x.Sim.PilotOf(ac).Crossings;
        crossings.RemoveAll(c => c.Leg == leg);
        crossings.Add(new Crossing(leg, feet, speed));
        return Ok(L.F($"过 {leg.Name} 高度 {Alt(x.Sim, feet)}{(speed is { } s ? L.F($"，速度 {Spd(x.Sim, s)}") : "")}"));
    }

    private static string? ViaError(CommandContext x) => x.Args.Count == 0 ? null
        : x.Args[0] is "CFIX" or "CF" ? CrossFixError(x with { Args = x.Args.Skip(1).ToArray() })
        : x.Args[0] is "SPD" ? L.T("速度请用 CFIX 点 高度 速度") : AltitudeError(x);

    private static CommandResult Via(CommandContext x, bool down)
    {
        var ac = x.Aircraft!;
        if (ac.Lateral != LateralMode.Route) return Fail(L.T("没有沿航路飞行"));
        double? limit = x.Args.Count == 1 && x.Sim.Units.TryParseAltitude(x.Args[0], out var feet) ? feet : null;
        // 上升时“不低于”不拦着机组，只有“不高于”和“正好”要先改平
        var planned = ac.Route.Skip(ac.RouteIndex).Where(l => l.Altitude is { } a && (down || a.Kind != '+'))
            .Select(l => new Crossing(l, down ? Math.Max(l.Altitude!.Value.Feet, limit ?? 0) : Math.Min(l.Altitude!.Value.Feet, limit ?? 60000), null, down) { FromProcedure = true }).ToList();
        if (planned.Count == 0) return Fail(down ? L.T("前方航路没有程序高度，请用 CFIX 逐点指定，或用 AD 自动下高") : L.T("前方航路没有要改平的程序高度，直接用 C 上升"));
        StopAutoAltitude(x);
        x.Sim.PilotOf(ac).Crossings.AddRange(planned);
        if (down) SimEngine.LevelOff(ac); // 原来的指令高度可能比程序低，先改平再由过点高度决定何时下
        else x.Sim.PilotOf(ac).ClimbViaFt = limit;
        var text = L.F($"按程序{(down ? L.T("下降") : L.T("上升"))}：{string.Join("，", planned.Select(c => $"{c.Leg.Name} {x.Sim.Units.FormatAltitude(c.AltitudeFt)}"))}");
        return x.Args.Count > 1 && CrossFix(x with { Args = x.Args.Skip(1).ToArray() }) is var fix ? fix.Ok ? Ok($"{text}；{fix.Message}") : fix : Ok(text);
    }

    // —— 横向 ——

    private static CommandResult Circle(CommandContext x, bool left)
    {
        if (NotFlying(x) is { } error) return Fail(error);
        if (x.Aircraft!.GlideslopeCaptured) return Fail(L.T("已在下滑道上"));
        var p = x.Sim.PilotOf(x.Aircraft);
        p.OrbitLeft = left;
        p.TurnRemaining = 0;
        p.CircleRemaining = 360 * Count(x);
        return Ok(L.F($"{(left ? L.T("左") : L.T("右"))}转 {p.CircleRemaining:0} 度"));
    }

    private static CommandResult STurns(CommandContext x, int sign)
    {
        if (!x.Aircraft!.LocalizerCaptured) return Fail(L.T("还没有建立五边"));
        var p = x.Sim.PilotOf(x.Aircraft);
        (p.STurns, p.STurnSign) = (2 * Count(x), sign);
        return Ok(L.F($"做 {Count(x)} 个 S 弯，先向{(sign < 0 ? L.T("左") : L.T("右"))}"));
    }

    private static List<Procedure> Arrivals(CommandContext x) => x.Sim.Nav.ProceduresAt(x.Aircraft!.Plan.Destination)
        .Where(p => p.Kind == ProcedureKind.Star && SimEngine.SameProcedure(p.Name, x.Args[0])
            && (x.Args.Count == 1 || SimEngine.SameRunway(p.Runway, x.Args[1]))).ToList();

    private static (Procedure? Procedure, int Leg, int Point, string? Error) Arrival(CommandContext x)
    {
        var ac = x.Aircraft!;
        var found = Arrivals(x);
        if (found.Count == 0) return (null, 0, 0, L.F($"找不到进场程序 {string.Join(' ', x.Args)}"));
        var runway = (ac.AssignedRunway ?? x.Sim.PilotOf(ac).RouteRunway)?.Id;
        foreach (var p in found.OrderByDescending(p => p.Airport == ac.Plan.Destination).ThenByDescending(p => runway is not null && SimEngine.SameRunway(p.Runway, runway)))
            for (var leg = ac.RouteIndex; leg < ac.Route.Count; leg++)
                for (var point = 0; point < p.Points.Count; point++)
                    if (p.Points[point].Equals(ac.Route[leg].Name, StringComparison.OrdinalIgnoreCase)) return (p, leg, point, null);
        return (null, 0, 0, L.F($"前方航路不经过 {x.Args[0]}，请先 DCT 到程序上的点"));
    }

    private static CommandResult JoinArrival(CommandContext x)
    {
        if (Arrival(x) is not ({ } procedure, var leg, var point, null)) return Fail(Arrival(x).Error!);
        x.Sim.ReplaceAfter(x.Aircraft!, leg, procedure, point + 1);
        return Ok(L.F($"加入 {procedure.Name}{(procedure.Runway.Length > 0 ? L.F($"（跑道 {procedure.Runway}）") : "")}：{string.Join(' ', x.Aircraft!.Route.Skip(x.Aircraft.RouteIndex).Select(l => l.Name))}"));
    }

    // —— 起落航线 ——

    private static CommandResult Traffic(CommandContext x, bool left)
    {
        var ac = x.Aircraft!;
        var p = x.Sim.PilotOf(ac);
        var side = left ? L.T("左") : L.T("右");
        if (p.Pattern is { } s)
        {
            s.NextLeft = left;
            if (ac.OnGround || s.Leg is PatternLeg.Upwind) s.Left = left;
            return Ok(L.F($"{(s.Left == left ? "" : L.T("下一圈"))}飞{side}航线"));
        }
        if ((ac.Phase is FlightPhase.Takeoff or FlightPhase.Taxi ? p.DepartureRunway : null) is not { } runway) return Fail(L.T("要在起飞过程中或起落航线上"));
        p.Pattern = new PatternState { Runway = runway, Left = left, NextLeft = left };
        return Ok(L.F($"起飞后飞{side}航线"));
    }

    private static CommandResult Option(CommandContext x, LandingOption option, string message)
    {
        if (x.Aircraft!.Phase == FlightPhase.Rollout) return Fail(L.T("已经落地"));
        if (x.Sim.PatternOf(x.Aircraft) is not { } s)
            return option == LandingOption.FullStop ? Ok(message) : Fail(L.T("要先加入起落航线或许可进近"));
        s.Option = option;
        s.StopSeconds = x.Args.Count > 0 ? Number(x.Args[0]) : null;
        return Ok(message);
    }

    private static CommandResult ClosedTraffic(CommandContext x, bool left)
    {
        var result = Takeoff(x);
        if (!result.Ok) return result;
        var p = x.Sim.PilotOf(x.Aircraft!);
        p.Pattern = new PatternState { Runway = p.DepartureRunway!, Left = left, NextLeft = left };
        return Ok(L.F($"{result.Message}，飞{(left ? L.T("左") : L.T("右"))}航线"));
    }

    // —— 地面 ——

    private static List<string> RunwayFirst(CommandContext x)
    {
        // RWY 27 TAXI K C HS 33L → K C 27 HS 33L
        var rest = x.Args.Skip(1).Where(a => a != "TAXI").ToList();
        var hold = rest.IndexOf("HS");
        rest.Insert(hold < 0 ? rest.Count : hold, x.Args[0]);
        return rest;
    }

    private static (List<string> Points, List<string> HoldShort) TaxiArgs(CommandContext x)
    {
        var points = x.Args.TakeWhile(a => a != "HS").Select(a => a.TrimStart('@')).ToList();
        return (points, x.Args.Skip(points.Count).Where(a => a != "HS").ToList());
    }

    private static string? HoldShortError(CommandContext x, IEnumerable<string> names) =>
        names.FirstOrDefault(n => !RunwayId().IsMatch(n) || GroundRunway(x, n) is null) is { } bad ? L.F($"{bad} 不是附近的跑道（没有滑行道数据）") : null;

    private static string? TaxiError(CommandContext x)
    {
        var (points, hold) = TaxiArgs(x);
        if (points.Count == 0) return L.T("要写滑行点");
        return points.FirstOrDefault(a => GroundPoint(x, a) is null) is { } bad ? L.F($"找不到 {bad}（没有滑行道数据，只能写扇区里的点或跑道号）") : HoldShortError(x, hold);
    }

    private static CommandResult Taxi(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (NotOnGround(x) is { } e) return Fail(e);
        var (points, hold) = TaxiArgs(x);
        var p = x.Sim.PilotOf(ac);
        p.TaxiPath.Clear();
        p.TaxiPath.AddRange(points.Select(a => GroundPoint(x, a)!.Value));
        p.HoldShort.Clear();
        p.HoldShort.AddRange(hold.Select(h => GroundRunway(x, h)!));
        p.TaxiRunway = RunwayId().IsMatch(points[^1]) ? GroundRunway(x, points[^1]) : null;
        if (p.TaxiRunway is { } runway) p.HoldShort.Add(runway); // 没有许可不进跑道
        p.TaxiHeld = p.LineUp = false;
        p.HoldingShort = p.DepartureRunway = null;
        p.PushRemainingNm = 0;
        ac.Phase = FlightPhase.Taxi;
        return Ok(L.F($"滑行：{string.Join(' ', points)}{(hold.Count > 0 ? L.F($"，在跑道 {string.Join(' ', hold)} 外等待") : "")}"));
    }

    private static string? Cross(Pilot p, Runway runway)
    {
        if (p.TaxiRunway is { } last && p.TaxiPath.Count <= 1 && SimEngine.SameStrip(last, runway)) return L.T("这是起飞跑道，请用 LUAW 或 CTO");
        SimEngine.AllowCrossing(p, runway);
        p.TaxiHeld = false;
        return null;
    }

    private static CommandResult Resume(CommandContext x)
    {
        if (x.Aircraft!.Phase != FlightPhase.Taxi) return Fail(L.T("不在滑行"));
        var p = x.Sim.PilotOf(x.Aircraft);
        if (p.HoldingShort is { } runway && Cross(p, runway) is { } error) return Fail(error);
        p.TaxiHeld = false;
        p.GiveWayTo = null;
        return Ok(L.T("继续滑行"));
    }

    // —— 条件 ——

    private static (string Head, string Text)? Nested(CommandContext x)
    {
        var parts = x.RawArgs.Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 2 ? (parts[0].ToUpperInvariant(), parts[1].Trim()) : null;
    }

    private static Trigger? Condition(CommandContext x, string location, string text)
    {
        var ac = x.Aircraft!;
        if (Ahead(x, location) is { } leg) return new Trigger { Label = L.F($"过 {leg.Name}"), Text = text, Leg = leg };
        // 裸数字：1000 以上是高度，以下是速度；带单位或 FL 的按单位
        var plain = Number(location);
        if (plain is null or >= 1000 && x.Sim.Units.TryParseAltitude(location, out var feet))
            return new Trigger { Label = L.F($"到 {Alt(x.Sim, feet)}"), Text = text, AltitudeFt = feet, Side = Math.Sign(ac.AltitudeFt - feet) };
        if (plain is null or < 1000 && x.Sim.Units.TryParseSpeed(location, out var knots))
            return new Trigger { Label = L.F($"到 {Spd(x.Sim, knots)}"), Text = text, IasKt = knots, Side = Math.Sign(ac.IasKt - knots) };
        return null;
    }

    // —— 飞行计划 ——

    private static string? FilePlanError(CommandContext x) =>
        x.Args.Count < 4 ? L.T("要写机型、高度、起飞机场…目的地机场")
        : Number(x.Args[1]) is null && !x.Args[1].StartsWith("FL") || !x.Sim.Units.TryParseAltitude(x.Args[1], out _) ? L.T("高度不对") : null;

    private static CommandResult FilePlan(CommandContext x, string rules)
    {
        var ac = x.Aircraft!;
        x.Sim.Units.TryParseAltitude(x.Args[1], out var feet);
        var route = string.Join(' ', x.Args.Skip(3).SkipLast(1));
        ac.Plan = ac.Plan with
        {
            Rules = rules, AircraftType = x.Args[0], CruiseAltitude = Math.Round(feet).ToString("0"),
            Departure = x.Args[2], Destination = x.Args[^1], Route = route
        };
        if (Performance.CleanType(x.Args[0]) is { Length: > 0 } type)
        {
            ac.Type = type;
            x.Sim.PilotOf(ac).Perf = Performance.For(type, x.Sim.Scenario.Performance);
        }
        if (ac.Phase is FlightPhase.Airborne or FlightPhase.Approach or FlightPhase.Takeoff or FlightPhase.Rollout) return Ok(L.T("已改飞行计划"));
        x.Sim.ReplaceRoute(ac, route);
        return Ok(L.F($"已改飞行计划，航路 {string.Join(' ', ac.Route.Select(l => l.Name))}"));
    }

    // —— ATCTrainer 写法的 ADD ——

    private static bool IsClassicAdd(IReadOnlyList<string> args) =>
        args.Count >= 4 && args[0] is "V" or "I" && args[1] is "S" or "S+" or "M" or "L" or "H" && args[2] is "P" or "T" or "J" or "H";

    private static readonly string[] Airlines = ["CCA", "CES", "CSN", "CHH", "CSC", "CXA", "CDG", "CQH"];

    private static (ScenarioAircraft? Aircraft, string? Error) ClassicAircraft(CommandContext x)
    {
        var sim = x.Sim;
        if (x.Args[2] == "H") return (null, L.T("没有直升机模型"));
        var airline = x.Args.Skip(3).FirstOrDefault(a => a.StartsWith('*'))?[1..];
        if (airline is not null && !AirlineCode().IsMatch(airline)) return (null, L.T("航空公司要写三字代码，如 *CCA"));
        var rest = x.Args.Skip(4).Where(a => !a.StartsWith('*')).ToList();
        var vfr = x.Args[0] == "V";
        string[] types = (x.Args[2], x.Args[1]) switch
        {
            ("P", _) => ["C172", "P28A", "SR22"],
            ("T", "S") => ["C208", "PC12"],
            ("T", _) => ["AT76", "DH8D"],
            (_, "H") => ["B77W", "A333", "B789", "A359"],
            _ => ["A320", "B738", "A321", "A319"]
        };

        var home = sim.Scenario.Runways.FirstOrDefault() ?? sim.Nav.Runways.MinBy(r => Geo.DistanceNm(r.Threshold, sim.Nav.Center ?? r.Threshold));
        if (home is null) return (null, L.T("剧本和扇区里都没有跑道"));
        var place = x.Args[3];
        LatLon position;
        double altitude, heading, speed = 0;
        var route = "";
        if (place.StartsWith('-') && Number(place[1..]) is >= 0 and <= 360 and var bearing)
        {
            if (rest.Count < 2 || Number(rest[0]) is not (> 0 and <= 500) || !sim.Units.TryParseAltitude(rest[1], out altitude)) return (null, L.T("要写 -方位 距离 高度"));
            position = Geo.Destination(home.Threshold, sim.ToTrue(bearing), Number(rest[0])!.Value);
            heading = Geo.BearingTrue(position, home.Threshold);
            rest.RemoveRange(0, 2);
        }
        else if (RunwayId().IsMatch(place))
        {
            if ((sim.Scenario.Runways.FirstOrDefault(r => SimEngine.SameRunway(r.Id, place)) ?? sim.Nav.FindRunway(null, place, home.Threshold)) is not { } runway)
                return (null, L.F($"找不到跑道 {place}"));
            heading = runway.HeadingTrue;
            position = runway.Threshold;
            altitude = sim.Scenario.AirportElevationFt;
            if (rest.Count > 0 && Number(rest[0]) is { } distance)
            {
                if (distance is < 2 or > 40) return (null, L.T("五边距离要在 2 到 40 海里之间"));
                position = Geo.Destination(position, heading + 180, distance);
                altitude += distance * 300; // 略低于 3 度下滑道
                route = "ILS" + runway.Id;
                rest.RemoveAt(0);
            }
        }
        else return (null, place.StartsWith('@') ? L.T("没有停机位数据，请写跑道号或 -方位 距离 高度") : L.T("位置要写跑道号，或 -方位 距离 高度"));
        if (rest.Count > 1) return (null, L.F($"多出来的参数：{string.Join(' ', rest.Skip(1))}"));

        var type = rest.Count > 0 ? rest[0] : types[sim.Random.Next(types.Length)];
        string callsign;
        do callsign = vfr && airline is null ? $"B{sim.Random.Next(1000, 9999)}"
            : $"{airline ?? Airlines[sim.Random.Next(Airlines.Length)]}{sim.Random.Next(1000, 9999)}";
        while (sim.Aircraft.Any(a => a.Callsign == callsign));
        var departing = route.Length == 0 && RunwayId().IsMatch(place);
        return (new ScenarioAircraft
        {
            Callsign = callsign, Type = type, Position = position, AltitudeFt = altitude, HeadingTrue = heading, SpeedKt = speed, Route = route,
            Squawk = vfr ? "1200" : "2000",
            Plan = new FlightPlan { Rules = vfr ? "V" : "I", AircraftType = type, Departure = departing ? home.Airport : "", Destination = departing ? "" : home.Airport }
        }, null);
    }

    [GeneratedRegex("^[A-Z]{3}$")] private static partial Regex AirlineCode();
}
