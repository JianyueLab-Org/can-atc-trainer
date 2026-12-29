using AtcTrainer.Core.Commands;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Units;
namespace AtcTrainer.Core.Sim;

/// <summary>等条件满足才执行的指令（AT、WAIT、DEPART）。Leg、AltitudeFt、IasKt、Due 只填一个。</summary>
internal sealed class Trigger
{
    public required string Label { get; init; }
    public required string Text { get; init; }
    public RouteLeg? Leg { get; init; }
    public double? AltitudeFt { get; init; }
    public double? IasKt { get; init; }
    public TimeSpan? Due { get; init; }
    /// <summary>设下时在目标值的哪一侧，用来判断“穿过”。</summary>
    public int Side { get; init; }
    /// <summary>别的指令顺带设下的，下新的同类指令时作废。</summary>
    public string Slot { get; init; } = "";
    /// <summary>下达时的单位制：之后切换显示单位，不能改变指令里数字的意思。</summary>
    public IUnitSystem? Units { get; set; }
}

/// <summary>过点限制（CFIX）。</summary>
/// <param name="DescendOnly">按程序下降时：已经低于这个高度就不管，不往上爬。</param>
internal sealed record Crossing(RouteLeg Leg, double AltitudeFt, double? IasKt, bool DescendOnly = false)
{
    /// <summary>来自 DVIA / CVIA，不是教员逐点指定的。</summary>
    public bool FromProcedure { get; init; }
}

public sealed partial class SimEngine
{
    internal void AddTrigger(Aircraft ac, Trigger trigger)
    {
        var p = _pilots[ac];
        if (trigger.Slot.Length > 0) p.Triggers.RemoveAll(t => t.Slot == trigger.Slot);
        trigger.Units ??= Units;
        p.Triggers.Add(trigger);
        CountPending(ac, p);
    }

    internal void DropTriggers(Aircraft ac, string slot)
    {
        var p = _pilots[ac];
        p.Triggers.RemoveAll(t => t.Slot == slot);
        CountPending(ac, p);
    }

    /// <summary>清掉排队中和等条件的全部指令，返回条数。</summary>
    internal int ClearPending(Aircraft ac)
    {
        var p = _pilots[ac];
        var count = p.Queue.Count + p.Triggers.Count + p.Crossings.Count;
        p.Queue.Clear();
        p.Triggers.Clear();
        p.Crossings.Clear();
        CountPending(ac, p);
        return count;
    }

    private static void CountPending(Aircraft ac, Pilot p) => ac.PendingCommands = p.Queue.Count + p.Triggers.Count;

    /// <summary>检查嵌在 AT / WAIT 里的指令，返回错误文字或 null。</summary>
    internal string? CheckNested(Aircraft ac, string text)
    {
        if (Parse(text, ac) is not { } item) return Unknown(text);
        if (item.Command.Global) return L.F($"{item.Command.Names[0]} 不是对单架机的指令");
        return item.Command.Validate?.Invoke(Context(ac, item));
    }

    private void RunTriggers(Aircraft ac, Pilot p)
    {
        if (p.Triggers.Count > 0)
        {
            foreach (var t in p.Triggers.Where(t => Ready(ac, p, t)).ToArray())
            {
                p.Triggers.Remove(t);
                CountPending(ac, p);
                var error = InUnits(t.Units, () => RunTrigger(ac, t));
                if (!_pilots.ContainsKey(ac)) return;
                if (error is not null) Say(ac, L.F($"无法执行 {t.Text}：{error}"));
            }
        }
        p.Passed.Clear();
    }

    private string? RunTrigger(Aircraft ac, Trigger t)
    {
        if (CheckNested(ac, t.Text) is { } error) return error;
        var item = Parse(t.Text, ac)!;
        DropQueued(ac, BuiltInCommands.Slot(item.Command), ++_batch);
        var result = item.Command.Execute(Context(ac, item));
        return result.Ok ? null : result.Message;
    }

    private T InUnits<T>(IUnitSystem? units, Func<T> run)
    {
        var current = Units;
        Units = units ?? current;
        try { return run(); }
        finally { Units = current; }
    }

