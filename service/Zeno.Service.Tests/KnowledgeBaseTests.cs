using Zeno.Service.Crashes;

namespace Zeno.Service.Tests;

public class KnowledgeBaseTests
{
    /// <summary>Códigos exigidos pelo SPEC.</summary>
    public static readonly uint[] RequiredCodes =
    {
        0x0A, 0x1A, 0x1E, 0x3B, 0x50, 0x7E, 0x9F, 0xA0, 0xC2, 0xD1, 0xEF, 0x101, 0x116, 0x117, 0x124, 0x133, 0x139, 0x154,
        0x19, 0x7F, 0xBE, 0xFC, 0x1000007E, 0x1000008E,
    };

    public static IEnumerable<object[]> AllKnownCodes() => KnowledgeBase.KnownBugCheckCodes.Select(c => new object[] { c });

    private static void AssertComplete(KbEntry e)
    {
        Assert.False(string.IsNullOrWhiteSpace(e.Name));
        Assert.False(string.IsNullOrWhiteSpace(e.ShortTitle));
        Assert.False(string.IsNullOrWhiteSpace(e.Summary));
        Assert.NotEmpty(e.Causes);
        Assert.NotEmpty(e.Solutions);
        Assert.All(e.Causes, c => Assert.False(string.IsNullOrWhiteSpace(c)));
        Assert.All(e.Solutions, s => Assert.False(string.IsNullOrWhiteSpace(s)));
    }

    [Fact]
    public void AllRequiredCodesArePresent()
    {
        foreach (var c in RequiredCodes)
            Assert.Contains(c, KnowledgeBase.KnownBugCheckCodes);
    }

    [Theory]
    [MemberData(nameof(AllKnownCodes))]
    public void EveryKnownCodeHasSummaryCausesAndSolutions(uint code)
    {
        var e = KnowledgeBase.ForBugCheck(code);
        AssertComplete(e);
        Assert.DoesNotContain("BUGCHECK", e.Name); // não caiu no genérico
    }

    [Fact]
    public void UnknownCodeGetsGenericButCompleteEntry()
    {
        var e = KnowledgeBase.ForBugCheck(0x0000DEAD);
        AssertComplete(e);
        Assert.Contains("0x0000DEAD", e.Summary);
    }

    [Fact]
    public void RulesAreComplete()
    {
        AssertComplete(KnowledgeBase.KernelPowerNoBugcheck);
        AssertComplete(KnowledgeBase.UnexpectedShutdown);
        AssertComplete(KnowledgeBase.Tdr);
        foreach (var id in new[] { 17, 18, 19, 47 }) AssertComplete(KnowledgeBase.Whea(id));
        foreach (var lk in new[] { "141", "117", "1a8", "144", "193", "abc" }) AssertComplete(KnowledgeBase.LiveKernel(lk));
        AssertComplete(KnowledgeBase.AppHang("game.exe"));
        AssertComplete(KnowledgeBase.AppCrash("game.exe", "game.exe", "c0000005"));
        AssertComplete(KnowledgeBase.AppCrash("game.exe", "ntdll.dll", "c0000374"));
        AssertComplete(KnowledgeBase.AppCrash("game.exe", "plugin.dll", null));
        AssertComplete(KnowledgeBase.AppCrash("game.exe", null, null));
    }

    [Fact]
    public void KernelPower41MentionsPowerSupplyAndTemperature()
    {
        var e = KnowledgeBase.KernelPowerNoBugcheck;
        Assert.Contains(e.Causes, c => c.Contains("Fonte", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(e.Causes, c => c.Contains("Superaquecimento", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("amdxx64.dll")]
    [InlineData("atidxx64.dll")]
    [InlineData("nvwgf2umx.dll")]
    [InlineData("igd10iumd64.dll")]
    [InlineData("AMDKMDAG.SYS")]
    public void AppCrashInGpuDriverModuleSuggestsDriverUpdate(string module)
    {
        Assert.True(KnowledgeBase.IsGpuDriverModule(module));
        var e = KnowledgeBase.AppCrash("Cyberpunk2077.exe", module, "c0000005");
        Assert.Contains("driver de vídeo", e.Summary);
        Assert.Contains(e.Solutions, s => s.Contains("Atualize o driver de vídeo"));
    }

    [Fact]
    public void AppCrashDescribesExceptionCode()
    {
        var e = KnowledgeBase.AppCrash("app.exe", "app.exe", "0xc0000005");
        Assert.Contains("violação de acesso", e.Summary);
        Assert.False(KnowledgeBase.IsGpuDriverModule("app.exe"));
    }

    [Theory]
    [InlineData("0x0000009f", 0x9Fu)]
    [InlineData("1000007E", 0x1000007Eu)]
    [InlineData(" 0xC0000005 ", 0xC0000005u)]
    public void ParsesHexCodes(string s, uint expected)
    {
        Assert.True(KnowledgeBase.TryParseCode(s, out var c));
        Assert.Equal(expected, c);
    }

    [Fact]
    public void GpuLiveKernelCodesAreDetected()
    {
        Assert.True(KnowledgeBase.IsGpuLiveKernel("141"));
        Assert.True(KnowledgeBase.IsGpuLiveKernel("0117"));
        Assert.False(KnowledgeBase.IsGpuLiveKernel("144"));
    }
}
