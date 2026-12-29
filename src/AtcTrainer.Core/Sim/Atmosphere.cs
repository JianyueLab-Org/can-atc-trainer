namespace AtcTrainer.Core.Sim;

/// <summary>国际标准大气下的表速 / 真速 / 马赫换算（IAS 视同 CAS）。</summary>
public static class Atmosphere
{
    private const double A0 = 661.479; // 海平面音速，节

    private static double Theta(double feet) => feet < 36089 ? 1 - 6.8756e-6 * feet : 0.75187;
    /// <summary>高度可以随便填，超过 100000 英尺按 100000 算，免得气压趋近 0 时算出无穷大。</summary>
    private static double Delta(double feet) => feet < 36089
        ? Math.Pow(1 - 6.8756e-6 * feet, 5.2559)
        : 0.22336 * Math.Exp((36089 - Math.Min(feet, 100000)) / 20806);

    public static double IasToMach(double ias, double feet)
    {
        var qc = Math.Pow(1 + 0.2 * Math.Pow(ias / A0, 2), 3.5) - 1;
        return Math.Sqrt(5 * (Math.Pow(qc / Delta(feet) + 1, 1 / 3.5) - 1));
    }

    public static double MachToIas(double mach, double feet)
    {
        var qc = Delta(feet) * (Math.Pow(1 + 0.2 * mach * mach, 3.5) - 1);
        return A0 * Math.Sqrt(5 * (Math.Pow(qc + 1, 1 / 3.5) - 1));
    }

    public static double MachToTas(double mach, double feet) => mach * A0 * Math.Sqrt(Theta(feet));
    public static double IasToTas(double ias, double feet) => MachToTas(IasToMach(ias, feet), feet);
    public static double TasToIas(double tas, double feet) => MachToIas(tas / (A0 * Math.Sqrt(Theta(feet))), feet);
}