    private bool Ready(Aircraft ac, Pilot p, Trigger t)
    {
        if (t.Due is { } due) return Time >= due;
        if (t.Leg is { } leg) return p.Passed.Contains(leg);
        return t.AltitudeFt is { } feet ? Crossed(ac.AltitudeFt - feet, 20, t.Side) : Crossed(ac.IasKt - t.IasKt!.Value, 1, t.Side);
    }

    private static bool Crossed(double difference, double tolerance, int side) =>
        Math.Abs(difference) <= tolerance || Math.Sign(difference) != side;

    /// <summary>为过点高度 / 速度选下降时机和升降率。</summary>
    private void MeetCrossing(Aircraft ac, Pilot p)
    {
        if (p.Crossings.Count == 0) { p.ClimbViaFt = null; return; }
        if (ac.LocalizerCaptured || ac.Lateral is not (LateralMode.Route or LateralMode.Approach)) { p.Crossings.Clear(); return; }
        var c = p.Crossings.MinBy(c => ac.Route.IndexOf(c.Leg))!;
        var index = ac.Route.IndexOf(c.Leg);
        if (index < ac.RouteIndex)
        {
            p.Crossings.Remove(c);
            if (p.Crossings.Count == 0 && p.ClimbViaFt is { } top)
            {
                p.ClimbViaFt = null;
                ac.AssignedAltitudeFt = Math.Max(ac.AssignedAltitudeFt, top);
            }
            if (Geo.DistanceNm(ac.Position, c.Leg.Position) < 5 && (c.DescendOnly ? ac.AltitudeFt - c.AltitudeFt : Math.Abs(ac.AltitudeFt - c.AltitudeFt)) > 300)
                Say(ac, L.F($"过 {c.Leg.Name} 时没能达到 {Units.FormatAltitude(c.AltitudeFt)} {Units.AltitudeUnit}"));
            return;
        }
        var distance = Geo.DistanceNm(ac.Position, ac.Route[ac.RouteIndex].Position);
        for (var i = ac.RouteIndex; i < index; i++) distance += Geo.DistanceNm(ac.Route[i].Position, ac.Route[i + 1].Position);
        // 提前转弯时还没到点就算过了，按转弯提前量留余量
        var margin = 1.0;
        if (index + 1 < ac.Route.Count)
        {
            var from = index > ac.RouteIndex ? ac.Route[index - 1].Position : ac.Position;
            var rate = Math.Min(3, 1091 * Math.Tan(MaxBank * Rad) / Math.Max(60, ac.GroundSpeedKt));
            margin += TurnLeadNm(TurnRadius(ac.GroundSpeedKt, rate), from, c.Leg.Position, ac.Route[index + 1].Position);
        }
        distance = Math.Max(0.3, distance - margin);

        var delta = c.AltitudeFt - ac.AltitudeFt;
        if (delta >= 0)
        {
            if (!c.DescendOnly) ac.AssignedAltitudeFt = c.AltitudeFt;
        }
        else
        {
            var needed = -delta / (distance / Math.Max(60, ac.GroundSpeedKt) * 60);
            var normal = p.Perf.Fpm(false, ac.AltitudeFt);
            if (ac.AssignedAltitudeFt == c.AltitudeFt || needed >= Math.Min(normal, NormalDescent(ac)) * 0.85)
            {
                ac.AssignedAltitudeFt = c.AltitudeFt;
                if (delta < -50 && !ac.Expedite) ac.AssignedVsFpm = Math.Clamp(needed * 1.08, 300, normal * 1.4);
            }
        }
        if (c.IasKt is { } ias && Math.Abs(ac.IasKt - ias) / 0.6 / 3600 * ac.GroundSpeedKt + 2 >= distance)
        {
            // 自动减速开着时只当作上限，过点后接着自动减
            if (ac.AutoSpeed) p.CarriedIas = Math.Min(p.CarriedIas ?? ias, ias);
            else (ac.AssignedIasKt, ac.AssignedMach) = (ias, null);
        }
    }
}
