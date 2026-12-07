using Zeno.Service.Crashes;

namespace Zeno.Service.Tests;

public class CrashGroupingTests
{
    private static readonly DateTime Boot = new(2026, 12, 6, 6, 42, 55, DateTimeKind.Utc);

    private static RawEvent Kp41(long rec, DateTime t, uint bugcheck = 0) =>
        new("System", "Microsoft-Windows-Kernel-Power", 41, rec, t,
            new object?[] { bugcheck, (ulong)(bugcheck == 0 ? 0 : 0xFFFF_E50C_0000_0000), 0UL, 0UL, 0UL, 0u, 0UL, 0u, 0u, false }, "O sistema foi reinicializado sem ser desligado corretamente.");

    /// <summary>6008 com os dois SYSTEMTIME (local e UTC) na propriedade 7, como no evento real.</summary>
    private static RawEvent Ev6008(long rec, DateTime t, DateTime shutdownUtc)
    {
        static byte[] St(DateTime d)
        {
            var b = new byte[16];
            ushort[] f = { (ushort)d.Year, (ushort)d.Month, (ushort)d.DayOfWeek, (ushort)d.Day, (ushort)d.Hour, (ushort)d.Minute, (ushort)d.Second, (ushort)d.Millisecond };
            for (int i = 0; i < 8; i++) BitConverter.GetBytes(f[i]).CopyTo(b, i * 2);
            return b;
        }
        var data = St(shutdownUtc.AddHours(-3)).Concat(St(shutdownUtc)).Concat(new byte[32]).ToArray();
        return new RawEvent("System", "EventLog", 6008, rec, t, new object?[] { "03:29:30", "06/12/2026", "", "", "9", "", "", data }, "O desligamento anterior foi inesperado.");
    }

    [Fact]
    public void Groups41And6008OfSameBootIntoOneEvent()
    {
        var shutdown = Boot.AddMinutes(-13);
        var events = CrashService.Build(new[] { Kp41(100, Boot), Ev6008(99, Boot.AddSeconds(7), shutdown) }, Array.Empty<RawDump>());
        var e = Assert.Single(events);
        Assert.Equal("unexpected_shutdown", e.Kind);
        Assert.Equal("critical", e.Severity);
        Assert.Equal("sys-100", e.Id);
        Assert.Equal(shutdown, e.TimeUtc); // horário real do desligamento, vindo do 6008
        Assert.Contains("System/41", e.Source);
        Assert.Contains("System/6008", e.Source);
        Assert.NotEmpty(e.Causes);
        Assert.NotEmpty(e.Solutions);
    }

    [Fact]
    public void Kp41WithBugcheckBecomesBsodWithCode()
    {
        var events = CrashService.Build(new[] { Kp41(200, Boot, 340) }, Array.Empty<RawDump>());
        var e = Assert.Single(events);
        Assert.Equal("bsod", e.Kind);
        Assert.Equal("0x00000154", e.Code);
        Assert.Equal("Tela azul: UNEXPECTED_STORE_EXCEPTION", e.Title);
    }

    [Fact]
    public void BugCheck1001MergesWithMinidumpAnd41()
    {
        var bug = new RawEvent("System", "Microsoft-Windows-WER-SystemErrorReporting", 1001, 300, Boot.AddSeconds(40),
            new object?[] { "0x00000116 (0xffffb00c1a2b3c40, 0xfffff80321d4e010, 0xffffffffc000009a, 0x0000000000000004)", @"C:\Windows\Minidump\120626-9875-01.dmp", "abc" },
            "O computador foi reinicializado após uma verificação de erros.");
        var dump = new RawDump(@"C:\Windows\Minidump\120626-9875-01.dmp", Boot.AddSeconds(30),
            new MinidumpInfo(0x116, new ulong[] { 1, 2, 3, 4 }, true, 15, 26100), null);
        var events = CrashService.Build(new[] { Kp41(301, Boot, 0x116), bug, Ev6008(299, Boot.AddSeconds(5), Boot.AddMinutes(-2)) }, new[] { dump });
        var e = Assert.Single(events);
        Assert.Equal("bsod", e.Kind);
        Assert.Equal("0x00000116", e.Code);
        Assert.Equal("sys-300", e.Id);
        Assert.Contains("Minidump", e.Source);
        Assert.Contains("System/1001", e.Source);
        Assert.Contains("System/41", e.Source);
        Assert.Equal(Boot.AddMinutes(-2), e.TimeUtc);
    }

    [Fact]
    public void MinidumpWithoutEventIsReportedAndFarEventsStaySeparate()
    {
        var dump = new RawDump(@"C:\Windows\Minidump\010126-1-01.dmp", Boot.AddDays(-3), new MinidumpInfo(0x133, new ulong[4], true, 15, 1), null);
        var events = CrashService.Build(new[] { Kp41(400, Boot) }, new[] { dump });
        Assert.Equal(2, events.Count);
        Assert.Equal("unexpected_shutdown", events[0].Kind); // mais recente primeiro
        Assert.Equal("bsod", events[1].Kind);
        Assert.Equal("0x00000133", events[1].Code);
        Assert.Equal("dmp-010126-1-01", events[1].Id);
    }

