using System.Globalization;
using System.Text;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Scenarios;

internal static class EuroScopeScenarioWriter
{
    public static string Write(Scenario scenario)
    {
        var b = new StringBuilder();
        void Line(FormattableString text) => b.Append(text.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        void Raw(string text) => b.Append(text.ReplaceLineEndings(" ")).Append("\r\n");

        Raw("PSEUDOPILOT:ALL");
        Raw("");
        foreach (var line in scenario.HeaderExtraLines) Raw(line);
        Line($"AIRPORT_ALT:{scenario.AirportElevationFt:0.0##}");
        Raw("");
        foreach (var r in scenario.Runways)
            Line($"ILS{Clean(r.Id)}:{r.Threshold.Lat:F7}:{r.Threshold.Lon:F7}:{r.End.Lat:F7}:{r.End.Lon:F7}");
        if (scenario.Runways.Count > 0) Raw("");
        foreach (var c in scenario.Controllers)
        {
            Raw("PSEUDOPILOT:ALL");
            Line($"CONTROLLER:{Clean(c.Callsign)}:{Clean(c.Frequency)}");
        }
        if (scenario.Controllers.Count > 0) Raw("");
        foreach (var table in scenario.Performance)
        {
            Line($"PERFAC:{Clean(table.Type)}");
            foreach (var r in table.Rows)
                Line($"PERFLINE:{r.FlightLevel:000}:{r.ClimbIas:000}:{r.CruiseIas:000}:{r.DescentIas:000}:{r.ClimbMach * 100:000}:{r.CruiseMach * 100:000}:{r.DescentMach * 100:000}:{r.ClimbFpm:0000}:{r.DescentFpm:0000}");
            Raw("");
        }

        foreach (var a in scenario.Aircraft)
        {
            var callsign = Clean(a.Callsign);
            // 指定给某个假飞行员的机，PSEUDOPILOT 行必须在最前面
            Raw(a.ExtraLines.FirstOrDefault(IsPseudoPilot) ?? "PSEUDOPILOT:ALL");
            var mode = a.Transponder switch { TransponderMode.Standby => 'S', TransponderMode.Ident => 'Y', _ => 'N' };
            var pbh = ((uint)Math.Round(Geo.Normalize360(a.HeadingTrue) * 1024 / 360) & 0x3FF) << 2;
            Line($"@{mode}:{callsign}:{Clean(a.Squawk)}:1:{Coordinates.FormatLat(a.Position.Lat)}:{Coordinates.FormatLon(a.Position.Lon)}:{a.AltitudeFt:0}:{a.SpeedKt:0}:{pbh}:0");
            if (a.Plan is { } p)
                Raw($"$FP{callsign}:*A:" + string.Join(':', new[]
                {
                    p.Rules, p.AircraftType, p.CruiseSpeed, p.Departure, p.DepartureTime, p.ActualTime, p.CruiseAltitude, p.Destination,
                    p.EnrouteHours, p.EnrouteMinutes, p.FuelHours, p.FuelMinutes, p.Alternate, p.Remarks
                }.Select(Clean)) + ":" + p.Route);
            // 没有计划时机型只能靠 SIMDATA 带
            if (!a.ExtraLines.Any(l => l.StartsWith("SIMDATA:", StringComparison.OrdinalIgnoreCase))
                && a.Type.Length > 0 && a.Type != EuroScopeScenarioReader.BaseType(a.Plan?.AircraftType ?? ""))
                Line($"SIMDATA:{callsign}:{Clean(a.Type)}:*:25:1:0.010");
            if (a.Route.Length > 0) Raw("$ROUTE:" + a.Route);
            if (a.StartMinutes > 0) Line($"START:{a.StartMinutes:0.###}");
            Line($"DELAY:{a.DelayMin:0.###}:{a.DelayMax:0.###}");
            if (a.RequestedAltitudeFt is { } altitude) Line($"REQALT::{altitude:0}");
            if (a.InitialPseudoPilot.Length > 0) Line($"INITIALPSEUDOPILOT:{Clean(a.InitialPseudoPilot)}");
            foreach (var line in a.ExtraLines.Where(l => !IsPseudoPilot(l))) Raw(line);
            Raw("");
        }
        return b.ToString();
    }

    private static bool IsPseudoPilot(string line) => line.StartsWith("PSEUDOPILOT:", StringComparison.OrdinalIgnoreCase);

    /// <summary>字段里的冒号会让后面全部错位。</summary>
    private static string Clean(string text) => text.Replace(':', ' ').ReplaceLineEndings(" ").Trim();
}
