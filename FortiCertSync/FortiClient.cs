using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

#pragma warning disable IDE0079
#pragma warning disable CA1416

namespace FortiCertSync;

internal sealed class FortiClient
{
    private readonly HttpClient _http;
    private readonly string _baseUrl;

    private FortiClient(HttpClient h, string baseUrl)
    { _http = h; _baseUrl = baseUrl; }

    internal sealed record FortiCert(
        string Name, string Subject, DateTime NotBeforeUtc, DateTime ValidToUtc,
        string Fingerprint, string SerialNumber, string IssuerRaw,
        string Source, string Range, bool Exists, bool IsCa, bool IsLocalCa, string Type, string Status);
    internal sealed record UsageRef(string Path, string Name, string Mkey, string Attribute, bool IsTable);

    public static async Task<FortiClient> CreateAsync(Ini.Section forti, string iniPath)
    {
        var baseUrl = forti.Get("baseUrl")?.TrimEnd('/') ?? throw new Exception("fortigate.baseUrl required");
        var tokenRaw = forti.Get("apiKey") ?? throw new Exception("fortigate.apiKey required");

        var token = tokenRaw.StartsWith("enc:", StringComparison.OrdinalIgnoreCase)
            ? Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(tokenRaw[4..]), null, DataProtectionScope.CurrentUser))
            : tokenRaw;

        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var ping = await h.GetAsync($"{baseUrl}/api/v2/monitor/system/status");
        if (!ping.IsSuccessStatusCode) throw new Exception($"FortiGate auth failed: {(int)ping.StatusCode}");

        if (!tokenRaw.StartsWith("enc:", StringComparison.OrdinalIgnoreCase))
        {
            var enc = "enc:" + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(token), null, DataProtectionScope.CurrentUser));
            Ini.UpdateKeyInPlace(iniPath, "fortigate", "apiKey", enc);
            Logger.Info("API key encrypted in INI (DPAPI CurrentUser).");
        }

        return new FortiClient(h, baseUrl);
    }

    public async Task<List<FortiCert>> ListAvailableCertificatesAsync(string? vdom)
    {
        using var resp = await _http.GetAsync(Url("/api/v2/monitor/system/available-certificates", null, vdom));
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Certificate inventory failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var list = new List<FortiCert>();
        if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var el in results.EnumerateArray())
        {
            var name = GetString(el, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            var exists = GetBool(el, "exists", true);
            var subjectCn = string.Empty;
            if (el.TryGetProperty("subject", out var subject) && subject.ValueKind == JsonValueKind.Object)
                subjectCn = GetString(subject, "CN");
            list.Add(new FortiCert(
                name, subjectCn,
                FromUnix(el, "valid_from"), FromUnix(el, "valid_to"),
                GetString(el, "fingerprint"), GetString(el, "serial_number"), GetString(el, "issuer_raw"),
                GetString(el, "source"), GetString(el, "range"), exists,
                GetBool(el, "is_ca"), GetBool(el, "is_local_ca_cert"),
                GetString(el, "type"), GetString(el, "status")));
        }
        return list;
    }

    public async Task<List<FortiCert>> ListLocalCertsAsync(string? vdom) =>
        (await ListAvailableCertificatesAsync(vdom))
            .Where(c => c.Exists && !c.IsCa && !c.IsLocalCa &&
                        c.Type.Equals("local-cer", StringComparison.OrdinalIgnoreCase) &&
                        c.Source.Equals("user", StringComparison.OrdinalIgnoreCase))
            .ToList();

    public async Task<FortiCert?> GetLocalCertAsync(string name, string? vdom) =>
        (await ListAvailableCertificatesAsync(vdom)).FirstOrDefault(c =>
            c.Exists && c.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    private static string GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty : string.Empty;

    private static bool GetBool(JsonElement element, string property, bool defaultValue = false) =>
        !element.TryGetProperty(property, out var value) ? defaultValue : value.ValueKind == JsonValueKind.True;

    private static DateTime FromUnix(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.MinValue;

    public async Task ImportLocalCertAsync(string? vdom, string mkey, string pfxPass, byte[] pfxBytes)
    {
        using var ms = new MemoryStream();
        using (var jw = new Utf8JsonWriter(ms))
        {
            jw.WriteStartObject();
            jw.WriteString("type", "pkcs12");
            jw.WriteString("certname", mkey);
            jw.WriteString("password", pfxPass);
            jw.WriteString("scope", string.IsNullOrEmpty(vdom) || vdom.Equals("root", StringComparison.OrdinalIgnoreCase) ? "global" : "vdom");
            jw.WriteString("file_content", Convert.ToBase64String(pfxBytes));
            jw.WriteEndObject();
        }

        using var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        var url = Url("/api/v2/monitor/vpn-certificate/local/import", null, vdom);
        var resp = await _http.PostAsync(url, content);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Import cert '{mkey}' failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
    }

    public async Task DeleteLocalCertAsync(string? vdom, string name)
    {
        var url = Url($"/api/v2/cmdb/vpn.certificate/local/{Uri.EscapeDataString(name)}", null, vdom);
        var resp = await _http.DeleteAsync(url);
        if (!resp.IsSuccessStatusCode) throw new Exception($"Delete cert {name} failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        Logger.Info($"Cert '{name}' has no references and was deleted.");
    }

    public async Task<int> RebindAutoAsync(string? vdom, string oldSlotName, string newSlotName)
    {
        if (oldSlotName.Equals(newSlotName, StringComparison.OrdinalIgnoreCase)) return 0;
        var refs = await FindUsageAsync(vdom, oldSlotName);
        if (refs.Count == 0) return 0;

        var edits = 0;
        foreach (var r in refs)
        {
            try
            {
                var cmdbUrl = Url($"/api/v2/cmdb/{r.Path}/{r.Name}/{Uri.EscapeDataString(r.Mkey)}/", null, vdom);
                edits += await PatchOneAsync(cmdbUrl, r.Attribute, r.Mkey, oldSlotName, newSlotName, r.IsTable) ? 1 : 0;
            }
            catch (Exception ex)
            {
                Logger.Error($"[{newSlotName}] Rebound failed: {ex.Message}");
            }
        }
        return edits;
    }

    public async Task<int> FindUsageCountAsync(string? vdom, string mkey)
    {
        var list = await FindUsageAsync(vdom, mkey);
        return list.Count;
    }

    public async Task ImportCaFromPfxAsync(string? vdom, string pfxPass, byte[] pfxBytes, bool force)
    {
        var scope = string.IsNullOrEmpty(vdom) || vdom.Equals("root", StringComparison.OrdinalIgnoreCase) ? "global" : "vdom";
        var collection = X509CertificateLoader.LoadPkcs12Collection(pfxBytes, pfxPass, X509KeyStorageFlags.Exportable);
        var leaf = collection.Cast<X509Certificate2>().FirstOrDefault(c => c.HasPrivateKey);
        if (leaf is null) return;

        var candidates = collection.Cast<X509Certificate2>()
            .Where(c => !WindowsCertService.Sha256FingerprintsEqual(
                WindowsCertService.GetSha256Fingerprint(c), WindowsCertService.GetSha256Fingerprint(leaf)))
            .Where(IsCertificateAuthority)
            .GroupBy(WindowsCertService.GetSha256Fingerprint, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();

        foreach (var ca in candidates)
        {
            var fingerprint = WindowsCertService.GetSha256Fingerprint(ca);
            var inventory = await ListAvailableCertificatesAsync(vdom);
            var exists = inventory.Any(c => c.Exists && (c.IsCa || c.IsLocalCa) &&
                WindowsCertService.Sha256FingerprintsEqual(c.Fingerprint, fingerprint));
            if (exists && !force)
            {
                Logger.Info($"CA certificate already present: {ca.Subject}; import skipped.");
                continue;
            }

            var result = await ImportCaCertAsync(vdom, scope, ca);
            var refreshed = await ListAvailableCertificatesAsync(vdom);
            var verified = refreshed.Any(c => c.Exists && (c.IsCa || c.IsLocalCa) &&
                WindowsCertService.Sha256FingerprintsEqual(c.Fingerprint, fingerprint));
            if (!result.Success && result.ErrorCode != -328)
                throw new Exception(result.Message);
            if (!verified)
                throw new Exception($"CA import verification failed for '{ca.Subject}'. {result.Message}");
            Logger.Info($"CA certificate verified: {ca.Subject} / {fingerprint}");
        }
    }

    #region Internals
    private async Task<(bool Success, int? ErrorCode, string Message)> ImportCaCertAsync(
        string? vdom, string scope, X509Certificate2 caCert)
    {
        var der = caCert.Export(X509ContentType.Cert);
        using var ms = new MemoryStream();
        using (var jw = new Utf8JsonWriter(ms))
        {
            jw.WriteStartObject();
            jw.WriteString("import_method", "file");
            jw.WriteString("scope", scope);
            jw.WriteString("file_content", Convert.ToBase64String(der));
            jw.WriteEndObject();
        }
        using var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var resp = await _http.PostAsync(Url("/api/v2/monitor/vpn-certificate/ca/import", null, vdom), content);
        var body = await resp.Content.ReadAsStringAsync();
        int? errorCode = null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("error", out var error) && error.TryGetInt32(out var parsed))
                errorCode = parsed;
        }
        catch (JsonException) { }
        var message = $"Import CA certificate {caCert.Subject} failed: {(int)resp.StatusCode} {body}";
        if (!resp.IsSuccessStatusCode) Logger.Error(message);
        else Logger.Info($"CA certificate {caCert.Subject} was imported successfully.");
        return (resp.IsSuccessStatusCode, errorCode, message);
    }

    private static bool IsCertificateAuthority(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority == true;

    private string Url(string path, string? query = null, string? vdom = null)
    {
        var hasQ = !string.IsNullOrEmpty(query);
        var sb = new StringBuilder(_baseUrl.Length + path.Length + 32);
        sb.Append(_baseUrl).Append(path);
        if (hasQ) sb.Append('?').Append(query);
        if (!string.IsNullOrWhiteSpace(vdom))
            sb.Append(hasQ ? '&' : '?').Append("vdom=").Append(Uri.EscapeDataString(vdom));
        return sb.ToString();
    }
    private async Task<List<UsageRef>> FindUsageAsync(string? vdom, string mkey)
    {
        var query = $"q_path=vpn.certificate&q_name=local&mkey={Uri.EscapeDataString(mkey)}";
        var url = Url("/api/v2/monitor/system/object/usage", query, vdom);

        using var resp = await _http.GetAsync(url);
        if (!resp.IsSuccessStatusCode)
        {
            Logger.Error($"Failed to enumerate usage references for {mkey}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
            return [];
        }

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var list = new List<UsageRef>();

        if (!doc.RootElement.TryGetProperty("results", out var results)) return list;
        if (!results.TryGetProperty("currently_using", out var usingArr) || usingArr.ValueKind != JsonValueKind.Array) return list;

        foreach (var it in usingArr.EnumerateArray())
        {
            var path = it.TryGetProperty("path", out var p) ? p.GetString() : null;       // e.g. "firewall"
            var name = it.TryGetProperty("name", out var n) ? n.GetString() : null;       // e.g. "ssl-ssh-profile" (location)
            var refMk = it.TryGetProperty("mkey", out var k) ? k.GetString() : null;       // e.g. "multi-cert"
            string attr = (it.TryGetProperty("attribute", out var a) ? a.GetString() : null) ?? "ssl-certificate";
            var isTable = string.Equals((it.TryGetProperty("table_type", out var tt) ? tt.GetString() : null), "table", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(refMk))
                continue;

            list.Add(new UsageRef(path!, name!, refMk!, attr, isTable));
        }

        return list;
    }

    private async Task<bool> PatchOneAsync(string url, string fieldName, string objectMkey, string oldName, string newName, bool isTable)
    {
        if (string.IsNullOrWhiteSpace(fieldName) || string.IsNullOrWhiteSpace(newName)) return false;

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            if (!string.IsNullOrWhiteSpace(objectMkey)) w.WriteString("name", objectMkey);

            if (isTable)
            {
                var existing = await GetExistingListAsync(url, fieldName);
                existing.RemoveAll(s =>
                    string.Equals(s, oldName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(s, newName, StringComparison.OrdinalIgnoreCase));
                existing.Add(newName);

                w.WritePropertyName(fieldName);
                w.WriteStartArray();
                foreach (var n in existing)
                {
                    w.WriteStartObject();
                    w.WriteString("name", n);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteString($"{fieldName}-mode", "replace");
            }
            else
            {
                w.WritePropertyName(fieldName);
                w.WriteStringValue(newName);
            }

            w.WriteEndObject();
            w.Flush();
        }

        var bytes = ms.ToArray();
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        content.Headers.ContentLength = bytes.Length;

        using var req = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        using var resp = await _http.SendAsync(req); // single PUT

        var success = resp.IsSuccessStatusCode;
        if (!success) throw new Exception($"Rebind {fieldName}in {url} failed: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");
        Logger.Info($"Rebound '{fieldName}' in {url} → {newName}");
        return success;
    }

    private async Task<List<string>> GetExistingListAsync(string url, string fieldName)
    {
        using var resp = await _http.GetAsync(url);
        if (!resp.IsSuccessStatusCode)
            throw new Exception($"Failed to enumerate existed {fieldName} in {url}: {(int)resp.StatusCode} {await resp.Content.ReadAsStringAsync()}");

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        if (!root.TryGetProperty("results", out var results))
            throw new Exception($"Failed to enumerate existed {fieldName} in {url}: No Root");

        var obj = results.ValueKind == JsonValueKind.Array
            ? (results.GetArrayLength() > 0 ? results[0] : default)
            : results;

        if (obj.ValueKind != JsonValueKind.Object) throw new Exception($"Failed to enumerate existed {fieldName} in {url}: Incorrect JSON");

        var list = new List<string>();
        if (obj.TryGetProperty(fieldName, out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                var nm = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                if (!string.IsNullOrWhiteSpace(nm)) list.Add(nm!);
            }
        }

        return list;
    }

    #endregion
}
