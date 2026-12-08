using Microsoft.Win32;

namespace Zeno.Service.Util;

/// <summary>Valor de registro capturado para desfazer (inclusive "não existia").</summary>
public sealed record RegSnap(string Hive, string Path, string Name, bool Exists, string? Kind, string? Text, long? Number, byte[]? Bytes, bool Wow64_32 = false)
{
    private static RegistryKey Base(string hive, bool wow32) => RegistryKey.OpenBaseKey(
        hive switch { "HKLM" => RegistryHive.LocalMachine, "HKCU" => RegistryHive.CurrentUser, _ => throw new ArgumentException("hive: " + hive) },
        wow32 ? RegistryView.Registry32 : RegistryView.Registry64);

    public static RegSnap Capture(string hive, string path, string name, bool wow32 = false)
    {
        using var b = Base(hive, wow32);
        using var k = b.OpenSubKey(path);
        var v = k?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
        if (k == null || v == null) return new RegSnap(hive, path, name, false, null, null, null, null, wow32);
        var kind = k.GetValueKind(name);
        return kind switch
        {
            RegistryValueKind.DWord => new RegSnap(hive, path, name, true, "dword", null, Convert.ToInt64((int)v) & 0xFFFFFFFF, null, wow32),
            RegistryValueKind.QWord => new RegSnap(hive, path, name, true, "qword", null, (long)v, null, wow32),
            RegistryValueKind.Binary => new RegSnap(hive, path, name, true, "binary", null, null, (byte[])v, wow32),
            RegistryValueKind.ExpandString => new RegSnap(hive, path, name, true, "expand", v.ToString(), null, null, wow32),
            RegistryValueKind.MultiString => new RegSnap(hive, path, name, true, "multi", string.Join("\0", (string[])v), null, null, wow32),
            _ => new RegSnap(hive, path, name, true, "string", v.ToString(), null, null, wow32),
        };
    }

    /// <summary>Volta o valor ao estado capturado (apaga se não existia).</summary>
    public void Restore()
    {
        using var b = Base(Hive, Wow64_32);
        if (!Exists)
        {
            using var k0 = b.OpenSubKey(Path, writable: true);
            k0?.DeleteValue(Name, throwOnMissingValue: false);
            return;
        }
        using var k = b.CreateSubKey(Path, writable: true);
        switch (Kind)
        {
            case "dword": k.SetValue(Name, unchecked((int)(Number ?? 0)), RegistryValueKind.DWord); break;
            case "qword": k.SetValue(Name, Number ?? 0, RegistryValueKind.QWord); break;
            case "binary": k.SetValue(Name, Bytes ?? Array.Empty<byte>(), RegistryValueKind.Binary); break;
            case "expand": k.SetValue(Name, Text ?? "", RegistryValueKind.ExpandString); break;
            case "multi": k.SetValue(Name, (Text ?? "").Split('\0'), RegistryValueKind.MultiString); break;
            default: k.SetValue(Name, Text ?? "", RegistryValueKind.String); break;
        }
    }

    public static void SetDword(string hive, string path, string name, int value, bool wow32 = false)
    {
        using var b = Base(hive, wow32);
        using var k = b.CreateSubKey(path, writable: true);
        k.SetValue(name, value, RegistryValueKind.DWord);
    }

    public static int? GetDword(string hive, string path, string name, bool wow32 = false)
    {
        using var b = Base(hive, wow32);
        using var k = b.OpenSubKey(path);
        return k?.GetValue(name) is int i ? i : null;
    }
}
