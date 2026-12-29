using System.Globalization;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Sim;

namespace AtcTrainer.Core.Scenarios;

internal sealed class EuroScopeScenarioReader
{
    /// <summary>ILS 行只给航向、又没有对向跑道可参照时假定的跑道长度。</summary>
    private const double DefaultRunwayNm = 1.6;

    private sealed class Draft
    {
        public required ScenarioAircraft Value;
        public required int Line;
        public string SimType = "";
        public readonly List<string> Extra = [];
    }

    private readonly List<string> _warnings = [];
    private readonly List<string> _header = [];
    private readonly List<Draft> _aircraft = [];
    private readonly List<ScenarioController> _controllers = [];
    private readonly List<(string Type, List<PerformanceRow> Rows)> _performance = [];
    private readonly List<(string Id, LatLon Threshold, LatLon? End, double Heading)> _ils = [];
    private double _elevation;
    private bool _recognized;

    private Draft? _current;
    private bool _skipBlock;
    private List<PerformanceRow>? _rows;
    private string _pseudoPilot = "";

    public Scenario Read(string text, string name)
    {
        var number = 0;
        foreach (var raw in text.Split('\n'))
        {
            number++;
            var line = raw.Trim().TrimStart('\uFEFF');
            if (line.Length > 0) ReadLine(number, line);
        }

        if (!_recognized)
            return new Scenario { Name = name, Warnings = [L.T("这不是 EuroScope 剧本：没有找到任何剧本内容（航空器、ILS、AIRPORT_ALT 等）。")] };
        if (_aircraft.Count == 0) _warnings.Add(L.T("剧本里没有航空器。"));

        var aircraft = _aircraft.Select(Finish).ToList();
        foreach (var group in _aircraft.GroupBy(d => d.Value.Callsign).Where(g => g.Count() > 1))
            _warnings.Add(L.F($"呼号 {group.Key} 重复出现（第 {string.Join("、", group.Select(d => d.Line))} 行）。"));

        var airport = InferAirport(aircraft);
        return new Scenario
        {
            Name = name, AirportElevationFt = _elevation, Controllers = _controllers, Aircraft = aircraft,
            Runways = _ils.Select(r => new Runway(airport, r.Id, r.Threshold, r.End ?? InferEnd(r.Id, r.Threshold, r.Heading))).ToList(),
            Performance = _performance.Select(p => new PerformanceTable(p.Type, p.Rows)).ToList(),
            HeaderExtraLines = _header, Warnings = _warnings
        };
    }

    private void Warn(int number, string text) => _warnings.Add(L.F($"第 {number} 行：{text}"));

    private void ReadLine(int number, string line)
    {
        if (line[0] == ';') { Keep(line); return; }
        var f = line.Split(':');
        var key = f[0].ToUpperInvariant();

        if (key is "@N" or "@S" or "@Y") { _recognized = true; ReadPosition(number, line, f); return; }
        if (key.StartsWith("$FP")) { _recognized = true; ReadPlan(number, line, f); return; }
        if (key.StartsWith("ILS") && key.Length > 3) { ReadIls(number, line, f, key[3..]); return; }

        switch (key)
        {
            case "PSEUDOPILOT":
                _recognized = true;
                _current = null;
                _rows = null;
                _skipBlock = false;
                _pseudoPilot = Field(f, 1).Equals("ALL", StringComparison.OrdinalIgnoreCase) ? "" : line;
                return;
            case "AIRPORT_ALT":
                _recognized = true;
                if (TryNumber(Field(f, 1), out var elevation)) _elevation = elevation;
                else Bad(number, line);
                return;
            case "CONTROLLER":
                _recognized = true;
                if (f.Length >= 3 && Field(f, 1).Length > 0) _controllers.Add(new ScenarioController(Field(f, 1).ToUpperInvariant(), Field(f, 2)));
                else Bad(number, line);
                return;
            case "PERFAC":
                _recognized = true;
                _rows = [];
                _performance.Add((Field(f, 1).ToUpperInvariant(), _rows));
                return;
            case "PERFLINE":
                _recognized = true;
                ReadPerformance(number, line, f);
                return;
            case "SIMDATA":
                _recognized = true;
                if (Target(number, line, Field(f, 1)) is not { } sim) return;
                if (Field(f, 2) is { Length: > 0 } type && type != "*") sim.SimType = type.ToUpperInvariant();
                sim.Extra.Add(line);
                return;
            case "$ROUTE" or "START" or "DELAY" or "REQALT" or "INITIALPSEUDOPILOT" or "IASVARIATION":
                _recognized = true;
                if (_current is null)
                {
                    if (!_skipBlock) Warn(number, L.F($"不属于任何航空器，已跳过：{line}"));
                    return;
                }
                ReadProperty(number, line, key, f, _current);
                return;
            default:
                if (_skipBlock) return;
                Keep(line);
                Warn(number, L.F($"不认识的内容，原样保留：{line}"));
                return;
        }
    }

