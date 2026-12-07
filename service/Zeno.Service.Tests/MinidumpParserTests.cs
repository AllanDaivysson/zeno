using System.Buffers.Binary;
using System.Text;
using Zeno.Service.Crashes;

namespace Zeno.Service.Tests;

public class MinidumpParserTests
{
    private static byte[] Header64(uint code, ulong p1, ulong p2, ulong p3, ulong p4)
    {
        var b = new byte[0x2000];
        Encoding.ASCII.GetBytes("PAGE").CopyTo(b, 0);
        Encoding.ASCII.GetBytes("DU64").CopyTo(b, 4);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x08), 15);     // MajorVersion
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x0C), 26100);  // MinorVersion (build)
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x30), 0x8664); // MachineImageType
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x34), 6);      // NumberProcessors
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x38), code);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x40), p1);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x48), p2);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x50), p3);
        BinaryPrimitives.WriteUInt64LittleEndian(b.AsSpan(0x58), p4);
        return b;
    }

    [Fact]
    public void Parses64BitHeader()
    {
        var b = Header64(0x0000009F, 0x3, 0xFFFF_C38A_1234_5060, 0xFFFF_F80A_4C2F_7850, 0xFFFF_C38A_2B1E_0010);
        var info = MinidumpParser.Parse(b);
        Assert.NotNull(info);
        Assert.True(info!.Is64Bit);
        Assert.Equal(0x9Fu, info.BugCheckCode);
        Assert.Equal(new ulong[] { 0x3, 0xFFFF_C38A_1234_5060, 0xFFFF_F80A_4C2F_7850, 0xFFFF_C38A_2B1E_0010 }, info.Parameters);
        Assert.Equal(15u, info.MajorVersion);
        Assert.Equal(26100u, info.MinorVersion);
        Assert.Equal("0x0000009F", KnowledgeBase.FormatCode(info.BugCheckCode));
    }

    [Fact]
    public void Parses32BitHeader()
    {
        var b = new byte[0x1000];
        Encoding.ASCII.GetBytes("PAGEDUMP").CopyTo(b, 0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x28), 0x0A);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x2C), 0x11);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x30), 0x2);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x34), 0x0);
        BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(0x38), 0x8051_2345);
        var info = MinidumpParser.Parse(b);
        Assert.NotNull(info);
        Assert.False(info!.Is64Bit);
        Assert.Equal(0x0Au, info.BugCheckCode);
        Assert.Equal(new ulong[] { 0x11, 0x2, 0x0, 0x8051_2345 }, info.Parameters);
    }

    [Theory]
    [InlineData("MDMP")] // minidump de modo usuário, não de kernel
    [InlineData("XXXX")]
    public void RejectsWrongSignature(string sig)
    {
        var b = Header64(0x0A, 0, 0, 0, 0);
        Encoding.ASCII.GetBytes(sig).CopyTo(b, 0);
        Assert.Null(MinidumpParser.Parse(b));
    }

    [Fact]
    public void RejectsUnknownValidDumpAndTruncatedHeader()
    {
        var b = Header64(0x0A, 0, 0, 0, 0);
        Encoding.ASCII.GetBytes("ABCD").CopyTo(b, 4);
        Assert.Null(MinidumpParser.Parse(b));
        Assert.Null(MinidumpParser.Parse(Header64(0x0A, 0, 0, 0, 0).AsSpan(0, 0x50)));
        Assert.Null(MinidumpParser.Parse(ReadOnlySpan<byte>.Empty));
    }

    [Fact]
    public void ParsesFileFromDisk()
    {
        var path = Path.Combine(Path.GetTempPath(), $"zeno-test-{Guid.NewGuid():N}.dmp");
        File.WriteAllBytes(path, Header64(0x1000007E, 0xFFFFFFFFC0000005, 0xFFFFF80012345678, 0xFFFFA00011112222, 0xFFFFA00033334444));
        try
        {
            var info = MinidumpParser.ParseFile(path);
            Assert.NotNull(info);
            Assert.Equal(0x1000007Eu, info!.BugCheckCode);
            Assert.Equal("0xFFFFFFFFC0000005, 0xFFFFF80012345678, 0xFFFFA00011112222, 0xFFFFA00033334444", MinidumpParser.FormatParams(info));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
