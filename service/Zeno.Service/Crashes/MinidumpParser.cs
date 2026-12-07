using System.Buffers.Binary;

namespace Zeno.Service.Crashes;

public sealed record MinidumpInfo(uint BugCheckCode, ulong[] Parameters, bool Is64Bit, uint MajorVersion, uint MinorVersion);

/// <summary>
/// Lê o cabeçalho de dumps de kernel do Windows (minidumps em C:\Windows\Minidump).
///
/// DUMP_HEADER64 (wdbgexts.h), little-endian:
///   0x00 ULONG   Signature            = "PAGE"
///   0x04 ULONG   ValidDump            = "DU64"
///   0x08 ULONG   MajorVersion
///   0x0C ULONG   MinorVersion
///   0x10 ULONG64 DirectoryTableBase
///   0x18 ULONG64 PfnDataBase
///   0x20 ULONG64 PsLoadedModuleList
///   0x28 ULONG64 PsActiveProcessHead
///   0x30 ULONG   MachineImageType
///   0x34 ULONG   NumberProcessors
///   0x38 ULONG   BugCheckCode
///   0x3C (4 bytes de alinhamento)
///   0x40 ULONG64 BugCheckParameter1
///   0x48 ULONG64 BugCheckParameter2
///   0x50 ULONG64 BugCheckParameter3
///   0x58 ULONG64 BugCheckParameter4
///
/// DUMP_HEADER32 ("PAGE" + "DUMP"), para sistemas 32 bits:
///   0x20 MachineImageType, 0x24 NumberProcessors, 0x28 BugCheckCode, 0x2C..0x38 quatro parâmetros ULONG.
/// </summary>
public static class MinidumpParser
{
    public const uint SignaturePage = 0x45474150; // "PAGE"
    public const uint ValidDump64 = 0x34365544;   // "DU64"
    public const uint ValidDump32 = 0x504D5544;   // "DUMP"

    public const int MinHeaderSize = 0x60;

    public static MinidumpInfo? Parse(ReadOnlySpan<byte> header)
    {
        if (header.Length < 0x3C) return null;
        uint sig = BinaryPrimitives.ReadUInt32LittleEndian(header);
        uint valid = BinaryPrimitives.ReadUInt32LittleEndian(header[4..]);
        if (sig != SignaturePage) return null;
        uint major = BinaryPrimitives.ReadUInt32LittleEndian(header[8..]);
        uint minor = BinaryPrimitives.ReadUInt32LittleEndian(header[12..]);

        if (valid == ValidDump64)
        {
            if (header.Length < MinHeaderSize) return null;
            uint code = BinaryPrimitives.ReadUInt32LittleEndian(header[0x38..]);
            var p = new ulong[4];
            for (int i = 0; i < 4; i++) p[i] = BinaryPrimitives.ReadUInt64LittleEndian(header[(0x40 + i * 8)..]);
            return new MinidumpInfo(code, p, true, major, minor);
        }
        if (valid == ValidDump32)
        {
            uint code = BinaryPrimitives.ReadUInt32LittleEndian(header[0x28..]);
            var p = new ulong[4];
            for (int i = 0; i < 4; i++) p[i] = BinaryPrimitives.ReadUInt32LittleEndian(header[(0x2C + i * 4)..]);
            return new MinidumpInfo(code, p, false, major, minor);
        }
        return null;
    }

    public static MinidumpInfo? ParseFile(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> buf = stackalloc byte[MinHeaderSize];
        int read = fs.ReadAtLeast(buf, MinHeaderSize, throwOnEndOfStream: false);
        return Parse(buf[..read]);
    }

    public static string FormatParams(MinidumpInfo info) =>
        string.Join(", ", info.Parameters.Select(p => info.Is64Bit ? $"0x{p:X16}" : $"0x{p:X8}"));
}
