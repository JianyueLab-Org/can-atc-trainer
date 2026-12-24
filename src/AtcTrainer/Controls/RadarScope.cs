using System.Globalization;
using AtcTrainer.Core;
using AtcTrainer.Core.Nav;
using AtcTrainer.Core.Sim;
using AtcTrainer.Core.Units;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace AtcTrainer.Controls;

[Flags]
public enum ScopeLayers { None = 0, Boundary = 1, Airway = 2, Geo = 4, Fix = 8, Centerline = 16, Trail = 32 }

/// <summary>
/// 教员雷达图。左键点选；从选中的航空器拖出引导线，松手下达航向（落在航路点上则直飞）；
/// 拖动空白处平移，滚轮以指针为中心缩放。底图画进位图缓存，只在视图变化时重画，航迹每帧画。
/// </summary>
public sealed class RadarScope : Control
{
    private const double MinScale = 0.6, MaxScale = 900, FixScale = 6, GroundScale = 25, LabelScale = 280; // 像素 / 海里

    private SimEngine? _sim;
    private NavDatabase? _nav;
    private LatLon _center = new(40.07, 116.6);
    private double _scale = 7;
    private RenderTargetBitmap? _map;
    private bool _mapDirty = true;

    private enum Drag { None, Pan, Vector }
    private Drag _drag;
    private Point _pressed, _pointer;
    private LatLon _centerAtPress;
    private Aircraft? _hit;

    private readonly Dictionary<Aircraft, List<LatLon>> _trails = [];
    private TimeSpan _lastTrail;
    private readonly List<(Rect Box, Aircraft Aircraft)> _hitBoxes = [];
    private readonly Dictionary<string, IPen> _pens = [];
    /// <summary>每架机上次看到的指令高度，以及正在高光的（与管制客户端的 CFLHighlight 一致）。</summary>
    private readonly Dictionary<Aircraft, double> _levels = [];
    private readonly HashSet<Aircraft> _highlighted = [];

    /// <summary>正在拖动的键；None 表示没有。</summary>
    private MouseButton _button;

    public Aircraft? Selected { get; private set; }
    public ScopeLayers Layers { get; private set; } = ScopeLayers.Boundary | ScopeLayers.Geo | ScopeLayers.Fix | ScopeLayers.Centerline | ScopeLayers.Trail;

    /// <summary>用户点选（点空白为 null）。</summary>
    public event Action<Aircraft?>? AircraftPicked;
    /// <summary>用户在图上下达的指令，如 “FH 090”“DCT AA443”。</summary>
    public event Action<Aircraft, string>? CommandDrawn;

    public RadarScope()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    public void Attach(SimEngine sim) { _sim = sim; SetNav(sim.Nav, true); }

    public void SetNav(NavDatabase nav, bool recenter)
    {
        _nav = nav;
        if (recenter && nav.Center is { } c) _center = c;
        InvalidateMap();
    }

    public void ToggleLayer(ScopeLayers layer) { Layers ^= layer; InvalidateMap(); }

    public void Select(Aircraft? aircraft) { Selected = aircraft; InvalidateVisual(); }

    public void ClearTrails() { _trails.Clear(); _lastTrail = default; _levels.Clear(); _highlighted.Clear(); }

    /// <summary>新指令高度高光到飞机改平；中键点标牌可手动开关。</summary>
    private void TrackLevels()
    {
        foreach (var a in _sim!.Aircraft)
        {
            if (_levels.TryGetValue(a, out var level) && level != a.AssignedAltitudeFt) _highlighted.Add(a);
            else if (_highlighted.Contains(a) && level == a.AssignedAltitudeFt && (a.GlideslopeCaptured || a.VerticalSpeedFpm == 0 && a.AltitudeFt == level) && !_pinned.Contains(a)) _highlighted.Remove(a);
            _levels[a] = a.AssignedAltitudeFt;
        }
        foreach (var gone in _levels.Keys.Except(_sim.Aircraft).ToList()) { _levels.Remove(gone); _highlighted.Remove(gone); _pinned.Remove(gone); }
    }

