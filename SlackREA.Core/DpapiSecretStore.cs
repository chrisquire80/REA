using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SlackREA;

/// <summary>
/// Cifra e decifra segreti locali (token Bot Slack, URL Incoming Webhook) tramite Windows DPAPI
/// legato all'utente corrente (<c>crypt32.dll</c>), senza dipendenze NuGet esterne.
/// </summary>
public static class DpapiSecretStore
{
    public const string ProtectedPrefix = "dpapi:";
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NOREA.SlackREA.v1");

    public static bool IsProtected(string? value) =>
        !string.IsNullOrWhiteSpace(value) &&
        value.StartsWith(ProtectedPrefix, StringComparison.Ordinal);

    public static string Protect(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext))
            return "";

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("La cifratura DPAPI è disponibile solo su Windows.");

        byte[] plainBytes = Encoding.UTF8.GetBytes(plaintext);
        GCHandle plainHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outputBlob = default;

        try
        {
            plainHandle = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);

            var inputBlob = new DataBlob
            {
                cbData = plainBytes.Length,
                pbData = plainHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DataBlob
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            bool ok = CryptProtectData(
                ref inputBlob,
                "NOREA SlackREA Secret",
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
                throw new CryptographicException($"CryptProtectData fallito (Win32 {Marshal.GetLastWin32Error()}).");

            byte[] encrypted = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, encrypted, 0, outputBlob.cbData);
            return ProtectedPrefix + Convert.ToBase64String(encrypted);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plainBytes);
            if (plainHandle.IsAllocated) plainHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }

    public static string Unprotect(string protectedValue)
    {
        if (string.IsNullOrWhiteSpace(protectedValue))
            return "";

        if (!IsProtected(protectedValue))
            throw new CryptographicException("Il valore segreto non è nel formato DPAPI previsto.");

        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("La decifratura DPAPI è disponibile solo su Windows.");

        byte[] cipherBytes = Convert.FromBase64String(protectedValue[ProtectedPrefix.Length..]);
        byte[]? plainBytes = null;
        GCHandle cipherHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outputBlob = default;

        try
        {
            cipherHandle = GCHandle.Alloc(cipherBytes, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);

            var inputBlob = new DataBlob
            {
                cbData = cipherBytes.Length,
                pbData = cipherHandle.AddrOfPinnedObject()
            };
            var entropyBlob = new DataBlob
            {
                cbData = Entropy.Length,
                pbData = entropyHandle.AddrOfPinnedObject()
            };

            bool ok = CryptUnprotectData(
                ref inputBlob,
                IntPtr.Zero,
                ref entropyBlob,
                IntPtr.Zero,
                IntPtr.Zero,
                CryptProtectUiForbidden,
                out outputBlob);

            if (!ok)
                throw new CryptographicException($"CryptUnprotectData fallito (Win32 {Marshal.GetLastWin32Error()}).");

            plainBytes = new byte[outputBlob.cbData];
            Marshal.Copy(outputBlob.pbData, plainBytes, 0, outputBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(cipherBytes);
            if (plainBytes != null) CryptographicOperations.ZeroMemory(plainBytes);
            if (cipherHandle.IsAllocated) cipherHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outputBlob.pbData != IntPtr.Zero) LocalFree(outputBlob.pbData);
        }
    }

    public static string MaskSecret(string? plaintext)
    {
        if (string.IsNullOrWhiteSpace(plaintext))
            return "";

        string trimmed = plaintext.Trim();
        if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            string tail = trimmed.Length >= 4 ? trimmed[^4..] : "";
            return $"{uri.Scheme}://{uri.Host}/services/••••{tail}";
        }

        if (trimmed.StartsWith("xox", StringComparison.OrdinalIgnoreCase))
        {
            int dash = trimmed.IndexOf('-');
            string prefix = dash > 0 && dash <= 6 ? trimmed[..(dash + 1)] : "xox-";
            string tail = trimmed.Length >= 4 ? trimmed[^4..] : "";
            return $"{prefix}••••{tail}";
        }

        if (trimmed.Length <= 4)
            return "••••";

        return "••••" + trimmed[^4..];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        ref DataBlob pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}
