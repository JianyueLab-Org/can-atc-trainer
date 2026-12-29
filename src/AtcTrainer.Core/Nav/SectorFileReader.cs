using System.Globalization;

namespace AtcTrainer.Core.Nav;

internal sealed class SectorFileReader
{
    private const int MaxWarnings = 50;

    private readonly List<string> _info = [];
    private readonly List<NavPoint> _points = [];
    private readonly List<(int Line, string[] Tokens)> _runwayRows = [];
    private readonly List<(int Line, string Layer, string[] Tokens)> _lineRows = [];
    private readonly List<Runway> _runways = [];
    private readonly List<MapLine> _lines = [];
    private readonly List<Procedure> _procedures = [];
    private readonly List<string> _warnings = [];
    private int _skipped;

    public static NavDatabase Parse(string sct, string? ese, string name)
    {
        var reader = new SectorFileReader();
        reader.ReadSct(sct);
        // 折线可以用航路点名代替坐标，跑道可能要按最近机场补 ICAO，所以等所有点读完再处理
        reader.ResolveRunways();
        reader.ResolveLines();
        if (ese is not null) reader.ReadEse(ese);
        return reader.Build(name);
    }

    private NavDatabase Build(string name)
    {
        // INFO：名称、默认席位、默认机场、中心纬度、中心经度、每度纬 / 经海里数、磁差、比例
        LatLon? center = null;
        double variation = 0;
        if (_info.Count >= 5 && Coordinates.TryParse(_info[3], _info[4], out var c)) center = c;
        // 文件里的磁差西偏为正（真 = 磁 − 磁差），与本程序相反。
        // 依据：ZBAA 01 跑道磁向 001、按坐标算真向约 353，INFO 为 +6.3；乌鲁木齐（东偏）为 −3.1。
        if (_info.Count >= 8 && double.TryParse(_info[7], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) variation = -v;
        else _warnings.Insert(0, L.T("[INFO] 里没有磁差，按 0 处理。"));
        if (_skipped > 0) _warnings.Add(L.F($"另有 {_skipped} 行无法识别，已跳过。"));

        return new NavDatabase
        {
            Name = name.Length > 0 ? name : _info.FirstOrDefault() ?? "", MagneticVariation = variation, Center = center,
            Points = _points, Runways = _runways, Lines = _lines, Procedures = _procedures, Warnings = _warnings
        };
    }

    private void Warn(int line, string text)
    {
        if (_warnings.Count < MaxWarnings) _warnings.Add(L.F($"第 {line} 行：{text}"));
        else _skipped++;
    }

    private static readonly char[] Blank = [' ', '\t'];

    private void ReadSct(string text)
    {
        var section = "";
        var number = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            number++;
            var span = raw;
            var comment = span.IndexOf(';');
            if (comment >= 0) span = span[..comment];
            span = span.Trim();
            if (span.IsEmpty || span[0] == '#') continue;
            if (span[0] == '[')
            {
                section = span.Trim("[]").Trim().ToString().ToUpperInvariant();
                continue;
            }
            var line = span.ToString();
            if (section == "INFO") { _info.Add(line); continue; }
            if (section is "" or "REGIONS" or "LABELS") continue; // 填充区和文字标注不画
            var t = line.Split(Blank, StringSplitOptions.RemoveEmptyEntries);
            switch (section)
            {
                case "VOR": AddPoint(number, t, 2, NavKind.Vor); break;
                case "NDB": AddPoint(number, t, 2, NavKind.Ndb); break;
                case "FIXES": AddPoint(number, t, 1, NavKind.Fix); break;
                case "AIRPORT": AddPoint(number, t, 2, NavKind.Airport); break;
                case "RUNWAY": _runwayRows.Add((number, t)); break;
                default: _lineRows.Add((number, section, t)); break;
            }
        }
    }

    private void AddPoint(int line, string[] t, int at, NavKind kind)
    {
        // 频率有时省略，此时坐标前移一格
        if (t.Length >= at + 2 && Coordinates.TryParse(t[at], t[at + 1], out var p)
            || at == 2 && t.Length >= 3 && Coordinates.TryParse(t[1], t[2], out p))
            _points.Add(new NavPoint(t[0].ToUpperInvariant(), p, kind));
        else Warn(line, L.F($"坐标无法识别：{string.Join(' ', t)}"));
    }

    private void ResolveRunways()
    {
        foreach (var (line, t) in _runwayRows)
        {
            if (t.Length < 8 || !Coordinates.TryParse(t[4], t[5], out var a) || !Coordinates.TryParse(t[6], t[7], out var b))
            {
                Warn(line, L.F($"跑道无法识别：{string.Join(' ', t)}"));
                continue;
            }
            var airport = t.Length > 8 && t[8].Length == 4 && t[8].All(char.IsLetterOrDigit)
                ? t[8].ToUpperInvariant()
                : _points.Where(p => p.Kind == NavKind.Airport).MinBy(p => Geo.DistanceNm(p.Position, a))?.Name ?? "";
            _runways.Add(new Runway(airport, t[0].ToUpperInvariant(), a, b));
            _runways.Add(new Runway(airport, t[1].ToUpperInvariant(), b, a));
        }
    }

    private void ResolveLines()
    {
        var byName = _points.ToLookup(p => p.Name, StringComparer.OrdinalIgnoreCase);

        bool Vertex(string a, string b, LatLon? near, out LatLon p)
        {
            if (Coordinates.TryParse(a, b, out p)) return true;
            if (!a.Equals(b, StringComparison.OrdinalIgnoreCase)) return false;
            var found = near is { } n ? byName[a].MinBy(x => Geo.DistanceNm(x.Position, n)) : byName[a].FirstOrDefault();
            if (found is null) return false;
            p = found.Position;
            return true;
        }

        foreach (var (line, layer, t) in _lineRows)
        {
            // 名称可含空格，末尾可带颜色：找第一处连续的“两个顶点”
            var ok = false;
            for (var i = 0; i + 4 <= t.Length && !ok; i++)
            {
                if (!Vertex(t[i], t[i + 1], null, out var from) || !Vertex(t[i + 2], t[i + 3], from, out var to)) continue;
                if (!Coordinates.TryParse(t[i], t[i + 1], out _)) Vertex(t[i], t[i + 1], to, out from); // 起点重名时取离终点近的
                _lines.Add(new MapLine(layer, from, to));
                ok = true;
            }
            if (!ok) Warn(line, L.F($"[{layer}] 线段无法识别：{string.Join(' ', t)}"));
        }
    }

    private void ReadEse(string text)
    {
        var inSection = false;
        var number = 0;
        foreach (var raw in text.AsSpan().EnumerateLines())
        {
            number++;
            var span = raw.Trim();
            if (span.IsEmpty || span[0] == ';') continue;
            if (span[0] == '[') { inSection = span.Equals("[SIDSSTARS]", StringComparison.OrdinalIgnoreCase); continue; }
            if (!inSection) continue;
            var f = span.ToString().ToUpperInvariant().Split(':');
            if (f.Length < 4 || f[0] is not ("SID" or "STAR"))
            {
                Warn(number, L.F($".ese 程序无法识别：{span.ToString()}"));
                continue;
            }
            _procedures.Add(new Procedure(f[0] == "SID" ? ProcedureKind.Sid : ProcedureKind.Star, f[1].Trim(), f[2].Trim(), f[3].Trim(),
                f.Length > 4 ? f[4].Split(Blank, StringSplitOptions.RemoveEmptyEntries) : []));
        }
    }
}
