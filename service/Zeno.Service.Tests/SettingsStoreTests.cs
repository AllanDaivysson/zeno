using System.Text.Json;
using Zeno.Service.Data;
using Zeno.Service.Protocol;

namespace Zeno.Service.Tests;

public sealed class SettingsStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "zeno-settings-" + Guid.NewGuid().ToString("N"));

    public SettingsStoreTests()
    {
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        Directory.Delete(_dir, true);
    }

    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void DefaultsMatchSpec()
    {
        var s = new SettingsStore(_dir).Get();
        Assert.True(s.Alerts.Enabled);
        Assert.Equal(90, s.Alerts.CpuTempLimit);
        Assert.Equal(85, s.Alerts.GpuTempLimit);
        Assert.True(s.HistoryEnabled);
        Assert.Equal("Shift+F10", s.Overlay.Hotkey);
        Assert.False(s.AiKeySet);
    }

    [Fact]
    public void PartialUpdateKeepsOtherFieldsAndPersists()
    {
        var store = new SettingsStore(_dir);
        store.Apply(J("{\"alerts\":{\"cpuTempLimit\":80},\"overlay\":{\"position\":\"bottom-right\",\"items\":[\"fps\",\"vram\"]}}"));
        var reloaded = new SettingsStore(_dir).Get();
        Assert.Equal(80, reloaded.Alerts.CpuTempLimit);
        Assert.Equal(85, reloaded.Alerts.GpuTempLimit);
        Assert.Equal("bottom-right", reloaded.Overlay.Position);
        Assert.Equal(new[] { "fps", "vram" }, reloaded.Overlay.Items);
        Assert.Equal("Shift+F10", reloaded.Overlay.Hotkey);
    }

    [Fact]
    public void AiKeyIsEncryptedAndNeverReturned()
    {
        var store = new SettingsStore(_dir);
        var s = store.Apply(J("{\"aiKey\":\"sk-ant-test-123\"}"));
        Assert.True(s.AiKeySet);
        Assert.Equal("sk-ant-test-123", store.GetAiKey());
        var bytes = File.ReadAllBytes(Path.Combine(_dir, "aikey.bin"));
        Assert.DoesNotContain("sk-ant", System.Text.Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain("sk-ant", File.ReadAllText(Path.Combine(_dir, "settings.json")));
        Assert.DoesNotContain("sk-ant", Json.Serialize(store.Get()));

        var cleared = store.Apply(J("{\"aiKey\":\"\"}"));
        Assert.False(cleared.AiKeySet);
        Assert.Null(store.GetAiKey());
    }

    [Theory]
    [InlineData("{\"theme\":\"roxo\"}")]
    [InlineData("{\"alerts\":{\"cpuTempLimit\":500}}")]
    [InlineData("{\"overlay\":{\"items\":[\"fps\",\"xyz\"]}}")]
    [InlineData("{\"overlay\":{\"position\":\"center\"}}")]
    [InlineData("{\"historyEnabled\":\"sim\"}")]
    public void InvalidValuesAreRejected(string json)
    {
        var store = new SettingsStore(_dir);
        var ex = Assert.Throws<ServiceException>(() => store.Apply(J(json)));
        Assert.Equal("invalid_params", ex.Code);
    }
}
