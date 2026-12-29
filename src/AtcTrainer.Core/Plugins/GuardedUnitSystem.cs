using AtcTrainer.Core.Units;

namespace AtcTrainer.Core.Plugins;

/// <summary>
/// 包住插件的单位制：界面每帧都要格式化，插件抛异常不能带垮程序。出错时显示 “---”、拒绝输入，
/// 不改用英尺，免得数值和单位标签对不上。
/// </summary>
internal sealed class GuardedUnitSystem(IUnitSystem inner, Action<string> report) : IUnitSystem
{
    private bool _reported;

    // 名称在注册时就取出，取不出来按注册失败处理
    public string Id { get; } = inner.Id;
    public string Name { get; } = inner.Name;
    public string AltitudeUnit { get; } = inner.AltitudeUnit;
    public string SpeedUnit { get; } = inner.SpeedUnit;

    public string FormatAltitude(double feet) => Try(() => inner.FormatAltitude(feet), "---");
    public string FormatSpeed(double knots) => Try(() => inner.FormatSpeed(knots), "---");
    public string FormatAltitudeTag(double feet) => Try(() => inner.FormatAltitudeTag(feet), "---");
    public string FormatSpeedTag(double knots) => Try(() => inner.FormatSpeedTag(knots), "---");
    public double StepAltitude(double feet, int steps) => Try(() => inner.StepAltitude(feet, steps), feet);
    public double StepSpeed(double knots, int steps) => Try(() => inner.StepSpeed(knots, steps), knots);

    public bool TryParseAltitude(string text, out double feet)
    {
        (var ok, feet) = Try(() => (inner.TryParseAltitude(text, out var v), v), (false, 0d));
        return ok;
    }

    public bool TryParseSpeed(string text, out double knots)
    {
        (var ok, knots) = Try(() => (inner.TryParseSpeed(text, out var v), v), (false, 0d));
        return ok;
    }

    private T Try<T>(Func<T> run, T fallback)
    {
        try { return run(); }
        catch (Exception e)
        {
            if (!_reported) { _reported = true; report(L.F($"单位制 {Name} 出错：{e.Message}")); }
            return fallback;
        }
    }
}
