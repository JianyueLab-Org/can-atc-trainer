using AtcTrainer.Core.Net;
using AtcTrainer.Core.Sim;
using CommunityToolkit.Mvvm.ComponentModel;

namespace AtcTrainer.ViewModels;

/// <summary>航空器列表的一行，定时从仿真对象刷新。箭头后是指令目标。</summary>
public sealed partial class AircraftRow(Aircraft aircraft) : ObservableObject
{
    public Aircraft Aircraft { get; } = aircraft;
    public string Callsign => Aircraft.Callsign;
    [ObservableProperty] private string _type = "";
    [ObservableProperty] private string _altitude = "";
    [ObservableProperty] private string _heading = "";
    [ObservableProperty] private string _speed = "";
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private bool _isPending;
    [ObservableProperty] private bool _isOnline;
    [ObservableProperty] private bool _isLinkFailed;

    public void Refresh(SimEngine sim, LinkState link)
    {
        var a = Aircraft;
        var u = sim.Units;
        Type = a.Type;
        IsPending = a.Phase == FlightPhase.Pending;
        IsOnline = link == LinkState.Online;
        IsLinkFailed = link is LinkState.Error or LinkState.Reconnecting;
        var level = Math.Abs(a.AltitudeFt - a.AssignedAltitudeFt) < 50;
        Altitude = level || a.OnGround ? u.FormatAltitude(a.AltitudeFt) : $"{u.FormatAltitude(a.AltitudeFt)}→{u.FormatAltitude(a.AssignedAltitudeFt)}";
        Heading = Three(sim.ToMagnetic(a.HeadingTrue));
        Speed = u.FormatSpeed(a.GroundSpeedKt);
        Status = IsPending ? L.F($"{Until(a.SpawnAt - sim.Time)} 后入场") : a.PendingCommands > 0 ? L.F($"{a.Status} · 待执行 {a.PendingCommands}") : a.Status;
    }

    internal static string Three(double heading)
    {
        var h = (int)Math.Round(heading) % 360;
        return (h == 0 ? 360 : h).ToString("000");
    }

    private static string Until(TimeSpan t) => t < TimeSpan.Zero ? "0:00" : $"{(int)t.TotalMinutes}:{t.Seconds:00}";
}

public enum LogKind { Info, Command, Pilot, Error, Text }

public sealed record LogEntry(string Time, string Source, string Text, LogKind Kind)
{
    public bool IsError => Kind == LogKind.Error;
    public bool IsPilot => Kind == LogKind.Pilot;
    public bool IsCommand => Kind == LogKind.Command;
}
