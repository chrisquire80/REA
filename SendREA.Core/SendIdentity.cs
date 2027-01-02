using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace SendREA;

/// <summary>
/// Identità crittografica locale di SendREA basata su certificato self-signed RSA-2048
/// (CN=LocalSend User), conforme al formato fingerprint SHA-256 maiuscolo di LocalSend v1.19.1.
/// </summary>
public sealed class SendIdentity : IDisposable
{
    public X509Certificate2 Certificate { get; }
    public string Fingerprint { get; }

    private SendIdentity(X509Certificate2 certificate)
    {
        Certificate = certificate;
        Fingerprint = ComputeFingerprint(certificate);
    }

    public static SendIdentity CreateNew(bool persistInUserKeyStore = true)
    {
        using RSA rsa = RSA.Create(2048);
        var req = new CertificateRequest(
            "CN=LocalSend User",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);

        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));
        // EKU sia ServerAuth sia ClientAuth: necessario per mTLS su Windows Schannel.
        var eku = new OidCollection
        {
            new("1.3.6.1.5.5.7.3.1"), // Server Authentication
            new("1.3.6.1.5.5.7.3.2")  // Client Authentication
        };
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, critical: false));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, critical: false));

        DateTimeOffset notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        DateTimeOffset notAfter = DateTimeOffset.UtcNow.AddYears(20);
        using X509Certificate2 created = req.CreateSelfSigned(notBefore, notAfter);

        byte[] pfxBytes = created.Export(X509ContentType.Pfx);
        X509Certificate2 loaded = LoadPfxForSchannel(pfxBytes, persistInUserKeyStore);
        return new SendIdentity(loaded);
    }

    public static SendIdentity FromPfxBytes(byte[] pfxBytes, bool persistInUserKeyStore = true) =>
        new(LoadPfxForSchannel(pfxBytes, persistInUserKeyStore));

    public byte[] ExportPfx() => Certificate.Export(X509ContentType.Pfx);

    private static X509Certificate2 LoadPfxForSchannel(byte[] pfxBytes, bool persistInUserKeyStore)
    {
        if (OperatingSystem.IsWindows())
        {
            // Schannel su Windows 11 / windows-latest richiede chiavi esportabili nel UserKeySet
            // per la negoziazione mTLS sia lato Kestrel sia lato SocketsHttpHandler.
            var flags = persistInUserKeyStore
                ? X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable
                : X509KeyStorageFlags.MachineKeySet | X509KeyStorageFlags.Exportable;
            try
            {
                return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, flags);
            }
            catch
            {
                return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.UserKeySet | X509KeyStorageFlags.Exportable);
            }
        }
        return X509CertificateLoader.LoadPkcs12(pfxBytes, password: null, X509KeyStorageFlags.Exportable);
    }

    /// <summary>
    /// Fingerprint SHA-256 esadecimale maiuscolo dei byte DER del certificato (64 caratteri),
    /// identico a `fingerprint_from_cert_der` in LocalSend v1.19.1.
    /// </summary>
    public static string ComputeFingerprint(X509Certificate2 cert)
    {
        ArgumentNullException.ThrowIfNull(cert);
        return Convert.ToHexString(SHA256.HashData(cert.RawData));
    }

    public static string ShortFingerprint(string? fp)
    {
        if (string.IsNullOrWhiteSpace(fp)) return "—";
        string clean = fp.Trim().ToUpperInvariant();
        return clean.Length <= 12 ? clean : $"{clean[..6]}…{clean[^6..]}";
    }

    /// <summary>
    /// Verifica la validità temporale e la firma crittografica del certificato self-signed
    /// (nessuna disabilitazione globale della validazione TLS).
    /// </summary>
    public static bool VerifySelfSignedCertificate(X509Certificate2? cert, out string? error)
    {
        error = null;
        if (cert is null)
        {
            error = "Certificato peer assente.";
            return false;
        }

        DateTime now = DateTime.UtcNow;
        if (now < cert.NotBefore.ToUniversalTime() || now > cert.NotAfter.ToUniversalTime())
        {
            error = "Certificato peer scaduto o non ancora valido.";
            return false;
        }

        try
        {
            using var chain = new X509Chain();
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority;
            chain.ChainPolicy.ExtraStore.Add(cert);
            bool ok = chain.Build(cert);
            if (!ok)
            {
                foreach (var status in chain.ChainStatus)
                {
                    if (status.Status is X509ChainStatusFlags.NoError
                        or X509ChainStatusFlags.UntrustedRoot
                        or X509ChainStatusFlags.PartialChain)
                    {
                        continue;
                    }
                    error = $"Certificato peer non valido: {status.StatusInformation.Trim()}";
                    return false;
                }
            }

            // Verifica che la firma sia effettivamente di questo certificato (chiave pubblica >= 2048 bit RSA o ECDsa).
            using RSA? rsa = cert.GetRSAPublicKey();
            if (rsa is not null && rsa.KeySize < 2048)
            {
                error = $"Chiave RSA peer troppo debole ({rsa.KeySize} bit).";
                return false;
            }
            using ECDsa? ecdsa = cert.GetECDsaPublicKey();
            if (rsa is null && ecdsa is null)
            {
                error = "Algoritmo chiave pubblica peer non supportato.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = $"Verifica certificato peer fallita: {ex.Message}";
            return false;
        }
    }

    public void Dispose() => Certificate.Dispose();
}