    /// <summary>格式不对的行：说明并跳过。</summary>
    private void Bad(int number, string line) => Warn(number, L.F($"格式不对，已跳过：{line}"));

    private void Keep(string line) => (_current?.Extra ?? _header).Add(line);

    private void ReadPosition(int number, string line, string[] f)
    {
        _current = null;
        _rows = null;
        var callsign = Field(f, 1).ToUpperInvariant();
        if (callsign.Length == 0 || f.Length < 7 || !Coordinates.TryParse(f[4], f[5], out var position) || !TryNumber(f[6], out var altitude))
        {
            _skipBlock = true; // 后面的 $FP、$ROUTE 也没有意义了
            Warn(number, L.F($"航空器位置无法识别，整架跳过：{line}"));
            return;
        }
        _skipBlock = false;
        TryNumber(Field(f, 7), out var speed);
        // 32 位俯仰 / 坡度 / 航向，个别文件写成有符号数
        long.TryParse(Field(f, 8), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pbh);
        _current = new Draft
        {
            Line = number,
            Value = new ScenarioAircraft
            {
                Callsign = callsign, Squawk = Field(f, 2) is { Length: > 0 } sq ? sq : "2000",
                Transponder = char.ToUpperInvariant(f[0][1]) switch { 'N' => TransponderMode.ModeC, 'Y' => TransponderMode.Ident, _ => TransponderMode.Standby },
                Position = position, AltitudeFt = altitude, SpeedKt = speed,
                HeadingTrue = ((unchecked((uint)pbh) >> 2) & 0x3FF) * 360.0 / 1024
            }
        };
        if (_pseudoPilot.Length > 0) _current.Extra.Add(_pseudoPilot);
        _aircraft.Add(_current);
    }

    /// <summary>行里自带呼号时按呼号找；对不上就警告。</summary>
    private Draft? Target(int number, string line, string callsign)
    {
        if (_current is not null && _current.Value.Callsign.Equals(callsign, StringComparison.OrdinalIgnoreCase)) return _current;
        var found = _aircraft.LastOrDefault(d => d.Value.Callsign.Equals(callsign, StringComparison.OrdinalIgnoreCase));
        if (found is null && !_skipBlock) Warn(number, L.F($"找不到航空器 {callsign}，已跳过：{line}"));
        return found;
    }

    private void ReadPlan(int number, string line, string[] f)
    {
        if (Target(number, line, f[0][3..].Trim()) is not { } target) return;
        if (f.Length < 10) { Bad(number, line); return; }
        target.Value = target.Value with
        {
            Plan = new FlightPlan
            {
                Rules = Field(f, 2), AircraftType = Field(f, 3), CruiseSpeed = Field(f, 4), Departure = Field(f, 5).ToUpperInvariant(),
                DepartureTime = Field(f, 6), ActualTime = Field(f, 7), CruiseAltitude = Field(f, 8), Destination = Field(f, 9).ToUpperInvariant(),
                EnrouteHours = Field(f, 10), EnrouteMinutes = Field(f, 11), FuelHours = Field(f, 12), FuelMinutes = Field(f, 13),
                Alternate = Field(f, 14).ToUpperInvariant(), Remarks = Field(f, 15), Route = f.Length > 16 ? string.Join(':', f[16..]).Trim() : ""
            }
        };
    }

