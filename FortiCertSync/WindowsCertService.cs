using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace FortiCertSync;

internal static class WindowsCertService
{
    public static X509Certificate2? FindNewestCertificate(string storePath, string subject, string? issuer = null)
    {
        var (location, storeName) = ParseStore(storePath);
        using var store = new X509Store(storeName, location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var now = DateTime.UtcNow;

        var cert = store.Certificates.Cast<X509Certificate2>()
            .Where(c => c.HasPrivateKey)
            .Where(c => c.NotBefore.ToUniversalTime() <= now && c.NotAfter.ToUniversalTime() > now)
            .Where(c => SubjectMatches(c, subject))
            .Where(c => string.IsNullOrWhiteSpace(issuer) || IssuerMatches(c, issuer))
            .OrderByDescending(c => c.NotAfter.ToUniversalTime())
            .ThenByDescending(c => c.NotBefore.ToUniversalTime())
            .ThenBy(GetSha256Fingerprint, StringComparer.Ordinal)
            .FirstOrDefault();

        return cert is null ? null : new X509Certificate2(cert);
    }

    public static (byte[] Pfx, string Password) ExportPkcs12(X509Certificate2 cert)
    {
        var password = Guid.NewGuid().ToString("N");
        using var chain = new X509Chain
        {
            ChainPolicy =
            {
                RevocationMode = X509RevocationMode.NoCheck,
                RevocationFlag = X509RevocationFlag.ExcludeRoot,
                VerificationFlags = X509VerificationFlags.NoFlag
            }
        };
        chain.Build(cert);

        var export = new X509Certificate2Collection { cert };
        var seen = new HashSet<string>(StringComparer.Ordinal)
        {
            GetSha256Fingerprint(cert)
        };

        foreach (var element in chain.ChainElements)
        {
            var candidate = element.Certificate;
            if (!IsCertificateAuthority(candidate)) continue;
            if (candidate.SubjectName.RawData.SequenceEqual(candidate.IssuerName.RawData)) continue;
            if (!seen.Add(GetSha256Fingerprint(candidate))) continue;
            export.Add(candidate);
        }

        return (export.Export(X509ContentType.Pkcs12, password)!, password);
    }

    public static string NormalizeFingerprint(string? value) =>
        new((value ?? string.Empty).Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    public static string GetSha256Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexString(SHA256.HashData(certificate.RawData));

    public static bool Sha256FingerprintsEqual(string? left, string? right) =>
        string.Equals(NormalizeFingerprint(left), NormalizeFingerprint(right), StringComparison.Ordinal);

    public static string NormalizeCertificateName(string value)
    {
        var result = value.Trim();
        if (result.StartsWith("CN=", StringComparison.OrdinalIgnoreCase)) result = result[3..].Trim();
        return result.TrimEnd('.');
    }

    public static bool CertificateNameEquals(string actual, string expected) =>
        string.Equals(NormalizeCertificateName(actual), NormalizeCertificateName(expected), StringComparison.OrdinalIgnoreCase);

    private static (StoreLocation Location, StoreName Name) ParseStore(string path)
    {
        var parts = path.Split('\\', 2, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !Enum.TryParse(parts[0], true, out StoreLocation location) ||
            !Enum.TryParse(parts[1], true, out StoreName storeName))
            throw new ArgumentException($"Invalid certificate store '{path}'. Expected Location\\StoreName.");
        return (location, storeName);
    }

    private static bool SubjectMatches(X509Certificate2 cert, string expected) =>
        CertificateNameEquals(cert.GetNameInfo(X509NameType.SimpleName, false), expected);

    private static bool IssuerMatches(X509Certificate2 cert, string filter)
    {
        var issuerCn = cert.GetNameInfo(X509NameType.SimpleName, true);
        return string.Equals(issuerCn?.Trim(), filter.Trim(), StringComparison.OrdinalIgnoreCase) ||
               cert.Issuer.Contains(filter, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCertificateAuthority(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority == true;
}
