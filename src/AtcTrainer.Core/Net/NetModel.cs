namespace AtcTrainer.Core.Net;

public enum LinkState { Offline, Connecting, Online, Reconnecting, Error }

/// <summary>一架机的连接状态变化。</summary>
public sealed record LinkStatus(string Callsign, LinkState State, string Message);

/// <summary>收到的文字。Recipient 为 "@20600" 形式的频率或某架机的呼号；Receiver 是收到它的那条连接。</summary>
public sealed record TextMessage(string Receiver, string Sender, string Recipient, string Text);