    private void ReadProperty(int number, string line, string key, string[] f, Draft draft)
    {
        switch (key)
        {
            case "$ROUTE":
                draft.Value = draft.Value with { Route = line[(line.IndexOf(':') + 1)..].Trim() };
                return;
            case "START" when TryNumber(Field(f, 1), out var start) && start >= 0:
                draft.Value = draft.Value with { StartMinutes = start };
                return;
            case "DELAY" when TryNumber(Field(f, 1), out var min) && min >= 0:
                var max = TryNumber(Field(f, 2), out var m) ? m : min;
                draft.Value = draft.Value with { DelayMin = Math.Min(min, max), DelayMax = Math.Max(min, max) };
                return;
            case "REQALT" when Field(f, 1).Length == 0 && TryNumber(Field(f, 2), out var altitude):
                draft.Value = draft.Value with { RequestedAltitudeFt = altitude };
                return;
            case "REQALT" when Field(f, 1).Length > 0: // 指定航路点的高度要求，不解释
                draft.Extra.Add(line);
                Warn(number, L.F($"带航路点的 REQALT 不支持，原样保留：{line}"));
                return;
            case "INITIALPSEUDOPILOT":
                draft.Value = draft.Value with { InitialPseudoPilot = Field(f, 1) };
                return;
            case "IASVARIATION":
                draft.Extra.Add(line);
                return;
            default:
                Bad(number, line);
                return;
        }
    }

    private void ReadPerformance(int number, string line, string[] f)
    {
        var v = new double[9];
        var ok = _rows is not null && f.Length >= 10;
        for (var i = 0; ok && i < 9; i++) ok = TryNumber(Field(f, i + 1), out v[i]);
        if (!ok) { Bad(number, line); return; }
        static double Mach(double value) => value >= 10 ? value / 100 : value; // 078 → 0.78
        _rows!.Add(new PerformanceRow((int)v[0], v[1], v[2], v[3], Mach(v[4]), Mach(v[5]), Mach(v[6]), v[7], v[8]));
    }

    private void ReadIls(int number, string line, string[] f, string id)
    {
        if (f.Length < 4 || !Coordinates.TryParse(f[1], f[2], out var threshold)) { Bad(number, line); return; }
        if (f.Length >= 5 && Coordinates.TryParse(f[3], f[4], out var end)) _ils.Add((id, threshold, end, 0));
        else if (f.Length == 4 && TryNumber(f[3], out var heading)) _ils.Add((id, threshold, null, heading));
        else { Bad(number, line); return; }
        _recognized = true;
    }

    /// <summary>只有航向时：同文件有对向跑道就用它的入口，否则按默认长度沿该航向（当真航向）推算。</summary>
    private LatLon InferEnd(string id, LatLon threshold, double heading)
    {
        var digits = new string(id.TakeWhile(char.IsAsciiDigit).ToArray());
        if (int.TryParse(digits, out var number))
        {
            var suffix = id[digits.Length..] switch { "L" => "R", "R" => "L", var s => s };
            var opposite = NavDatabase.RunwayKey((number > 18 ? number - 18 : number + 18) + suffix);
            foreach (var other in _ils.Where(r => NavDatabase.RunwayKey(r.Id) == opposite))
                if (Geo.DistanceNm(threshold, other.Threshold) is > 0.2 and < 4
                    && Math.Abs(Geo.TurnDelta(heading, Geo.BearingTrue(threshold, other.Threshold))) < 20)
                    return other.Threshold;
        }
        return Geo.Destination(threshold, heading, DefaultRunwayNm);
    }

    /// <summary>格式不写机场：取最多航空器起飞或落地的机场，须占半数以上。</summary>
    private static string InferAirport(IReadOnlyList<ScenarioAircraft> aircraft)
    {
        var best = aircraft.Where(a => a.Plan is not null)
            .SelectMany(a => new[] { a.Plan!.Departure, a.Plan.Destination }.Where(x => x.Length > 0).Distinct())
            .GroupBy(x => x).MaxBy(g => g.Count());
        return best is not null && best.Count() * 2 > aircraft.Count ? best.Key : "";
    }

    private static ScenarioAircraft Finish(Draft d) =>
        d.Value with { ExtraLines = d.Extra, Type = d.SimType.Length > 0 ? d.SimType : BaseType(d.Value.Plan?.AircraftType ?? "") };

    /// <summary>“H/B772/L”“A320/L”“B738” → 机型代码。</summary>
    internal static string BaseType(string equipment)
    {
        var parts = equipment.ToUpperInvariant().Split('/');
        return (parts.Length > 1 && parts[0].Length <= 1 ? parts[1] : parts[0]).Trim();
    }

    private static string Field(string[] f, int i) => i < f.Length ? f[i].Trim() : "";

    private static bool TryNumber(string text, out double value) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out value);
}
