using System.Runtime.InteropServices;
using Zeno.Service.Protocol;

namespace Zeno.Service.Util;

/// <summary>Planos de energia pela API powrprof (sem parse da saída localizada do powercfg).</summary>
public static partial class PowerPlans
{
    public static readonly Guid Balanced = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    public static readonly Guid HighPerformance = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");
    public static readonly Guid UltimateTemplate = new("e9a42b02-d5df-448d-aa00-03f14749eb61");

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerGetActiveScheme(IntPtr root, out IntPtr guid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerSetActiveScheme(IntPtr root, ref Guid guid);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerDuplicateScheme(IntPtr root, ref Guid source, out IntPtr destination);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerEnumerate(IntPtr root, IntPtr schemeGuid, IntPtr subGroup, uint accessFlags, uint index, IntPtr buffer, ref uint size);

    [LibraryImport("powrprof.dll")]
    private static partial uint PowerReadFriendlyName(IntPtr root, ref Guid scheme, IntPtr subGroup, IntPtr setting, IntPtr buffer, ref uint size);

    [LibraryImport("kernel32.dll")]
    private static partial IntPtr LocalFree(IntPtr mem);

    public static Guid Active()
    {
        if (PowerGetActiveScheme(IntPtr.Zero, out var p) != 0) throw new ServiceException("power_failed", "Não foi possível ler o plano de energia ativo.");
        try
        {
            return Marshal.PtrToStructure<Guid>(p);
        }
        finally
        {
            LocalFree(p);
        }
    }

    public static void SetActive(Guid g)
    {
        uint rc = PowerSetActiveScheme(IntPtr.Zero, ref g);
        if (rc != 0)
            throw new ServiceException("power_failed", rc == 2 || rc == 0x490
                ? "Esse plano de energia não existe neste PC (alguns notebooks com Modern Standby só têm o Equilibrado)."
                : $"Não foi possível ativar o plano de energia (código {rc}).");
    }

    public static List<Guid> List()
    {
        var list = new List<Guid>();
        var buf = Marshal.AllocHGlobal(16);
        try
        {
            for (uint i = 0; ; i++)
            {
                uint size = 16;
                if (PowerEnumerate(IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 16 /* ACCESS_SCHEME */, i, buf, ref size) != 0) break;
                list.Add(Marshal.PtrToStructure<Guid>(buf));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
        return list;
    }

    public static string? Name(Guid g)
    {
        uint size = 0;
        PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, ref size);
        if (size == 0) return null;
        var buf = Marshal.AllocHGlobal((int)size);
        try
        {
            return PowerReadFriendlyName(IntPtr.Zero, ref g, IntPtr.Zero, IntPtr.Zero, buf, ref size) == 0 ? Marshal.PtrToStringUni(buf) : null;
        }
        finally
        {
            Marshal.FreeHGlobal(buf);
        }
    }

    public static Guid Duplicate(Guid source)
    {
        uint rc = PowerDuplicateScheme(IntPtr.Zero, ref source, out var p);
        if (rc != 0) throw new ServiceException("power_failed", $"Não foi possível criar o plano Desempenho Máximo (código {rc}).");
        try
        {
            return Marshal.PtrToStructure<Guid>(p);
        }
        finally
        {
            LocalFree(p);
        }
    }
}
