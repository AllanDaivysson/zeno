using Zeno.Service.Games;

namespace Zeno.Service.Tests;

public class PresentMonCsvTests
{
    // Cabeçalho e linha reais do PresentMon 2.6.1 (--output_stdout, métricas v2 padrão), capturados nesta máquina.
    private const string HeaderV2 = "﻿Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,TimeInMs,MsBetweenSimulationStart,MsBetweenPresents,MsBetweenDisplayChange,MsInPresentAPI,MsRenderPresentLatency,MsUntilDisplayed,CPUStartTimeInMs,MsBetweenAppStart,MsCPUBusy,MsCPUWait,MsGPULatency,MsGPUTime,MsGPUBusy,MsGPUWait,MsAnimationError,AnimationTime,MsFlipDelay,MsAllInputToPhotonLatency,MsClickToPhotonLatency";
    private const string RowV2 = "RocketLeague.exe,24012,0x2151E83CE10,DXGI,0,0,1,Hardware: Independent Flip,15.2090,NA,7.85110000000000,10.12500000000000,0.20360000000000,13.14460000000000,13.1446,7.4813,7.9313,7.7277,0.2036,10.7473,10.1250,10.1250,0.0000,-7.7128,7.4813,NA,14.1517,NA";

    [Fact]
    public void ParsesRealV2HeaderAndRow()
    {
        var p = new PresentMonCsv();
        Assert.False(p.HasHeader);
        Assert.Null(p.ParseRow(RowV2)); // sem cabeçalho ainda
        Assert.True(p.TryParseHeader(HeaderV2));
        var row = p.ParseRow(RowV2);
        Assert.NotNull(row);
        Assert.Equal("RocketLeague.exe", row!.Value.Application);
        Assert.Equal(24012, row.Value.ProcessId);
        Assert.Equal(7.8511, row.Value.MsBetweenPresents, 6);
        Assert.Equal(10.125, row.Value.MsBetweenDisplayChange!.Value, 6);
        Assert.Equal(7.4813, row.Value.TimeMs, 6); // CPUStartTimeInMs tem prioridade sobre TimeInMs
    }

    [Fact]
    public void HandlesNaDisplayChange()
    {
        var p = new PresentMonCsv();
        p.TryParseHeader(HeaderV2);
        var na = RowV2.Replace("7.85110000000000,10.12500000000000", "7.85110000000000,NA");
        var row = p.ParseRow(na);
        Assert.NotNull(row);
        Assert.Null(row!.Value.MsBetweenDisplayChange);
    }

    [Theory]
    [InlineData("")]
    [InlineData("RocketLeague.exe,abc")]
    [InlineData("RocketLeague.exe,notapid,0x0,DXGI,0,0,1,Mode,1,NA,7.8,10,0.2,13,13,7.4,7.9,7.7,0.2,10,10,10,0,0,7,NA,14,NA")]
    public void RejectsMalformedRows(string line)
    {
        var p = new PresentMonCsv();
        p.TryParseHeader(HeaderV2);
        Assert.Null(p.ParseRow(line));
    }

    [Fact]
    public void RejectsZeroOrNaFrameTime()
    {
        var p = new PresentMonCsv();
        p.TryParseHeader(HeaderV2);
        Assert.Null(p.ParseRow(RowV2.Replace("7.85110000000000,", "NA,")));
        Assert.Null(p.ParseRow(RowV2.Replace("7.85110000000000,", "0,")));
    }

    [Fact]
    public void ParsesV1Format()
    {
        var p = new PresentMonCsv();
        Assert.True(p.TryParseHeader("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,TimeInSeconds,MsBetweenPresents,MsBetweenDisplayChange,MsInPresentAPI"));
        var row = p.ParseRow("game.exe,1234,0x1,DXGI,0,0,1,Hardware: Independent Flip,1.500,16.667,16.700,0.1");
        Assert.NotNull(row);
        Assert.Equal(1500, row!.Value.TimeMs, 6);
        Assert.Equal(16.667, row.Value.MsBetweenPresents, 6);
    }

    [Fact]
    public void RejectsUnrelatedHeader()
    {
        var p = new PresentMonCsv();
        Assert.False(p.TryParseHeader("warning: PresentMon requires elevated privilege"));
        Assert.False(p.HasHeader);
    }
    [Fact]
    public void ProcessNameWithCommaDoesNotShiftColumns()
    {
        var p = new PresentMonCsv();
        p.TryParseHeader(HeaderV2);
        var row = p.ParseRow(RowV2.Replace("RocketLeague.exe", "Jogo, O Retorno.exe"));
        Assert.NotNull(row);
        Assert.Equal("Jogo, O Retorno.exe", row!.Value.Application);
        Assert.Equal(24012, row.Value.ProcessId);
        Assert.Equal(7.8511, row.Value.MsBetweenPresents, 6);
        Assert.Equal(7.4813, row.Value.TimeMs, 6);
    }
}
