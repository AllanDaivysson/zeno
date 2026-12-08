using Zeno.Service.Hardware;

namespace Zeno.Service.Tests;

public class GpuSensorProcessTests
{
    [Fact]
    public void Linha_com_gpu_e_interpretada()
    {
        var ok = GpuSensorProcess.TryParseLine("{\"name\":\"AMD Radeon RX 5500 XT\",\"loadPct\":42.5,\"tempC\":61,\"hotspotC\":null,\"coreClockMhz\":1845,\"memClockMhz\":875,\"vramUsedMb\":2100,\"vramTotalMb\":8176,\"powerW\":95.2,\"fanRpm\":1200}", out var gpu);
        Assert.True(ok);
        Assert.NotNull(gpu);
        Assert.Equal("AMD Radeon RX 5500 XT", gpu!.Name);
        Assert.Equal(61, gpu.TempC);
        Assert.Null(gpu.HotspotC);
    }

    [Fact]
    public void Linha_null_significa_sem_gpu()
    {
        Assert.True(GpuSensorProcess.TryParseLine("null", out var gpu));
        Assert.Null(gpu);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Fatal error. System.AccessViolationException")]
    [InlineData("{quebrado")]
    public void Lixo_e_ignorado(string line)
    {
        Assert.False(GpuSensorProcess.TryParseLine(line, out _));
    }

    [Fact]
    public void Backoff_dobra_ate_60s()
    {
        Assert.Equal(1, GpuSensorProcess.Backoff(1).TotalSeconds);
        Assert.Equal(2, GpuSensorProcess.Backoff(2).TotalSeconds);
        Assert.Equal(32, GpuSensorProcess.Backoff(6).TotalSeconds);
        Assert.Equal(60, GpuSensorProcess.Backoff(7).TotalSeconds);
        Assert.Equal(60, GpuSensorProcess.Backoff(50).TotalSeconds);
    }
}
