using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace Clab.Smart.Relay.App
{
    internal sealed record CertificateBundle(string FileName, byte[] Content, DateTime ExpiresUtc, bool LimitedByCa);
    internal sealed record CertificateAuthorityInfo(DateTime ExpiresUtc, string Fingerprint);

    internal static class BrokerCertificateAuthority
    {
        private const string StorageKey = "smart-relay-private-ca-v1";
        private const string TrustedCaKey = "smart-relay-imported-ca-v1";
        private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";
        private const string ClientAuthentication = "1.3.6.1.5.5.7.3.2";
        private static readonly Regex DeviceUIDPattern = new(@"\AR1[0-9A-F]{12}\z", RegexOptions.CultureInvariant);
        private static readonly SemaphoreSlim _creationLock = new(1, 1);

        internal static async Task<bool> ExistsAsync()
        {
            return await SecureStorage.Default.GetAsync(StorageKey) != null;
        }

        internal static async Task<CertificateAuthorityInfo> GetAuthorityInfoAsync()
        {
            var authority = await SecureStorage.Default.GetAsync(StorageKey);
            if (authority == null)
                return null;

            using var certificate = X509Certificate2.CreateFromPem(authority);
            return new CertificateAuthorityInfo(certificate.NotAfter.ToUniversalTime(),
                    certificate.GetCertHashString(HashAlgorithmName.SHA256));
        }

        internal static Task CreateAsync(int validityYears) => WriteAuthorityAsync(validityYears, replaceExisting: false);

        internal static Task ResetAsync(int validityYears) => WriteAuthorityAsync(validityYears, replaceExisting: true);

        private static async Task WriteAuthorityAsync(int validityYears, bool replaceExisting)
        {
            await _creationLock.WaitAsync();
            try
            {
                if (!replaceExisting && await ExistsAsync())
                    return;

                // Generate the replacement before changing the stored signing key.
                var authority = await Task.Run(() => CreateAuthority(validityYears));
                await SecureStorage.Default.SetAsync(StorageKey, authority);
                var saved = await SecureStorage.Default.GetAsync(StorageKey);
                if (!string.Equals(saved, authority, StringComparison.Ordinal))
                    throw new InvalidOperationException("Could not verify the new private CA in secure storage.");
            }
            finally
            {
                _creationLock.Release();
            }
        }

        private static string CreateAuthority(int validityYears)
        {
            var now = DateTimeOffset.UtcNow;
            var notAfter = GetExpiration(now, validityYears);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=Smart Relay CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                    X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), notAfter);
            return certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem();
        }

        internal static async Task<string> GetTrustedCertificateAsync()
        {
            var imported = await SecureStorage.Default.GetAsync(TrustedCaKey);
            if (imported != null)
                return imported;

            var authority = await SecureStorage.Default.GetAsync(StorageKey);
            if (authority == null)
                return null;

            using var certificate = X509Certificate2.CreateFromPem(authority);
            return certificate.ExportCertificatePem();
        }

        internal static async Task<string> ImportPublicCertificateAsync(Stream file)
        {
            using var reader = new StreamReader(file);
            var pem = new char[8193];
            var size = await reader.ReadBlockAsync(pem, 0, pem.Length);
            if (size == pem.Length)
                throw new ArgumentException("Select the public CA certificate in PEM format.");

            using var certificate = X509Certificate2.CreateFromPem(pem.AsSpan(0, size));
            var constraints = certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault();
            if (constraints?.CertificateAuthority != true ||
                    !certificate.SubjectName.RawData.AsSpan().SequenceEqual(certificate.IssuerName.RawData))
                throw new ArgumentException("Select the public root CA certificate.");

            var now = DateTime.UtcNow;
            if (certificate.NotBefore.ToUniversalTime() > now || certificate.NotAfter.ToUniversalTime() <= now)
                throw new ArgumentException("The selected CA is outside its validity period.");

            await SecureStorage.Default.SetAsync(TrustedCaKey, certificate.ExportCertificatePem());
            return certificate.GetCertHashString(HashAlgorithmName.SHA256);
        }

        internal static Task<CertificateBundle> IssueBrokerAsync(string input, int validityYears)
        {
            if (!ManualBrokerProfile.TryNormalizeHost(input, out var host))
                throw new ArgumentException("Enter the broker hostname or IP address clients will use.");

            var names = new SubjectAlternativeNameBuilder();
            if (IPAddress.TryParse(host, out var address))
                names.AddIpAddress(address);
            else
                names.AddDnsName(host);

            return IssueAsync(host, "broker", ServerAuthentication, validityYears, names.Build());
        }

        internal static Task<CertificateBundle> IssueDeviceAsync(string input, int validityYears)
        {
            var deviceUID = input?.Trim().ToUpperInvariant() ?? string.Empty;
            if (!DeviceUIDPattern.IsMatch(deviceUID))
                throw new ArgumentException("Enter a relay UID such as R1AABBCCDDEEFF.");

            return IssueAsync(deviceUID, "device", ClientAuthentication, validityYears);
        }

        private static async Task<string> ReadAuthorityAsync()
        {
            return await SecureStorage.Default.GetAsync(StorageKey) ??
                    throw new InvalidOperationException("Create the private CA in Admin first.");
        }

        private static async Task<CertificateBundle> IssueAsync(string identity, string kind, string purpose, int validityYears,
                X509Extension alternativeName = null)
        {
            var authorityPem = await ReadAuthorityAsync();
            return await Task.Run(() =>
            {
                using var issuer = X509Certificate2.CreateFromPem(authorityPem, authorityPem);
                using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                var request = new CertificateRequest($"CN={identity}", key, HashAlgorithmName.SHA256);
                request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
                request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(purpose) }, false));
                request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
                if (alternativeName != null)
                    request.CertificateExtensions.Add(alternativeName);

                var now = DateTimeOffset.UtcNow;
                var issuerStart = new DateTimeOffset(issuer.NotBefore.ToUniversalTime());
                var issuerEnd = new DateTimeOffset(issuer.NotAfter.ToUniversalTime());
                if (issuerStart > now || issuerEnd <= now)
                    throw new InvalidOperationException("The private CA is outside its validity period.");

                var notBefore = now.AddMinutes(-5) > issuerStart ? now.AddMinutes(-5) : issuerStart;
                var requestedExpiration = GetExpiration(now, validityYears);
                var limitedByCa = requestedExpiration > issuerEnd;
                var notAfter = limitedByCa ? issuerEnd : requestedExpiration;
                var serial = RandomNumberGenerator.GetBytes(16);
                serial[0] = (byte)((serial[0] & 0x7F) | 0x40);
                using var certificate = request.Create(issuer, notBefore, notAfter, serial);

                using var data = new MemoryStream();
                using (var archive = new ZipArchive(data, ZipArchiveMode.Create, leaveOpen: true))
                {
                    WritePem(archive, "ca.crt", issuer.ExportCertificatePem());
                    WritePem(archive, $"{kind}.crt", certificate.ExportCertificatePem());
                    WritePem(archive, $"{kind}.key", key.ExportPkcs8PrivateKeyPem());
                }

                return new CertificateBundle($"smart-relay-{kind}.zip", data.ToArray(), certificate.NotAfter.ToUniversalTime(), limitedByCa);
            });
        }

        private static DateTimeOffset GetExpiration(DateTimeOffset now, int validityYears)
        {
            if (validityYears < 1 || validityYears > DateTimeOffset.MaxValue.Year - now.Year)
                throw new ArgumentException("Enter a positive number of years within the supported date range.");

            return now.AddYears(validityYears);
        }

        private static void WritePem(ZipArchive archive, string name, string pem)
        {
            using var writer = new StreamWriter(archive.CreateEntry(name).Open(), Encoding.ASCII);
            writer.WriteLine(pem);
        }
    }
}
