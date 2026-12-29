using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Commands;

/// <summary>自动化指令：机组自己下高、减速、进近，教员不用逐条盯着发。</summary>
public static partial class BuiltInCommands
{
    private const string Automatic = "自动";

    private delegate void Adder(string names, string usage, string description, string category, Func<CommandContext, CommandResult> run,
        Func<CommandContext, string?> validate, bool delay = true);

    private static void RegisterAuto(Adder add)
    {
        add("AD", "AD [最低高度]", "自动下高：机组按到跑道的距离自己选下降点，遵守程序过点高度；缺省下到机场标高 + 3000 英尺。AD OFF 关闭；下新的高度指令也会关闭", Automatic,
            AutoDescent, x => IsOff(x) || x.Args.Count == 0 ? null : AltitudeError(x));
        add("AS", "AS", "自动减速：40 海里内按到跑道的距离减速。AS OFF 关闭；下速度指令也会关闭", Automatic, x =>
        {
            var ac = x.Aircraft!;
            if (IsOff(x)) { ac.AutoSpeed = false; return Ok(L.T("自动减速已关闭")); }
            if (ac.OnGround) return Fail(L.T("不在空中"));
            ac.AssignedIasKt = ac.AssignedMach = null;
            x.Sim.DropTriggers(ac, "spd");
            ac.AutoSpeed = true;
            return Ok(L.T("自动减速"));
        }, OffOnly);
        add("AAP", "AAP [跑道]", "自动进近：飞完航路后自己截获 ILS；雷达引导中则立即许可进近。取消用 XAPP", Automatic, AutoApproach, ApproachError);
        add("AUTO", "AUTO", "全自动：自动下高、自动减速，有跑道时自动进近。AUTO OFF 关闭", Automatic, x => Auto(x.Sim, x.Aircraft!, IsOff(x)), OffOnly);
        add("AUTOALL", "AUTOALL", "所有进场航空器全自动。AUTOALL OFF 关闭", Global, x =>
        {
            var off = IsOff(x);
            var targets = x.Sim.Aircraft.Where(a => !a.OnGround && (off ? a.AutoSpeed || a.AutoDescendFt is not null : IsArrival(x.Sim, a))).ToList();
            if (targets.Count == 0) return Fail(off ? L.T("没有打开自动的航空器") : L.T("没有进场的航空器"));
            var done = targets.Count(a => Auto(x.Sim, a, off).Ok);
            return Ok(L.F($"{done} 架{(off ? L.T("关闭自动") : L.T("已全自动"))}"));
        }, OffOnly);
    }

    private static bool IsOff(CommandContext x) => x.Args is ["OFF"];
    private static string? OffOnly(CommandContext x) => x.Args.Count == 0 || IsOff(x) ? null : L.T("只能不写或写 OFF");

    /// <summary>目的地是剧本机场；剧本没有跑道时看航路末尾有没有 ILS。</summary>
    private static bool IsArrival(SimEngine sim, Aircraft ac) => ac.Lateral != LateralMode.Pattern
        && (sim.PilotOf(ac).RouteRunwayId is not null || sim.Scenario.Runways.Any(r => r.Airport.Length > 0 && r.Airport == ac.Plan.Destination));

    /// <summary>新的高度指令接管：清掉过点限制和自动下高。</summary>
    private static void StopAutoAltitude(CommandContext x)
    {
        var pilot = x.Sim.PilotOf(x.Aircraft!);
        pilot.Crossings.Clear();
        pilot.ClimbViaFt = null;
        x.Aircraft!.AutoDescendFt = null;
    }

    private static CommandResult AutoDescent(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (IsOff(x)) return StopDescent(ac);
        if (ac.OnGround) return Fail(L.T("不在空中"));
        if (ac.GlideslopeCaptured) return Fail(L.T("已在下滑道上"));
        if (ac.Lateral == LateralMode.Pattern) return Fail(L.T("在起落航线上"));
        var floor = x.Sim.AutoFloorFt;
        if (x.Args.Count == 1) x.Sim.Units.TryParseAltitude(x.Args[0], out floor);
        if (floor < x.Sim.Scenario.AirportElevationFt) return Fail(L.T("低于机场标高"));
        if (x.Sim.RemainingNm(ac, x.Sim.PilotOf(ac)) is not { } distance) return Fail(L.T("不知道落地跑道或目的地，请先指定进近跑道"));
        x.Sim.StartAutoDescent(ac, floor);
        return Ok(L.F($"自动下高到 {Alt(x.Sim, floor)}，还有 {distance:0} 海里"));
    }

    /// <summary>关闭后保持当前高度，不继续往下降。</summary>
    private static CommandResult StopDescent(Aircraft ac)
    {
        if (ac.AutoDescendFt is null) return Ok(L.T("自动下高没有打开"));
        ac.AutoDescendFt = null;
        SimEngine.LevelOff(ac);
        return Ok(L.T("自动下高已关闭，保持高度"));
    }

    private static CommandResult AutoApproach(CommandContext x)
    {
        var ac = x.Aircraft!;
        if (ac.OnGround) return Fail(L.T("不在空中"));
        if (ac.Lateral != LateralMode.Route || ac.RouteIndex >= ac.Route.Count) return ClearApproach(x, false);
        if (ApproachRunway(x) is not { } runway) return Fail(L.F($"找不到跑道 {string.Join(' ', x.Args)}"));
        var pilot = x.Sim.PilotOf(ac);
        (pilot.RouteRunway, pilot.RouteRunwayId, ac.AssignedRunway) = (runway, runway.Id, runway);
        return Ok(L.F($"飞完航路后自动进近 ILS{runway.Id}"));
    }

    private static CommandResult Auto(SimEngine sim, Aircraft ac, bool off)
    {
        string[] args = off ? ["OFF"] : [];
        var x = new CommandContext(sim, ac, args, off ? "OFF" : "");
        if (off)
        {
            ac.AutoSpeed = false;
            return StopDescent(ac) is var r && r.Ok ? Ok(L.T("自动已关闭")) : r;
        }
        var descent = AutoDescent(x);
        if (!descent.Ok) return descent;
        ac.AssignedIasKt = ac.AssignedMach = null;
        sim.DropTriggers(ac, "spd");
        ac.AutoSpeed = true;
        // 等待、盘旋和雷达引导中不擅自许可进近
        var approach = ac.Lateral == LateralMode.Route && ApproachRunway(x) is not null ? AutoApproach(x) : null;
        return Ok(L.F($"{descent.Message}；自动减速{(approach is { Ok: true } ? "；" + approach.Message : "")}"));
    }
}