    /// <summary>手动点亮的，改平后不自动熄灭。</summary>
    private readonly HashSet<Aircraft> _pinned = [];

    private void ToggleHighlight(Aircraft a)
    {
        if (_highlighted.Remove(a)) _pinned.Remove(a);
        else { _highlighted.Add(a); _pinned.Add(a); }
        InvalidateVisual();
    }

    /// <summary>把所有在场航空器放进视野。</summary>
    public void Fit()
    {
        var points = _sim?.Aircraft.Where(a => a.Phase != FlightPhase.Pending).Select(a => a.Position).ToList() ?? [];
        if (points.Count == 0) points = _sim?.Aircraft.Select(a => a.Position).ToList() ?? [];
        if (_sim is not null) points.AddRange(_sim.Scenario.Runways.Select(r => r.Threshold));
        if (points.Count == 0) { if (_nav?.Center is { } c) _center = c; InvalidateMap(); return; }
        double south = points.Min(p => p.Lat), north = points.Max(p => p.Lat), west = points.Min(p => p.Lon), east = points.Max(p => p.Lon);
        _center = new((south + north) / 2, (west + east) / 2);
        var height = Math.Max((north - south) * 60, 8);
        var width = Math.Max((east - west) * 60 * Math.Cos(_center.Lat * Math.PI / 180), 8);
        if (Bounds.Width > 0) _scale = Math.Clamp(Math.Min(Bounds.Width / width, Bounds.Height / height) * 0.8, MinScale, MaxScale);
        InvalidateMap();
    }

    public void CenterOn(LatLon position) { _center = position; InvalidateMap(); }

    /// <summary>每个仿真帧调用。</summary>
    public void Advance()
    {
        if (_sim is null) return;
        if (_sim.Time < _lastTrail) ClearTrails();
        TrackLevels();
        if (_sim.Time - _lastTrail >= TimeSpan.FromSeconds(6))
        {
            _lastTrail = _sim.Time;
            foreach (var gone in _trails.Keys.Except(_sim.Aircraft).ToList()) _trails.Remove(gone);
            foreach (var a in _sim.Aircraft)
            {
                if (a.Phase == FlightPhase.Pending || a.OnGround) continue;
                if (!_trails.TryGetValue(a, out var trail)) _trails[a] = trail = [];
                trail.Add(a.Position);
                if (trail.Count > 10) trail.RemoveAt(0);
            }
        }
        InvalidateVisual();
    }

    private void InvalidateMap() { _mapDirty = true; InvalidateVisual(); }

    // —— 投影：以中心为原点的等距圆柱，终端区范围内足够准 ——

    private Point Project(LatLon p) => new(
        Bounds.Width / 2 + (p.Lon - _center.Lon) * 60 * Math.Cos(_center.Lat * Math.PI / 180) * _scale,
        Bounds.Height / 2 - (p.Lat - _center.Lat) * 60 * _scale);

    private LatLon Unproject(Point p) => new(
        _center.Lat - (p.Y - Bounds.Height / 2) / 60 / _scale,
        _center.Lon + (p.X - Bounds.Width / 2) / 60 / _scale / Math.Cos(_center.Lat * Math.PI / 180));

    private IBrush Brush(string key) => this.TryFindResource(key, out var value) && value is IBrush brush ? brush : Brushes.Gray;

    private IPen Pen(string key, double thickness = 1, bool dashed = false)
    {
        var id = $"{key}|{thickness}|{dashed}";
        if (!_pens.TryGetValue(id, out var pen))
            _pens[id] = pen = new Pen(Brush(key), thickness, dashed ? new DashStyle([4, 4], 0) : null).ToImmutable();
        return pen;
    }

