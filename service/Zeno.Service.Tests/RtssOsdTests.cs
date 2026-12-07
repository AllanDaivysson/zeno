using System.IO.MemoryMappedFiles;
using System.Text;
using Zeno.Service.Games;

namespace Zeno.Service.Tests;

/// <summary>Simula a memória compartilhada do RTSS (layout v2 do SDK) com um nome único e verifica a escrita do OSD.</summary>
public class RtssOsdTests
{
    private const int HeaderSize = 0x100;
    private const int EntrySize = 0x200 + 4096; // szOSD + szOSDOwner + szOSDEx
    private const int Slots = 8;

    private static MemoryMappedFile CreateFake(string name, uint version, out MemoryMappedViewAccessor view)
    {
        long size = HeaderSize + (long)EntrySize * Slots;
        var mmf = MemoryMappedFile.CreateNew(name, size);
        view = mmf.CreateViewAccessor();
        view.Write(0x00, 0x52545353u);       // 'RTSS'
        view.Write(0x04, version);
        view.Write(0x14, (uint)EntrySize);    // dwOSDEntrySize
        view.Write(0x18, (uint)HeaderSize);   // dwOSDArrOffset
        view.Write(0x1C, (uint)Slots);        // dwOSDArrSize
        view.Write(0x20, 0u);                 // dwOSDFrame
        view.Write(0x24, 0);                  // dwBusy
        return mmf;
    }

    private static string ReadStr(MemoryMappedViewAccessor v, long off, int max)
    {
        var b = new byte[max];
        v.ReadArray(off, b, 0, max);
        int n = Array.IndexOf(b, (byte)0);
        return Encoding.Latin1.GetString(b, 0, n < 0 ? max : n);
    }

    private static long Slot(int i) => HeaderSize + (long)i * EntrySize;

    [Fact]
    public void WritesExtendedTextIntoFirstFreeSlotAfterReservedSlotZero()
    {
        var name = "ZenoTestRTSS_" + Guid.NewGuid().ToString("N");
        using var mmf = CreateFake(name, 0x0002000E, out var view);
        using (view)
        {
            // Slot 1 já pertence a outro cliente.
            var other = Encoding.ASCII.GetBytes("OutroApp\0");
            view.WriteArray(Slot(1) + 0x100, other, 0, other.Length);

            Assert.True(RtssOsd.UpdateOsd("FPS 144\nCPU 40% 65°C", name));
            Assert.Equal("", ReadStr(view, Slot(0) + 0x100, 256));
            Assert.Equal("OutroApp", ReadStr(view, Slot(1) + 0x100, 256));
            Assert.Equal("Zeno", ReadStr(view, Slot(2) + 0x100, 256));
            Assert.Equal("FPS 144\nCPU 40% 65°C", ReadStr(view, Slot(2) + 0x200, 4096));
            Assert.Equal(1u, view.ReadUInt32(0x20));
            Assert.Equal(0, view.ReadInt32(0x24)); // lock liberado

            // Segunda escrita reutiliza o mesmo slot.
            Assert.True(RtssOsd.UpdateOsd("FPS 60", name));
            Assert.Equal("FPS 60", ReadStr(view, Slot(2) + 0x200, 4096));
            Assert.Equal("", ReadStr(view, Slot(3) + 0x100, 256));
            Assert.Equal(2u, view.ReadUInt32(0x20));

            RtssOsd.ReleaseOsd(name);
            Assert.Equal("", ReadStr(view, Slot(2) + 0x100, 256));
            Assert.Equal("", ReadStr(view, Slot(2) + 0x200, 4096));
            Assert.Equal("OutroApp", ReadStr(view, Slot(1) + 0x100, 256));
        }
    }

    [Fact]
    public void OldVersionUsesShortSlotAndSkipsWhenBusy()
    {
        var name = "ZenoTestRTSS_" + Guid.NewGuid().ToString("N");
        using var mmf = CreateFake(name, 0x00020005, out var view);
        using (view)
        {
            Assert.True(RtssOsd.UpdateOsd(new string('a', 400), name));
            Assert.Equal(255, ReadStr(view, Slot(1), 256).Length); // szOSD[256] truncado
        }

        var name2 = "ZenoTestRTSS_" + Guid.NewGuid().ToString("N");
        using var mmf2 = CreateFake(name2, 0x0002000E, out var view2);
        using (view2)
        {
            view2.Write(0x24, 1); // renderizador segurando o lock
            Assert.True(RtssOsd.UpdateOsd("FPS 1", name2));
            Assert.Equal("", ReadStr(view2, Slot(1) + 0x200, 4096));
            Assert.Equal(1, view2.ReadInt32(0x24));
        }
    }

    [Fact]
    public void ReturnsFalseWhenMemoryMissingOrInvalid()
    {
        Assert.False(RtssOsd.UpdateOsd("x", "ZenoTestRTSS_missing_" + Guid.NewGuid().ToString("N")));
        var name = "ZenoTestRTSS_" + Guid.NewGuid().ToString("N");
        using var mmf = CreateFake(name, 0x0002000E, out var view);
        using (view)
        {
            view.Write(0x00, 0xDEADu);
            Assert.False(RtssOsd.UpdateOsd("x", name));
        }
    }
}
