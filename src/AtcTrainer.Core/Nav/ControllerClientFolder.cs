namespace AtcTrainer.Core.Nav;

/// <summary>can-controller-client 的 Files 目录：NavData 是导航数据，Profiles 是各情报区配置包。</summary>
public sealed record ControllerClientFolder(string NavData, string? Profiles)
{
    /// <summary>directory 可以是客户端目录、Files 或 NavData 本身。</summary>
    public static ControllerClientFolder? Open(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        foreach (var files in new[] { directory, Path.Combine(directory, "Files"), Path.Combine(directory, "publish", "win-x64", "Files"), Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(directory)) })
        {
            if (files is null || !NavDataFolder.Exists(Path.Combine(files, "NavData"))) continue;
            var profiles = Path.Combine(files, "Profiles");
            return new(Path.Combine(files, "NavData"), Directory.Exists(profiles) ? profiles : null);
        }
        return null;
    }

    /// <summary>先用设置里的，再从程序目录往上逐级找 can-controller-client。</summary>
    public static ControllerClientFolder? Locate(string preferred, string start)
    {
        if (Open(preferred) is { } chosen) return chosen;
        for (var at = new DirectoryInfo(start); at is not null; at = at.Parent)
            if ((Open(at.FullName) ?? Open(Path.Combine(at.FullName, "can-controller-client"))) is { } found) return found;
        return null;
    }

    /// <summary>包含这个机场的配置包：旁边有 can-sector 源码目录时用它（较新），否则用客户端自带的。</summary>
    public string? ProfileFor(string airport)
    {
        for (var at = new DirectoryInfo(NavData); at is not null; at = at.Parent)
            if (ControllerProfile.FindFor(airport, Path.Combine(at.FullName, "can-sector", "Profiles")) is { } found) return found;
        return Profiles is null ? null : ControllerProfile.FindFor(airport, Profiles);
    }
}
