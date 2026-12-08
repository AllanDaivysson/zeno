using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace Zeno.Service.Util;

/// <summary>Verificação de assinatura Authenticode (WinVerifyTrust) e nome do assinante.</summary>
public static partial class Authenticode
{
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        public IntPtr pcwszFilePath;
        public IntPtr hFile;
        public IntPtr pgKnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINTRUST_DATA
    {
        public uint cbStruct;
        public IntPtr pPolicyCallbackData;
        public IntPtr pSIPClientData;
        public uint dwUIChoice;
        public uint fdwRevocationChecks;
        public uint dwUnionChoice;
        public IntPtr pFile;
        public uint dwStateAction;
        public IntPtr hWVTStateData;
        public IntPtr pwszURLReference;
        public uint dwProvFlags;
        public uint dwUIContext;
        public IntPtr pSignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(IntPtr hwnd, ref Guid action, ref WINTRUST_DATA data);

    /// <summary>(válida, assinante). Assinante = CN do certificado de assinatura, ou null.</summary>
    public static (bool Valid, string? Signer) Verify(string path)
    {
        var pathPtr = Marshal.StringToHGlobalUni(path);
        var fileInfo = new WINTRUST_FILE_INFO { cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(), pcwszFilePath = pathPtr };
        var filePtr = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        try
        {
            Marshal.StructureToPtr(fileInfo, filePtr, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = 2, // WTD_UI_NONE
                fdwRevocationChecks = 0,
                dwUnionChoice = 1, // WTD_CHOICE_FILE
                pFile = filePtr,
                dwStateAction = 1, // VERIFY
            };
            var action = ActionGenericVerifyV2;
            int hr = WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            data.dwStateAction = 2; // CLOSE
            WinVerifyTrust(IntPtr.Zero, ref action, ref data);
            return (hr == 0, Signer(path));
        }
        finally
        {
            Marshal.FreeHGlobal(filePtr);
            Marshal.FreeHGlobal(pathPtr);
        }
    }

    public static string? Signer(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return cert.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>Exige assinatura válida de um assinante cujo nome contém um dos termos.</summary>
    public static string Require(string path, string what, params string[] signerContains)
    {
        var (valid, signer) = Verify(path);
        if (!valid)
            throw new Protocol.ServiceException("bad_signature", $"{what}: a assinatura digital do arquivo é inválida ou ausente. O arquivo foi descartado.");
        if (signer == null || !signerContains.Any(s => signer.Contains(s, StringComparison.OrdinalIgnoreCase)))
            throw new Protocol.ServiceException("bad_signature", $"{what}: o arquivo é assinado por \"{signer ?? "desconhecido"}\", não pelo fabricante esperado. O arquivo foi descartado.");
        return signer;
    }
}
