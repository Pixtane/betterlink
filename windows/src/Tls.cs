using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace BetterLink
{
    /// <summary>
    /// The PC's own TLS identity: a self-signed ECDSA P-256 certificate created once and kept in
    /// %APPDATA%\BetterLink\cert.bin, encrypted with Windows DPAPI (only this Windows user can read it).
    /// Phones pin its SHA-256 fingerprint at pairing time, so no certificate authority is involved.
    /// </summary>
    static class Tls
    {
        public static X509Certificate2 Cert;
        public static string Fingerprint = ""; // lowercase hex SHA-256 of the DER certificate

        static string PathBin { get { return Path.Combine(Config.Dir, "cert.bin"); } }

        public static void Init()
        {
            // A new certificate breaks the pairing of every phone, so make one only if there is none or it can't be
            // decrypted. A file that just can't be read right now throws, and BetterLink doesn't start.
            if (File.Exists(PathBin))
            {
                var stored = Config.ReadPatiently(PathBin);
                try { Use(ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser)); return; }
                catch (CryptographicException) { }
            }
            byte[] pfx;
            {
                using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
                {
                    var req = new CertificateRequest("CN=BetterLink " + Environment.MachineName, key, HashAlgorithmName.SHA256);
                    using (var c = req.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(30)))
                        pfx = c.Export(X509ContentType.Pfx);
                }
                Directory.CreateDirectory(Config.Dir);
                File.WriteAllBytes(PathBin, ProtectedData.Protect(pfx, null, DataProtectionScope.CurrentUser));
            }
            Use(pfx);
        }

        static void Use(byte[] pfx)
        {
            // Schannel needs the private key in a key container (not ephemeral). Without PersistKeySet Windows removes
            // that container with the certificate object, instead of keeping one more on disk after every start.
            Cert = new X509Certificate2(pfx, (string)null, X509KeyStorageFlags.UserKeySet);
            Fingerprint = BitConverter.ToString(Cert.GetCertHash(HashAlgorithmName.SHA256)).Replace("-", "").ToLowerInvariant();
        }

        /// <summary>Short form for humans to compare (shown on PC and phone).</summary>
        public static string ShortFingerprint
        {
            get
            {
                if (Fingerprint.Length < 12) return "";
                var f = Fingerprint.Substring(0, 12).ToUpperInvariant();
                return f.Substring(0, 4) + " " + f.Substring(4, 4) + " " + f.Substring(8, 4);
            }
        }
    }
}
