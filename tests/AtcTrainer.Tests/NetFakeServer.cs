using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

/// <summary>只监听本机回环的假 FSD 服务器。</summary>
internal sealed class FakeFsd : IDisposable
{
    internal sealed record Login(string Callsign, string Password, DateTime At);

    internal sealed class Peer(TcpClient client, string callsign)
    {
        public string Callsign => callsign;
        public ConcurrentQueue<string> Lines { get; } = new();
        public void Send(string line) => client.GetStream().Write(Encoding.UTF8.GetBytes(line + "\r\n"));
        public void Drop() => client.Client.Close(0);
    }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    public ConcurrentQueue<Login> Logins { get; } = new();
    public ConcurrentDictionary<string, Peer> Online { get; } = new();
    /// <summary>返回 $ER 的 “代码::说明”，null 表示放行。</summary>
    public Func<string, string, string?> Check { get; set; } = (_, _) => null;
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public FakeFsd()
    {
        _listener.Start();
        _ = Task.Run(async () =>
        {
            try { while (true) _ = ServeAsync(await _listener.AcceptTcpClientAsync()); }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException) { }
        });
    }

    private async Task ServeAsync(TcpClient client)
    {
        Peer? peer = null;
        try
        {
            using var reader = new StreamReader(client.GetStream(), new UTF8Encoding(false));
            void Send(string line) => client.GetStream().Write(Encoding.UTF8.GetBytes(line + "\r\n"));
            Send("$DISERVER:CLIENT:VATSIM FSD V3.41b:0123456789");
            var first = new List<string>();
            while (await reader.ReadLineAsync() is { } line)
            {
                if (peer is null) first.Add(line);
                peer?.Lines.Enqueue(line);
                var f = line.Split(':');
                if (line.StartsWith("#AP"))
                {
                    var callsign = f[0][3..];
                    Logins.Enqueue(new Login(callsign, f[3], DateTime.UtcNow));
                    if (Check(callsign, f[3]) is { } refusal)
                    {
                        Send($"$ERserver:{callsign}:{refusal}");
                        return;
                    }
                    peer = new Peer(client, callsign);
                    foreach (var l in first) peer.Lines.Enqueue(l);
                    Online[callsign] = peer;
                }
                else if (line.StartsWith("$CQ") && f[1] == "SERVER" && f[2] == "CAPS") Send($"$CRSERVER:{f[0][3..]}:CAPS:ATCINFO=1");
                else if (line.StartsWith("#DP")) return;
            }
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException) { }
        finally
        {
            if (peer is not null) Online.TryRemove(new(peer.Callsign, peer));
            client.Dispose();
        }
    }

    public void Dispose() => _listener.Stop();
}