    [Fact]
    public void AppCrashTdrWheaAndLiveKernelAreMapped()
    {
        var raw = new[]
        {
            new RawEvent("Application", "Application Error", 1000, 1, Boot,
                new object?[] { "game.exe", "1.0", "abc", "amdxx64.dll", "32.0", "def", "c0000005", "0000000000123456", "1f2c" }, null),
            new RawEvent("Application", "Application Hang", 1002, 2, Boot.AddMinutes(1), new object?[] { "editor.exe", "2.0" }, null),
            new RawEvent("System", "Display", 4101, 3, Boot.AddMinutes(2), new object?[] { "amdkmdag", "" }, null),
            new RawEvent("System", "Microsoft-Windows-WHEA-Logger", 19, 4, Boot.AddMinutes(3), Array.Empty<object?>(), null),
            new RawEvent("Application", "Windows Error Reporting", 1001, 5, Boot.AddMinutes(4),
                new object?[] { "0", "5", "LiveKernelEvent", "Não disponível", "0", "141", "ffffb00c", "", "", "" }, null),
            new RawEvent("Application", "Windows Error Reporting", 1001, 6, Boot.AddMinutes(5),
                new object?[] { "0", "5", "APPCRASH", "Não disponível", "0", "game.exe" }, null),
        };
        var events = CrashService.Build(raw, Array.Empty<RawDump>());
        Assert.Equal(5, events.Count); // o WER APPCRASH é ignorado (já vem pelo 1000)
        var app = events.Single(e => e.Kind == "app_crash");
        Assert.Equal("amdxx64.dll", app.Module);
        Assert.Equal("0xC0000005", app.Code);
        Assert.Contains(app.Solutions, s => s.Contains("driver de vídeo"));
        Assert.Equal("info", events.Single(e => e.Kind == "app_hang").Severity);
        Assert.Equal("amdkmdag.sys", events.Single(e => e.Id == "sys-3").Module);
        Assert.Equal("hardware_error", events.Single(e => e.Id == "sys-4").Kind);
        var lk = events.Single(e => e.Id == "app-5");
        Assert.Equal("gpu_driver_reset", lk.Kind);
        Assert.Equal("0x00000141", lk.Code);
    }

    [Theory]
    [InlineData("Application", "Application Error", 1000, true)]
    [InlineData("System", "Microsoft-Windows-WindowsUpdateClient", 19, false)]
    [InlineData("System", "TPM", 18, false)]
    [InlineData("System", "Microsoft-Windows-WHEA-Logger", 18, true)]
    [InlineData("System", "Microsoft-Windows-Kernel-Power", 41, true)]
    public void FiltersByProvider(string log, string provider, int id, bool expected)
    {
        Assert.Equal(expected, CrashService.IsRelevant(log, provider, id));
    }
    private sealed class CountingSink : Zeno.Service.Protocol.IMessageSink
    {
        public readonly List<object> Messages = new();
        public void Send(object message) { lock (Messages) Messages.Add(message); }
    }

    [Fact]
    public void LateBugCheck1001DoesNotRenotifySameCrashAndOldIdStillResolves()
    {
        var sink = new CountingSink();
        var svc = new CrashService(sink, null);
        // No boot: 41 (com bugcheck) + 6008 chegam primeiro.
        var early = CrashService.Build(new[] { Kp41(301, Boot, 0x116), Ev6008(299, Boot.AddSeconds(5), Boot.AddMinutes(-2)) }, Array.Empty<RawDump>());
        var first = Assert.Single(early);
        Assert.True(svc.NotifyOnce(first));
        Assert.Equal("sys-301", first.Id);

        // Minutos depois, o WER grava o 1001 do mesmo crash: o id do evento agrupado passa a ser o do 1001.
        var bug = new RawEvent("System", "Microsoft-Windows-WER-SystemErrorReporting", 1001, 310, Boot.AddMinutes(3),
            new object?[] { "0x00000116 (0x1, 0x2, 0x3, 0x4)", "", "abc" }, null);
        var later = Assert.Single(CrashService.Build(new[] { Kp41(301, Boot, 0x116), Ev6008(299, Boot.AddSeconds(5), Boot.AddMinutes(-2)), bug }, Array.Empty<RawDump>()));
        Assert.Equal("sys-310", later.Id);
        Assert.False(svc.NotifyOnce(later));
        Assert.Single(sink.Messages);

        // O app guardou o id antigo (da notificação): explainAi ainda encontra o evento.
        var found = svc.Find("sys-301");
        Assert.NotNull(found);
        Assert.Equal("sys-310", found!.Id);
    }
}
