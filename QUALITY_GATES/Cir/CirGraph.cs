// =====================================================================================
//  Microsoft Graph access for CIR spec download (SharePoint library OpportunitiesSFDocs
//  of the site GlobalProjectManagement). Used by Class_Projects_Quality_Gates.CIR_DownloadFile.
// -------------------------------------------------------------------------------------
//  Authentication: Entra ID app registration, client credentials flow (no user), so it
//  works from a background service.
//
//  Graph permissions (Application, admin consent):
//    - Recommended: Sites.Selected + "read" granted ONLY on GlobalProjectManagement:
//        POST https://graph.microsoft.com/v1.0/sites/{siteId}/permissions
//        { "roles": ["read"],
//          "grantedToIdentities": [{ "application": { "id": "<ClientId>", "displayName": "..." } }] }
//    - Broader alternative: Sites.Read.All or Files.Read.All.
//
//  SECRETS: never in code or in the repository. Read from machine environment variables
//  QG_GRAPH_TENANT_ID / QG_GRAPH_CLIENT_ID / QG_GRAPH_CLIENT_SECRET (CirGraphSettings.FromEnvironment).
// =====================================================================================

using System.Net.Http.Headers;
using System.Text.Json;

namespace QUALITY_GATES.Cir;

public sealed class CirGraphSettings
{
    public string TenantId     { get; init; } = "";   // tenant GUID or domain (grupopremo.com)
    public string ClientId     { get; init; } = "";
    public string ClientSecret { get; init; } = "";   // NEVER in code / repo
    public string SiteHost     { get; init; } = "grupopremo.sharepoint.com";
    public string SitePath     { get; init; } = "/sites/GlobalProjectManagement";
    public string LibraryName  { get; init; } = "OpportunitiesSFDocs";   // URL segment of the library

    /// <summary>Reads the settings from environment variables of the machine running the process.</summary>
    public static CirGraphSettings FromEnvironment() => new()
    {
        TenantId     = Req("QG_GRAPH_TENANT_ID"),
        ClientId     = Req("QG_GRAPH_CLIENT_ID"),
        ClientSecret = Req("QG_GRAPH_CLIENT_SECRET"),
    };

    private static string Req(string name) =>
        Environment.GetEnvironmentVariable(name)
        ?? throw new InvalidOperationException($"Missing environment variable {name}.");
}

/// <summary>Graph helper: cached token and drive id.</summary>
internal static class CirGraph
{
    private const string GraphBase = "https://graph.microsoft.com/v1.0/";

    // Shared HttpClient. It follows the 302 to the pre-signed download URL and drops the
    // Authorization header on the redirect, which is what we want.
    internal static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(5) };

    private static readonly SemaphoreSlim Lock = new(1, 1);
    private static string?  _token;
    private static DateTime _tokenExpiresUtc;
    private static string?  _driveId;

    internal static async Task<HttpResponseMessage> GetAsync(
        HttpClient http, CirGraphSettings s, string relative, CancellationToken ct)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, GraphBase + relative);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await GetTokenAsync(http, s, ct));
        return await http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
    }

    internal static async Task<string> GetDriveIdAsync(HttpClient http, CirGraphSettings s, CancellationToken ct)
    {
        if (_driveId != null) return _driveId;

        using var siteResp = await GetAsync(http, s, $"sites/{s.SiteHost}:{s.SitePath}?$select=id", ct);
        using var siteJson = await ReadJsonOrThrow(siteResp, "site", ct);
        var siteId = siteJson.RootElement.GetProperty("id").GetString();

        using var drivesResp = await GetAsync(http, s, $"sites/{siteId}/drives?$select=id,name,webUrl", ct);
        using var drivesJson = await ReadJsonOrThrow(drivesResp, "drives", ct);
        foreach (var d in drivesJson.RootElement.GetProperty("value").EnumerateArray())
        {
            var webUrl = d.GetProperty("webUrl").GetString() ?? "";
            var name   = d.GetProperty("name").GetString() ?? "";
            if (webUrl.TrimEnd('/').EndsWith("/" + s.LibraryName, StringComparison.OrdinalIgnoreCase)
                || name.Equals(s.LibraryName, StringComparison.OrdinalIgnoreCase))
                return _driveId = d.GetProperty("id").GetString()!;
        }
        throw new InvalidOperationException($"Library '{s.LibraryName}' not found in {s.SitePath}.");
    }

    private static async Task<string> GetTokenAsync(HttpClient http, CirGraphSettings s, CancellationToken ct)
    {
        if (_token != null && DateTime.UtcNow < _tokenExpiresUtc) return _token;
        await Lock.WaitAsync(ct);
        try
        {
            if (_token != null && DateTime.UtcNow < _tokenExpiresUtc) return _token;

            using var body = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"]     = s.ClientId,
                ["client_secret"] = s.ClientSecret,
                ["scope"]         = "https://graph.microsoft.com/.default",
                ["grant_type"]    = "client_credentials",
            });
            using var resp = await http.PostAsync(
                $"https://login.microsoftonline.com/{Uri.EscapeDataString(s.TenantId)}/oauth2/v2.0/token", body, ct);
            using var json = await ReadJsonOrThrow(resp, "token", ct);

            _token = json.RootElement.GetProperty("access_token").GetString();
            var secs = json.RootElement.GetProperty("expires_in").GetInt32();
            _tokenExpiresUtc = DateTime.UtcNow.AddSeconds(secs - 300);
            return _token!;
        }
        finally { Lock.Release(); }
    }

    private static async Task<JsonDocument> ReadJsonOrThrow(HttpResponseMessage r, string what, CancellationToken ct)
    {
        var text = await r.Content.ReadAsStringAsync(ct);
        if (!r.IsSuccessStatusCode)
            throw new InvalidOperationException($"Graph {what} {(int)r.StatusCode}: {(text.Length > 500 ? text[..500] : text)}");
        return JsonDocument.Parse(text);
    }
}
