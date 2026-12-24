using System.Text.Json;
using AtcTrainer.Core.Settings;
using AtcTrainer.Core.Util;

namespace AtcTrainer.Core.Net;

public sealed record ServerEntry(string Name, string Host, int Port, string Location)
{
    public string Label => $"{Name}{(Location.Length > 0 ? " · " + Location : "")} ({Host}:{Port})";
}

/// <summary>连服务器时优先用哪种 IP；连不上会自动换另一种。</summary>
public enum IpPreference { Auto, IPv4, IPv6 }

public static class ServerDirectory
{
    public const string DefaultUrl = "https://api.ceruleanavi.net/api/v1/servers";

    /// <summary>内置的默认服务器，列表取不到时用。</summary>
    public static readonly ServerEntry Default = new("FSD", AppSettings.DefaultFsdHost, AppSettings.DefaultFsdPort, "");

    /// <summary>公共 FSD 服务器列表；取不到返回 null。</summary>
    public static async Task<IReadOnlyList<ServerEntry>?> FetchFsdAsync(CancellationToken cancellation = default)
    {
        try
        {
            using var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; CanClient/1.0)");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
            await using var stream = await client.GetStreamAsync(DefaultUrl, cancellation).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellation).ConfigureAwait(false);
            return Parse(document.RootElement);
        }
        catch (Exception e)
        {
            Log.For("serverdirectory").Warning($"could not load server directory: {e.Message}");
            return null;
        }
    }

    internal static IReadOnlyList<ServerEntry> Parse(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object
            || !payload.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Number || status.GetInt32() != 200
            || !payload.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            throw new FormatException("Invalid server directory response");

        var list = new List<ServerEntry>();
        if (!data.TryGetProperty("fsd", out var rows) || rows.ValueKind != JsonValueKind.Array) return list;
        var seen = new HashSet<(string, int)>();
        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind != JsonValueKind.Object || Text(row, "kind") != "fsd") continue;
            string name = Text(row, "name").Trim(), host = Text(row, "host").Trim();
            if (name.Length == 0 || host.Length == 0 || host.Any(char.IsWhiteSpace) || host.Contains("://")) continue;
            if (!row.TryGetProperty("port", out var p) || p.ValueKind != JsonValueKind.Number || !p.TryGetInt32(out var port)
                || port is < 1 or > 65535 || !seen.Add((host, port))) continue;
            list.Add(new ServerEntry(name, host, port, Text(row, "location")));
        }
        return list;

        static string Text(JsonElement row, string key) =>
            row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString()! : "";
    }
}
