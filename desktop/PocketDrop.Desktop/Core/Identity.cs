using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PocketDrop.Core
{
    /// <summary>
    /// The PC's own certificate (its "ID card" for encrypted connections). Made once and kept in the settings folder.
    /// Phones remember its fingerprint when they pair, so another computer can't pretend to be this PC later.
    /// </summary>
    public static class Identity
    {
        private static readonly object Gate = new();
        private static X509Certificate2? _cert;

        public static string CertPath => Path.Combine(Settings.ConfigDir, "identity.pfx");

        public static X509Certificate2 Certificate
        {
            get
            {
                lock (Gate) return _cert ??= LoadOrCreate(CertPath);
            }
        }

        /// <summary>SHA-256 of the certificate, lowercase hex. This is what phones pin.</summary>
        public static string Fingerprint => FingerprintOf(Certificate);

        public static string FingerprintOf(X509Certificate cert) =>
            Convert.ToHexString(SHA256.HashData(cert.GetRawCertData())).ToLowerInvariant();

        /// <summary>The value both sides mix into the pairing and login proofs for an encrypted (TLS) connection.</summary>
        public static string TlsBinding(string fingerprint) => "tls:" + fingerprint;

        /// <summary>For tests: use a certificate from another file.</summary>
        internal static void UseForTests(string path)
        {
            lock (Gate) _cert = LoadOrCreate(path);
        }

        private static X509Certificate2 LoadOrCreate(string path)
        {
            if (File.Exists(path))
            {
                try
                {
                    return Load(File.ReadAllBytes(path));
                }
                catch (Exception ex)
                {
                    Log.Error("Could not read the certificate, making a new one (phones must pair again)", ex);
                }
            }

            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest($"CN={AppInfo.AppName}", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
                new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // server authentication
            using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(20));
            var pfx = created.Export(X509ContentType.Pfx);

            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var tmp = path + ".tmp";
            File.WriteAllBytes(tmp, pfx);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, path, overwrite: true);
            Log.Info("Created a new certificate for this PC");
            return Load(pfx);
        }

        // Loaded from PFX (not as an ephemeral key) so Windows' TLS (SChannel) can use the private key too.
        private static X509Certificate2 Load(byte[] pfx) =>
            new(pfx, (string?)null, X509KeyStorageFlags.Exportable | X509KeyStorageFlags.UserKeySet);
    }
}