/// <summary>
/// Persistenza locale opzionale dell'identità PFX protetta con Windows DPAPI (crypt32.dll,
/// utente corrente, zero pacchetti NuGet esterni).
/// </summary>
public static class SendIdentityStore
{
    private const int CryptProtectUiForbidden = 0x1;
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("NOREA.SendREA.Identity.v1");

    public static string DataDirectory
    {
        get
        {
            string? ov = Environment.GetEnvironmentVariable("SENDREA_DATA_DIR");
            return string.IsNullOrWhiteSpace(ov)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SendREA")
                : Path.GetFullPath(ov);
        }
    }

    public static SendIdentity LoadOrCreate()
    {
        string path = Path.Combine(DataDirectory, "identity.pfx.dpapi");
        if (OperatingSystem.IsWindows() && File.Exists(path))
        {
            byte[]? pfx = null;
            try
            {
                byte[] encrypted = File.ReadAllBytes(path);
                pfx = UnprotectBytes(encrypted);
                var identity = SendIdentity.FromPfxBytes(pfx, persistInUserKeyStore: true);
                if (SendIdentity.VerifySelfSignedCertificate(identity.Certificate, out _))
                    return identity;
                identity.Dispose();
            }
            catch { }
            finally
            {
                if (pfx is not null) CryptographicOperations.ZeroMemory(pfx);
            }
        }

        var created = SendIdentity.CreateNew(persistInUserKeyStore: true);
        if (OperatingSystem.IsWindows())
        {
            byte[]? pfx = null;
            try
            {
                Directory.CreateDirectory(DataDirectory);
                pfx = created.ExportPfx();
                byte[] encrypted = ProtectBytes(pfx);
                string tmp = path + ".tmp";
                File.WriteAllBytes(tmp, encrypted);
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch { }
            finally
            {
                if (pfx is not null) CryptographicOperations.ZeroMemory(pfx);
            }
        }
        return created;
    }

    private static byte[] ProtectBytes(byte[] plainBytes)
    {
        GCHandle plainHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outBlob = default;
        try
        {
            plainHandle = GCHandle.Alloc(plainBytes, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
            var inBlob = new DataBlob { cbData = plainBytes.Length, pbData = plainHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "NOREA SendREA Identity", ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException($"CryptProtectData fallito (Win32 {Marshal.GetLastWin32Error()}).");
            byte[] cipher = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, cipher, 0, outBlob.cbData);
            return cipher;
        }
        finally
        {
            if (plainHandle.IsAllocated) plainHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[] UnprotectBytes(byte[] cipherBytes)
    {
        GCHandle cipherHandle = default;
        GCHandle entropyHandle = default;
        DataBlob outBlob = default;
        try
        {
            cipherHandle = GCHandle.Alloc(cipherBytes, GCHandleType.Pinned);
            entropyHandle = GCHandle.Alloc(Entropy, GCHandleType.Pinned);
            var inBlob = new DataBlob { cbData = cipherBytes.Length, pbData = cipherHandle.AddrOfPinnedObject() };
            var entBlob = new DataBlob { cbData = Entropy.Length, pbData = entropyHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, ref entBlob, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out outBlob))
                throw new CryptographicException($"CryptUnprotectData fallito (Win32 {Marshal.GetLastWin32Error()}).");
            byte[] plain = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plain, 0, outBlob.cbData);
            return plain;
        }
        finally
        {
            if (cipherHandle.IsAllocated) cipherHandle.Free();
            if (entropyHandle.IsAllocated) entropyHandle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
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
        ref DataBlob pDataIn, string? szDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn, IntPtr ppszDataDescr, ref DataBlob pOptionalEntropy,
        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DataBlob pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

/// <summary>
/// Registro di fiducia dei peer per la sessione corrente (i preferiti persistenti sono rinviati a fasi successive).
/// La discovery non assegna mai fiducia: la prima associazione richiede autorizzazione esplicita
/// e qualsiasi cambio di fingerprint del certificato viene bloccato.
/// </summary>
public sealed class PeerTrustStore
{
    private readonly ConcurrentDictionary<string, string> _pinnedByEndpoint = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string> _pinnedAliasByFingerprint = new(StringComparer.OrdinalIgnoreCase);

    public PeerTrustState Evaluate(string endpointKey, string verifiedFingerprint)
    {
        if (string.IsNullOrWhiteSpace(verifiedFingerprint))
            return PeerTrustState.Untrusted;

        string normalizedFp = verifiedFingerprint.Trim().ToUpperInvariant();
        if (_pinnedByEndpoint.TryGetValue(endpointKey, out string? pinnedFp))
        {
            return FixedTimeEqualsIgnoreCase(pinnedFp, normalizedFp)
                ? PeerTrustState.Authorized
                : PeerTrustState.FingerprintMismatch;
        }

        return PeerTrustState.Untrusted;
    }

    public bool TryGetPinnedFingerprint(string endpointKey, out string? pinnedFingerprint) =>
        _pinnedByEndpoint.TryGetValue(endpointKey, out pinnedFingerprint);

    public void AuthorizePeer(string endpointKey, string verifiedFingerprint, string alias)
    {
        if (string.IsNullOrWhiteSpace(endpointKey) || string.IsNullOrWhiteSpace(verifiedFingerprint))
            throw new ArgumentException("Endpoint e fingerprint obbligatori per autorizzare un peer.");

        string normalizedFp = verifiedFingerprint.Trim().ToUpperInvariant();
        if (_pinnedByEndpoint.TryGetValue(endpointKey, out string? existingFp) &&
            !FixedTimeEqualsIgnoreCase(existingFp, normalizedFp))
        {
            throw new InvalidOperationException("Il fingerprint del peer è cambiato rispetto alla sessione autorizzata. Associazione bloccata.");
        }

        _pinnedByEndpoint[endpointKey] = normalizedFp;
        if (!string.IsNullOrWhiteSpace(alias))
            _pinnedAliasByFingerprint[normalizedFp] = alias.Trim();
    }

    public void RevokePeer(string endpointKey) =>
        _pinnedByEndpoint.TryRemove(endpointKey, out _);

    public void Clear()
    {
        _pinnedByEndpoint.Clear();
        _pinnedAliasByFingerprint.Clear();
    }

    public static bool FixedTimeEqualsIgnoreCase(string a, string b)
    {
        byte[] ba = System.Text.Encoding.ASCII.GetBytes(a.Trim().ToUpperInvariant());
        byte[] bb = System.Text.Encoding.ASCII.GetBytes(b.Trim().ToUpperInvariant());
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }
}
