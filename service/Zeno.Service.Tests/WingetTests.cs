using Zeno.Service.Drivers;

namespace Zeno.Service.Tests;

public class WingetTests
{
    [Fact]
    public void InstallerExitCodeMinusOneIsNotReportedAsTimeout()
    {
        var (ok, _, msg) = Winget.Interpret(-1, "NVIDIA App");
        Assert.False(ok);
        Assert.DoesNotContain("tempo limite", msg);
        Assert.Contains("0xFFFFFFFF", msg);

        var timeout = Winget.Interpret(Winget.TimedOut, "NVIDIA App");
        Assert.False(timeout.Ok);
        Assert.Contains("tempo limite", timeout.Message);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(unchecked((int)0x8A150109), true, true)]
    [InlineData(unchecked((int)0x8A15010A), false, true)]
    [InlineData(unchecked((int)0x8A150061), true, false)]
    [InlineData(unchecked((int)0x8A15002B), true, false)]
    [InlineData(unchecked((int)0x8A150107), false, false)]
    public void KnownExitCodes(int code, bool ok, bool reboot)
    {
        var r = Winget.Interpret(code, "Pacote");
        Assert.Equal(ok, r.Ok);
        Assert.Equal(reboot, r.Reboot);
        Assert.False(string.IsNullOrWhiteSpace(r.Message));
    }

    [Fact]
    public void InstallArgsAreSeparateArgumentsWithExactIdAndSource()
    {
        var pkg = Winget.GpuVendorPackages["nvidia"];
        var args = Winget.InstallArgs(pkg);
        Assert.Equal("install", args[0]);
        Assert.Equal(pkg.PackageId, args[args.IndexOf("--id") + 1]);
        Assert.Contains("-e", args);
        Assert.Equal("msstore", args[args.IndexOf("--source") + 1]);
        Assert.All(args, a => Assert.DoesNotContain(" ", a));
    }
}