    private Typeface _mono;
    private FormattedText Text(string text, string brush, double size = 11) =>
        new(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _mono, size, Brush(brush));

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _mono = new Typeface(this.TryFindResource("Font.Mono", out var f) && f is FontFamily family ? family : FontFamily.Default);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _map?.Dispose();
        _map = null;
        _mapDirty = true;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e) { base.OnSizeChanged(e); InvalidateMap(); }

    public override void Render(DrawingContext context)
    {
        var area = new Rect(Bounds.Size);
        if (area.Width < 1 || area.Height < 1) return;
        if (_mapDirty || _map is null) RenderMap();
        context.DrawImage(_map!, new Rect(_map!.Size), area);
        if (_sim is null) return;
        DrawSelectedRoute(context);
        DrawAircraft(context);
        if (_drag == Drag.Vector && Selected is { } a) DrawVector(context, a);
        DrawScaleBar(context);
    }

    // —— 底图 ——

    private void RenderMap()
    {
        var scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        var size = new PixelSize(Math.Max(1, (int)Math.Ceiling(Bounds.Width * scaling)), Math.Max(1, (int)Math.Ceiling(Bounds.Height * scaling)));
        if (_map is null || _map.PixelSize != size)
        {
            _map?.Dispose();
            _map = new RenderTargetBitmap(size, new Vector(96 * scaling, 96 * scaling));
        }
        using var dc = _map.CreateDrawingContext();
        dc.FillRectangle(Brush("Brush.Scope.Bg"), new Rect(Bounds.Size));
        _mapDirty = false;
        if (_nav is null) return;

        LatLon nw = Unproject(default), se = Unproject(new Point(Bounds.Width, Bounds.Height));
        bool Visible(LatLon a, LatLon b) =>
            Math.Max(a.Lat, b.Lat) >= se.Lat && Math.Min(a.Lat, b.Lat) <= nw.Lat &&
            Math.Max(a.Lon, b.Lon) >= nw.Lon && Math.Min(a.Lon, b.Lon) <= se.Lon;

        foreach (var line in _nav.Lines)
        {
            var (layer, brush) =
                line.Layer.Contains("ARTCC", StringComparison.OrdinalIgnoreCase) ? (ScopeLayers.Boundary, "Brush.Scope.Boundary") :
                line.Layer.Contains("AIRWAY", StringComparison.OrdinalIgnoreCase) ? (ScopeLayers.Airway, "Brush.Scope.Airway") :
                (ScopeLayers.Geo, line.Layer == ControllerProfile.RunwayLayer ? "Brush.Scope.Fix" : "Brush.Scope.Geo");
            // 机场地面图线条多，缩小时画成一团，放大后才画
            if (_scale < GroundScale && line.Layer is ControllerProfile.Ground or ControllerProfile.RunwayLayer) continue;
            if (Layers.HasFlag(layer) && Visible(line.From, line.To))
                dc.DrawLine(Pen(brush), Project(line.From), Project(line.To));
        }

        var runways = _nav.Runways.Concat(_sim?.Scenario.Runways ?? []);
        foreach (var r in runways)
        {
            dc.DrawLine(Pen("Brush.Scope.Runway", 2), Project(r.Threshold), Project(r.End));
            if (!Layers.HasFlag(ScopeLayers.Centerline) || _scale < 4) continue;
            var back = Geo.Normalize360(r.HeadingTrue + 180);
            for (var nm = 1; nm <= 12; nm++) // 每海里一段，隔段画
                if (nm % 2 == 1)
                    dc.DrawLine(Pen("Brush.Scope.Boundary"), Project(Geo.Destination(r.Threshold, back, nm - 1)), Project(Geo.Destination(r.Threshold, back, nm)));
        }

        if (_scale >= LabelScale && Layers.HasFlag(ScopeLayers.Geo))
            foreach (var l in _nav.Labels)
                if (Visible(l.Position, l.Position) && Text(l.Text, "Brush.Scope.Fix", 10) is var t) dc.DrawText(t, Project(l.Position) - new Point(t.Width / 2, t.Height / 2));

        if (!Layers.HasFlag(ScopeLayers.Fix)) return;
        // 缩小时航路点会糊成一片，只留导航台和机场
        var points = _nav.Points.Where(p => (p.Kind != NavKind.Fix || _scale >= FixScale) && Visible(p.Position, p.Position)).ToList();
        var labels = points.Count < 260;
        // 机场和同名导航台常叠在一起，后来的标注让位
        var taken = new List<Rect>();
        foreach (var p in points.OrderByDescending(p => p.Kind))
        {
            var at = Project(p.Position);
            DrawFix(dc, at, Pen("Brush.Scope.Fix"), p.Kind);
            if (!labels && p.Kind == NavKind.Fix) continue;
            var text = Text(p.Name, "Brush.Scope.Fix", 10);
            var box = new Rect(at + new Point(6, -6), new Size(text.Width, text.Height));
            if (taken.Any(box.Intersects)) continue;
            taken.Add(box);
            dc.DrawText(text, box.Position);
        }
    }

    private static void DrawFix(DrawingContext dc, Point at, IPen pen, NavKind kind)
    {
        if (kind == NavKind.Fix)
        {
            dc.DrawLine(pen, at + new Point(0, -3), at + new Point(3, 2));
            dc.DrawLine(pen, at + new Point(3, 2), at + new Point(-3, 2));
            dc.DrawLine(pen, at + new Point(-3, 2), at + new Point(0, -3));
        }
        else if (kind == NavKind.Airport) dc.DrawEllipse(null, pen, at, 4, 4);
        else dc.DrawRectangle(null, pen, new Rect(at.X - 3, at.Y - 3, 6, 6));
    }

    // —— 航迹 ——

    private void DrawSelectedRoute(DrawingContext dc)
    {
        if (Selected is not { } a || a.Phase == FlightPhase.Pending && a.Route.Count == 0) return;
        var pen = Pen("Brush.Scope.Selected", 1, a.Lateral != LateralMode.Route);
        var from = Project(a.Position);
        for (var i = a.RouteIndex; i < a.Route.Count; i++)
        {
            var to = Project(a.Route[i].Position);
            using (dc.PushOpacity(0.55))
            {
                dc.DrawLine(pen, from, to);
                DrawFix(dc, to, Pen("Brush.Scope.Selected"), NavKind.Fix);
            }
            dc.DrawText(Text(a.Route[i].Name, "Brush.Scope.Selected", 10), to + new Point(6, 4));
            from = to;
        }
    }

    private static readonly Point[] LabelOffsets = [new(14, -40), new(14, 10), new(-92, -40), new(-92, 10), new(28, -62), new(-106, 30)];

    private void DrawAircraft(DrawingContext dc)
    {
        _hitBoxes.Clear();
        var units = _sim!.Units;
        var visible = _sim.Aircraft.Where(a => a.Phase != FlightPhase.Pending || a == Selected).OrderByDescending(a => a == Selected).ToList();
        var symbols = visible.Select(a => { var p = Project(a.Position); return new Rect(p.X - 6, p.Y - 6, 12, 12); }).ToList();
        var placed = new List<Rect>();
        for (var i = 0; i < visible.Count; i++)
        {
            var a = visible[i];
            var at = symbols[i].Center;
            if (at.X < -100 || at.Y < -60 || at.X > Bounds.Width + 100 || at.Y > Bounds.Height + 60) continue;
            var selected = a == Selected;
            var brush = selected ? "Brush.Scope.Selected" : a.OnGround || a.Phase == FlightPhase.Pending ? "Brush.Scope.Ground" : "Brush.Scope.Track";
            var pen = Pen(brush, selected ? 1.5 : 1);

            if (Layers.HasFlag(ScopeLayers.Trail) && _trails.TryGetValue(a, out var trail))
                foreach (var p in trail) dc.DrawEllipse(Brush("Brush.Scope.Trail"), null, Project(p), 1.4, 1.4);
            // 一分钟速度矢量
            if (!a.OnGround && a.Phase != FlightPhase.Pending && a.GroundSpeedKt > 40)
                dc.DrawLine(pen, at, Project(Geo.Destination(a.Position, a.TrackTrue, a.GroundSpeedKt / 60)));
            dc.DrawRectangle(a.Phase == FlightPhase.Pending ? null : Brush(brush), pen, new Rect(at.X - 3, at.Y - 3, 6, 6));
            _hitBoxes.Add((symbols[i], a));
            if (selected) DrawSelection(dc, at, pen);
            // 地面密集，放大后才显示未选中机的标牌
            if (a.OnGround && !selected && _scale < 60) continue;

            var trend = a.VerticalSpeedFpm > 150 ? "↑" : a.VerticalSpeedFpm < -150 ? "↓" : " ";
            var text = Text($"{a.Callsign}\n{units.FormatAltitudeTag(a.AltitudeFt)}{trend}{units.FormatAltitudeTag(a.AssignedAltitudeFt)} {units.FormatSpeedTag(a.GroundSpeedKt)}\n{a.Type}{(a.Lateral == LateralMode.Heading && a.AssignedHeadingMag is { } h ? $" H{h:000}" : "")}", brush);
            if (_highlighted.Contains(a))
            {
                var level = units.FormatAltitudeTag(a.AssignedAltitudeFt);
                var start = a.Callsign.Length + 1 + units.FormatAltitudeTag(a.AltitudeFt).Length + trend.Length;
                text.SetForegroundBrush(Brush("Brush.Scope.Highlight"), start, level.Length);
                text.SetFontWeight(FontWeight.Bold, start, level.Length);
            }
            Rect box = default;
            foreach (var offset in LabelOffsets)
            {
                box = new Rect(at + offset, new Size(text.Width, text.Height));
                if (!placed.Any(box.Intersects) && !symbols.Any(box.Intersects)) break;
            }
            placed.Add(box);
            var anchor = new Point(Math.Clamp(at.X, box.Left, box.Right), Math.Clamp(at.Y, box.Top, box.Bottom));
            dc.DrawLine(Pen("Brush.Scope.Boundary"), at, anchor);
            dc.DrawText(text, box.Position);
            _hitBoxes.Add((box, a));
        }
    }

    // 与管制客户端 Tracks.xml 的 Selection 同形
    private static readonly Point[] Octagon = [new(11, -5), new(5, -11), new(-5, -11), new(-11, -5), new(-11, 5), new(-5, 11), new(5, 11), new(11, 5)];

    /// <summary>选中标记：符号外的八角框。</summary>
    private static void DrawSelection(DrawingContext dc, Point at, IPen pen)
    {
        for (var i = 0; i < Octagon.Length; i++) dc.DrawLine(pen, at + Octagon[i], at + Octagon[(i + 1) % Octagon.Length]);
    }

    private void DrawVector(DrawingContext dc, Aircraft a)
    {
        var from = Project(a.Position);
        var fix = SnapFix(_pointer);
        var target = fix is null ? Unproject(_pointer) : fix.Position;
        var to = fix is null ? _pointer : Project(fix.Position);
        dc.DrawLine(Pen("Brush.Target", 1.5), from, to);
        if (fix is not null) dc.DrawEllipse(null, Pen("Brush.Target", 1.5), to, 8, 8);
        var distance = Geo.DistanceNm(a.Position, target);
        var label = fix is null ? $"{HeadingTo(a, target):000}°  {distance:0.0} NM" : $"直飞 {fix.Name}  {distance:0.0} NM";
        var text = Text(label, "Brush.Text", 12);
        var box = new Rect(to + new Point(14, -24), new Size(text.Width + 12, text.Height + 6));
        dc.DrawRectangle(Brush("Brush.Bg.Control"), Pen("Brush.Target"), box);
        dc.DrawText(text, box.Position + new Point(6, 3));
    }

    private void DrawScaleBar(DrawingContext dc)
    {
        double nm = 1;
        foreach (var step in new double[] { 0.1, 0.5, 1, 2, 5, 10, 20, 50, 100 }) { nm = step; if (step * _scale > 60) break; }
        var y = Bounds.Height - 14;
        dc.DrawLine(Pen("Brush.Scope.Fix"), new Point(12, y), new Point(12 + nm * _scale, y));
        dc.DrawText(Text($"{nm:0.#} NM", "Brush.Scope.Fix", 10), new Point(12, y - 16));
    }

    // —— 交互 ——

    private int HeadingTo(Aircraft a, LatLon target)
    {
        var heading = (int)Math.Round(_sim!.ToMagnetic(Geo.BearingTrue(a.Position, target)) / 5) * 5 % 360;
        return heading == 0 ? 360 : heading;
    }

    private NavPoint? SnapFix(Point at)
    {
        if (_nav is null || !Layers.HasFlag(ScopeLayers.Fix) || _nav.Points.Count == 0) return null;
        LatLon here = Unproject(at);
        double reach = 9 / _scale / 60, best = 9;
        NavPoint? found = null;
        foreach (var p in _nav.Points)
        {
            if (Math.Abs(p.Position.Lat - here.Lat) > reach || p.Kind == NavKind.Airport || p.Kind == NavKind.Fix && _scale < FixScale) continue;
            var d = Point.Distance(Project(p.Position), at);
            if (d < best) (best, found) = (d, p);
        }
        return found;
    }

    private Aircraft? HitTest(Point at)
    {
        // 符号优先于标牌
        foreach (var (box, a) in _hitBoxes) if (box.Width == 12 && box.Inflate(3).Contains(at)) return a;
        foreach (var (box, a) in _hitBoxes) if (box.Contains(at)) return a;
        return null;
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        // 任何键按下都会自动捕获指针，所以要自己记住是哪个键在拖
        var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind.GetMouseButton();
        if (button == MouseButton.Middle && _button == MouseButton.None && HitTest(e.GetPosition(this)) is { } marked) { ToggleHighlight(marked); e.Handled = true; return; }
        if (_button != MouseButton.None || button is not (MouseButton.Left or MouseButton.Right)) return;
        _pressed = _pointer = e.GetPosition(this);
        _centerAtPress = _center;
        _hit = button == MouseButton.Left ? HitTest(_pressed) : null; // 右键只平移
        if (_hit is not null && e.ClickCount == 2) { CenterOn(_hit.Position); return; }
        _button = button;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_button == MouseButton.None) return;
        _pointer = e.GetPosition(this);
        if (_drag == Drag.None && Point.Distance(_pointer, _pressed) > 5)
        {
            if (_hit is { Phase: not FlightPhase.Pending, OnGround: false } a)
            {
                if (a != Selected) AircraftPicked?.Invoke(a);
                _drag = Drag.Vector;
            }
            else _drag = Drag.Pan;
        }
        if (_drag == Drag.Pan)
        {
            var d = _pointer - _pressed;
            _center = new(_centerAtPress.Lat + d.Y / 60 / _scale, _centerAtPress.Lon - d.X / 60 / _scale / Math.Cos(_centerAtPress.Lat * Math.PI / 180));
            InvalidateMap();
        }
        else if (_drag == Drag.Vector) InvalidateVisual();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_button == MouseButton.None || e.InitialPressMouseButton != _button) return;
        var (drag, button) = (_drag, _button);
        _drag = Drag.None;
        _button = MouseButton.None;
        e.Pointer.Capture(null);
        if (drag == Drag.None) { if (button == MouseButton.Left) AircraftPicked?.Invoke(_hit); }
        else if (drag == Drag.Vector && Selected is { } a)
            CommandDrawn?.Invoke(a, SnapFix(_pointer) is { } fix ? $"DCT {fix.Name}" : $"FH {HeadingTo(a, Unproject(_pointer)):000}");
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _drag = Drag.None;
        _button = MouseButton.None;
        InvalidateVisual();
    }

    /// <summary>取消正在拖的引导线；没有在拖返回 false。</summary>
    public bool CancelDrag()
    {
        if (_drag != Drag.Vector) return false;
        _drag = Drag.None;
        _button = MouseButton.None;
        _hit = null;
        InvalidateVisual();
        return true;
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        var at = e.GetPosition(this);
        var before = Unproject(at);
        _scale = Math.Clamp(_scale * Math.Pow(1.2, e.Delta.Y), MinScale, MaxScale);
        var after = Unproject(at);
        _center = new(_center.Lat + before.Lat - after.Lat, _center.Lon + before.Lon - after.Lon);
        InvalidateMap();
        e.Handled = true;
    }
}
