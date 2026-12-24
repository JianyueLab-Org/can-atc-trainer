using AtcTrainer.Core.Net;
using AtcTrainer.Core.Settings;

public sealed class SettingsTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("atc-settings").FullName;
    private string PathName => Path.Combine(_directory, "s.json");

    // 用独立的服务名，绝不碰用户真正保存的密码
    public SettingsTests() => CredentialStore.Service = "com.jianyuelab.can-atc-trainer.test." + Guid.NewGuid().ToString("N");

    [Fact]
    public void RoundTripKeepsPasswordOutOfFile()
    {
        var s = AppSettings.Load(PathName);
        Assert.Equal(AppSettings.DefaultFsdHost, s.FsdHost);
        (s.Cid, s.Password, s.RememberPassword, s.IpPreference, s.RealName) = ("990001", "pw-测试", true, IpPreference.IPv6, "张三");
        s.EnabledPlugins.Add("my-plugin");
        s.Save();
        Assert.Null(s.Warning);
        var text = File.ReadAllText(PathName);
        Assert.DoesNotContain("pw-", text);
        Assert.DoesNotContain("\"password\"", text);

        var loaded = AppSettings.Load(PathName);
        Assert.Equal(("990001", "pw-测试", true, IpPreference.IPv6), (loaded.Cid, loaded.Password, loaded.RememberPassword, loaded.IpPreference));
        Assert.Equal(["metric-units", "my-plugin"], loaded.EnabledPlugins);

        loaded.RememberPassword = false;
        loaded.Save();
        Assert.Null(CredentialStore.Read());
        Assert.Equal("pw-测试", loaded.Password); // 本次运行里还能用
        Assert.Equal("", AppSettings.Load(PathName).Password);
    }

    [Fact]
    public void NotRememberedByDefault()
    {
        var s = AppSettings.Load(PathName);
        s.Password = "pw";
        s.Save();
        Assert.False(s.RememberPassword);
        Assert.Null(CredentialStore.Read());
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"fsd_host":null,"fsd_port":99999,"enabled_plugins":null,"ip_preference":"weird"}""")]
    [InlineData("null")]
    public void BrokenFileFallsBack(string content)
    {
        File.WriteAllText(PathName, content);
        var s = AppSettings.Load(PathName);
        Assert.Equal((AppSettings.DefaultFsdHost, 6809, IpPreference.Auto), (s.FsdHost, s.FsdPort, s.IpPreference));
        Assert.Equal(["metric-units"], s.EnabledPlugins); // 自带插件默认启用
    }

    [Fact]
    public void SaveFailureGoesToWarning()
    {
        var blocker = Path.Combine(_directory, "file");
        File.WriteAllText(blocker, "");
        var s = AppSettings.Load(Path.Combine(blocker, "s.json")); // 上级是文件，写不进去
        s.Save();
        Assert.NotNull(s.Warning);
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, false)]
    [InlineData("""{"show_server_endpoints":true}""", false, true)]
    [InlineData("""{"show_server_endpoints":false}""", true, false)]
    [InlineData("{ bad", true, false)]
    public void DebugFileOverridesBuildDefault(string? json, bool buildDefault, bool expected)
    {
        if (json is not null) File.WriteAllText(Path.Combine(_directory, DebugOptions.FileName), json);
        Assert.Equal(expected, DebugOptions.Load(_directory, buildDefault).ShowServerEndpoints);
    }

    public void Dispose()
    {
        try { CredentialStore.Save(null); } catch (IOException) { }
        CredentialStore.Service = CredentialStore.DefaultService;
        Directory.Delete(_directory, true);
    }
}
