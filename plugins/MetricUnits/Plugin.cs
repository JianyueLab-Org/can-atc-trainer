using AtcTrainer.Core.Plugins;
using AtcTrainer.Core.Units;

namespace MetricUnits;

/// <summary>公制单位插件：加上主程序自带的“英尺 / 节”，高度和速度单位可以各自切换。</summary>
public sealed class Plugin : IAtcPlugin
{
    public void Initialize(IPluginHost host)
    {
        var metric = new MetresKmh();
        host.AddUnitSystem(metric);
        host.AddUnitSystem(new MixedUnits("m-kt", "米 / 节", metric, FeetKnots.Instance));
        host.AddUnitSystem(new MixedUnits("ft-kmh", "英尺 / 公里每小时", FeetKnots.Instance, metric));
    }

    public void Dispose() { }
}
