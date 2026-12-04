using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;

namespace ServerSoftwareManager.Services;

/// <summary>Prüft die Authenticode-Signatur einer Datei per WinVerifyTrust (eingebettete Signatur).</summary>
public static class Authenticode
{
    private static readonly Guid ActionGenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    private const uint WTD_UI_NONE = 2;
    private const uint WTD_REVOKE_WHOLECHAIN = 1;
    private const uint WTD_CHOICE_FILE = 1;
    private const uint WTD_STATEACTION_VERIFY = 1;
    private const uint WTD_STATEACTION_CLOSE = 2;
    private const uint WTD_REVOKE_NONE = 0;
    private const uint WTD_CACHE_ONLY_URL_RETRIEVAL = 0x1000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WINTRUST_FILE_INFO
    {
        public uint cbStruct;
        [MarshalAs(UnmanagedType.LPWStr)] public string pcwszFilePath;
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

    [DllImport("wintrust.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int WinVerifyTrust(IntPtr hwnd, ref Guid pgActionID, IntPtr pWVTData);

    public sealed record Result(bool Valid, string? Signer, string Message)
    {
        /// <summary>The file carries no signature at all (TRUST_E_NOSIGNATURE). Only then may an unsigned approval apply;
        /// any other failure (revoked, broken, unreadable) is refused (review M9-05, round 3).</summary>
        public bool NoSignature { get; init; }
    }

    private const int TRUST_E_NOSIGNATURE = unchecked((int)0x800B0100);

    /// <param name="offline">true: no network for chain or revocation data (inspection in the wizard, review M9-02).
    /// Installs keep the full online check.</param>
    public static Result Verify(string path, bool offline = false)
    {
        var fileInfo = new WINTRUST_FILE_INFO
        {
            cbStruct = (uint)Marshal.SizeOf<WINTRUST_FILE_INFO>(),
            pcwszFilePath = path,
        };
        var pFile = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_FILE_INFO>());
        var pData = Marshal.AllocHGlobal(Marshal.SizeOf<WINTRUST_DATA>());
        try
        {
            Marshal.StructureToPtr(fileInfo, pFile, false);
            var data = new WINTRUST_DATA
            {
                cbStruct = (uint)Marshal.SizeOf<WINTRUST_DATA>(),
                dwUIChoice = WTD_UI_NONE,
                fdwRevocationChecks = offline ? WTD_REVOKE_NONE : WTD_REVOKE_WHOLECHAIN,
                dwProvFlags = offline ? WTD_CACHE_ONLY_URL_RETRIEVAL : 0,
                dwUnionChoice = WTD_CHOICE_FILE,
                pFile = pFile,
                dwStateAction = WTD_STATEACTION_VERIFY,
            };
            Marshal.StructureToPtr(data, pData, false);

            var action = ActionGenericVerifyV2;
            var hr = WinVerifyTrust(IntPtr.Zero, ref action, pData);

            // State wieder freigeben.
            data = Marshal.PtrToStructure<WINTRUST_DATA>(pData);
            data.dwStateAction = WTD_STATEACTION_CLOSE;
            Marshal.StructureToPtr(data, pData, true);
            WinVerifyTrust(IntPtr.Zero, ref action, pData);

            var signer = SignerOf(path);
            return hr == 0
                ? new Result(true, signer, "Signatur gültig")
                : new Result(false, signer, hr == TRUST_E_NOSIGNATURE ? "nicht signiert" : $"Signatur ungültig (0x{hr:X8})") { NoSignature = hr == TRUST_E_NOSIGNATURE && signer == null };
        }
        finally
        {
            Marshal.DestroyStructure<WINTRUST_FILE_INFO>(pFile);
            Marshal.FreeHGlobal(pFile);
            Marshal.FreeHGlobal(pData);
        }
    }

    private static string? SignerOf(string path)
    {
        try
        {
#pragma warning disable SYSLIB0057
            using var cert = new X509Certificate2(X509Certificate.CreateFromSignedFile(path));
#pragma warning restore SYSLIB0057
            return cert.GetNameInfo(X509NameType.SimpleName, false);
        }
        catch
        {
            return null;
        }
    }
}
