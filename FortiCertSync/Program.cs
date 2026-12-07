using FortiCertSync;
using System.Globalization;
using System.Text.RegularExpressions;

try
{
    var exePath = Environment.ProcessPath ?? throw new Exception("Cannot determine executable path.");
    var exeName = Path.GetFileNameWithoutExtension(exePath);
    var iniPath = Path.Combine(AppContext.BaseDirectory, exeName + ".ini");
    Logger.Init(exeName);
    var ini = Ini.Load(iniPath);
    var fortiSection = ini.Sections.FirstOrDefault(s => s.Name.Equals("fortigate", StringComparison.OrdinalIgnoreCase))
        ?? throw new Exception("[fortigate] section missing");
    var forti = await FortiClient.CreateAsync(fortiSection, iniPath);
    var vdom = fortiSection.Get("vdom", "root");
    var defaultStore = fortiSection.Get("store", "LocalMachine\\My")!;

    foreach (var section in ini.Sections.Where(s => s.Name.StartsWith("cert:", StringComparison.OrdinalIgnoreCase)))
    {
        var label = section.Name[5..];
        var subject = section.Get("subject")?.Trim();
        try
        {
            if (string.IsNullOrWhiteSpace(subject))
                throw new Exception("A non-empty 'subject' setting is required.");
            var baseName = GetCertName(label);
            var store = section.Get("store", defaultStore) ?? defaultStore;
            var issuer = section.Get("issuer")?.Trim();
            var force = bool.TryParse(section.Get("force"), out var requested) && requested;

            using var windows = WindowsCertService.FindNewestCertificate(store, subject, issuer);
            if (windows is null)
            {
                Logger.Warn($"[{subject}] No currently valid matching Windows certificate.");
                continue;
            }
            var sha256 = WindowsCertService.GetSha256Fingerprint(windows);
            var cn = windows.GetNameInfo(System.Security.Cryptography.X509Certificates.X509NameType.SimpleName, false);
            Logger.Info($"[{subject}] Windows CN={cn}; NotBefore={windows.NotBefore.ToUniversalTime():O}; NotAfter={windows.NotAfter.ToUniversalTime():O}; SHA256={sha256}");

            var inventory = await forti.ListAvailableCertificatesAsync(vdom);
            var managed = inventory.Where(c => c.Exists && !c.IsCa && !c.IsLocalCa &&
                c.Type.Equals("local-cer", StringComparison.OrdinalIgnoreCase) &&
                c.Source.Equals("user", StringComparison.OrdinalIgnoreCase) &&
                IsManagedSlot(c.Name, baseName)).ToList();
            var exact = managed.FirstOrDefault(c => WindowsCertService.Sha256FingerprintsEqual(c.Fingerprint, sha256));
            FortiClient.FortiCert target;

            if (exact is not null && !force)
            {
                target = exact;
                Logger.Info($"[{subject}] Exact certificate already exists as '{target.Name}'; import skipped.");
            }
            else
            {
                var targetName = BuildSlotName(baseName, windows.NotBefore.ToUniversalTime(), sha256, force);
                var (pfx, password) = WindowsCertService.ExportPkcs12(windows);
                await forti.ImportLocalCertAsync(vdom, targetName, password, pfx);
                await forti.ImportCaFromPfxAsync(vdom, password, pfx, force);
                target = await forti.GetLocalCertAsync(targetName, vdom)
                    ?? throw new Exception($"Imported certificate '{targetName}' was not found in monitor inventory.");
                if (!target.Exists || !WindowsCertService.Sha256FingerprintsEqual(target.Fingerprint, sha256))
                    throw new Exception($"Imported certificate '{targetName}' failed SHA-256 verification; rebind aborted.");
                Logger.Info($"[{subject}] {(force ? "Forced" : "Normal")} import verified as '{target.Name}' / {sha256}.");
            }

            foreach (var old in managed.Where(c => !c.Name.Equals(target.Name, StringComparison.OrdinalIgnoreCase)))
            {
                var edits = await forti.RebindAutoAsync(vdom, old.Name, target.Name);
                if (edits == 0)
                {
                    Logger.Info($"[{subject}] No references found for '{old.Name}'; preserved.");
                    continue;
                }
                Logger.Info($"[{subject}] Rebound {edits} object(s) from '{old.Name}' to '{target.Name}'.");
                var count = await forti.FindUsageCountAsync(vdom, old.Name);
                if (count == 0) await forti.DeleteLocalCertAsync(vdom, old.Name);
                else Logger.Info($"[{subject}] '{old.Name}' still has {count} references and was kept.");
            }
        }
        catch (Exception ex)
        {
            Logger.Error($"[{subject ?? label}] {ex.Message}");
        }
    }
}
catch (Exception ex)
{
    Logger.Error("FATAL " + ex.Message);
}

static string BuildSlotName(string baseName, DateTime notBeforeUtc, string sha256, bool force)
{
    var fingerprint = WindowsCertService.NormalizeFingerprint(sha256)[..12];
    var suffix = $"_{notBeforeUtc:yyyyMMdd}_{fingerprint}";
    if (force) suffix += $"_force_{DateTime.UtcNow:yyyyMMddHHmmss}";
    const int maxLength = 79;
    var prefixLength = Math.Max(1, maxLength - suffix.Length);
    return baseName[..Math.Min(baseName.Length, prefixLength)] + suffix;
}

static bool IsManagedSlot(string name, string baseName)
{
    var escaped = Regex.Escape(baseName);
    return Regex.IsMatch(name,
        $"^{escaped}_(?:\\d{{8}})(?:_[0-9A-Fa-f]{{12}}(?:_force_\\d{{14}})?)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
}

static string GetCertName(string slotName)
{
    var match = Regex.Match(slotName,
        "^(?<base>.+)_(?<date>\\d{8})(?:_[0-9A-Fa-f]{12}(?:_force_\\d{14})?)?$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    if (!match.Success) return slotName;
    var date = match.Groups["date"].Value;
    return DateTime.TryParseExact(date, new[] { "yyyyMMdd", "ddMMyyyy" },
        CultureInfo.InvariantCulture, DateTimeStyles.None, out _)
        ? match.Groups["base"].Value : slotName;
}
