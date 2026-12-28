using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CmlLib.Core.Auth;

namespace Meowcrafting;

/// <summary>Shown to the player while a device-code sign-in waits for them.</summary>
public sealed record SignInCode(string Code, string Url);

/// <summary>
/// Microsoft sign-in with the device-code flow: the player opens microsoft.com/link and types
/// a short code, which works the same on Windows, macOS and Linux without an embedded browser.
///
/// With no client ID configured it uses the Minecraft Launcher's public client on login.live.com.
/// Once our own Azure app is approved for Minecraft, putting its ID in channel.json switches to
/// the Microsoft identity platform; nothing else changes.
/// </summary>
internal sealed class MicrosoftLogin
{
    private const string MojangClientId = "00000000402b5328";

    private readonly string _clientId;
    private readonly bool _azure;
    private readonly string _cacheFile;
    private readonly HttpClient _http;

    public MicrosoftLogin(string? clientId, string settingsDir)
    {
        _azure = !string.IsNullOrWhiteSpace(clientId);
        _clientId = _azure ? clientId!.Trim() : MojangClientId;
        _cacheFile = Path.Combine(settingsDir, "account.dat");
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MeowcraftingLauncher/1.0");
    }

    private string DeviceCodeUrl => _azure
        ? "https://login.microsoftonline.com/consumers/oauth2/v2.0/devicecode"
        : "https://login.live.com/oauth20_connect.srf";
    private string TokenUrl => _azure
        ? "https://login.microsoftonline.com/consumers/oauth2/v2.0/token"
        : "https://login.live.com/oauth20_token.srf";
    private string Scope => _azure ? "XboxLive.signin offline_access" : "service::user.auth.xboxlive.com::MBI_SSL";
    // Azure tokens need the "d=" prefix for Xbox Live; login.live.com tickets are sent as-is.
    private string RpsTicket(string msToken) => _azure ? "d=" + msToken : msToken;

    /// <summary>The cached account's name, if the player has signed in before.</summary>
    public string? CachedName => LoadCache()?.Name;

    public void SignOut()
    {
        try { File.Delete(_cacheFile); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    public async Task<MSession> SignInAsync(Action<SignInCode> showCode, CancellationToken token)
    {
        var cache = LoadCache();
        if (cache != null && cache.ClientId == _clientId)
        {
            // Minecraft tokens last 24 hours; reuse one with at least an hour left.
            if (cache.McExpires > DateTimeOffset.UtcNow.AddHours(1) && !string.IsNullOrEmpty(cache.McToken))
                return Session(cache);
            if (!string.IsNullOrEmpty(cache.RefreshToken))
            {
                try
                {
                    var refreshed = await PostFormAsync(TokenUrl, new()
                    {
                        ["client_id"] = _clientId,
                        ["grant_type"] = "refresh_token",
                        ["refresh_token"] = cache.RefreshToken,
                        ["scope"] = Scope,
                    }, token);
                    if (refreshed["access_token"] is { } at)
                        return await FinishAsync(at.GetValue<string>(), refreshed["refresh_token"]?.GetValue<string>() ?? cache.RefreshToken, token);
                }
                catch (Exception e) when (e is HttpRequestException or MicrosoftLoginException or JsonException)
                {
                    // Refresh token expired or revoked: fall through to a fresh sign-in.
                }
            }
        }

        var device = await PostFormAsync(DeviceCodeUrl, new()
        {
            ["client_id"] = _clientId,
            ["scope"] = Scope,
            ["response_type"] = "device_code",
        }, token);
        string deviceCode = Str(device, "device_code");
        string userCode = Str(device, "user_code");
        string url = device["verification_uri"]?.GetValue<string>() ?? "https://www.microsoft.com/link";
        int interval = Math.Max(device["interval"]?.GetValue<int>() ?? 5, 1);
        int expiresIn = device["expires_in"]?.GetValue<int>() ?? 900;
        showCode(new SignInCode(userCode, url));

        var deadline = DateTimeOffset.UtcNow.AddSeconds(expiresIn);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromSeconds(interval), token);
            JsonObject poll;
            try
            {
                poll = await PostFormAsync(TokenUrl, new()
                {
                    ["client_id"] = _clientId,
                    ["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code",
                    ["device_code"] = deviceCode,
                }, token, allowError: true);
            }
            catch (Exception e) when (e is HttpRequestException or OperationCanceledException && !token.IsCancellationRequested)
            {
                continue; // One lost request shouldn't end the sign-in: ask again until the code expires.
            }
            var error = poll["error"]?.GetValue<string>();
            if (error is null && poll["access_token"] is { } at)
                return await FinishAsync(at.GetValue<string>(), poll["refresh_token"]?.GetValue<string>(), token);
            switch (error)
            {
                case "authorization_pending": continue;
                case "slow_down": interval += 5; continue;
                case "authorization_declined":
                case "access_denied": throw new MicrosoftLoginException(MicrosoftLoginError.Declined);
                case "expired_token": throw new MicrosoftLoginException(MicrosoftLoginError.Expired);
                default: throw new MicrosoftLoginException(MicrosoftLoginError.Other, poll["error_description"]?.GetValue<string>() ?? error);
            }
        }
        throw new MicrosoftLoginException(MicrosoftLoginError.Expired);
    }

    // Microsoft token → Xbox Live → XSTS → Minecraft token → profile.
    private async Task<MSession> FinishAsync(string msToken, string? refreshToken, CancellationToken token)
    {
        var xbl = await PostJsonAsync("https://user.auth.xboxlive.com/user/authenticate", new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["AuthMethod"] = "RPS",
                ["SiteName"] = "user.auth.xboxlive.com",
                ["RpsTicket"] = RpsTicket(msToken),
            },
            ["RelyingParty"] = "http://auth.xboxlive.com",
            ["TokenType"] = "JWT",
        }, token);
        string xblToken = Str(xbl, "Token");

        using var xstsResponse = await _http.PostAsJsonAsync("https://xsts.auth.xboxlive.com/xsts/authorize", new JsonObject
        {
            ["Properties"] = new JsonObject
            {
                ["SandboxId"] = "RETAIL",
                ["UserTokens"] = new JsonArray(xblToken),
            },
            ["RelyingParty"] = "rp://api.minecraftservices.com/",
            ["TokenType"] = "JWT",
        }, token);
        var xsts = await ReadJsonAsync(xstsResponse, token);
        if (!xstsResponse.IsSuccessStatusCode)
        {
            long xerr = xsts["XErr"]?.GetValue<long>() ?? 0;
            throw new MicrosoftLoginException(xerr switch
            {
                2148916233 => MicrosoftLoginError.NoXboxProfile,
                2148916235 => MicrosoftLoginError.XboxUnavailableInRegion,
                2148916236 or 2148916237 => MicrosoftLoginError.AdultVerification,
                2148916238 => MicrosoftLoginError.ChildAccount,
                _ => MicrosoftLoginError.Other,
            }, $"Xbox Live HTTP {(int)xstsResponse.StatusCode} {xerr}");
        }
        string xstsToken = Str(xsts, "Token");
        string uhs = xsts["DisplayClaims"]?["xui"]?[0]?["uhs"]?.GetValue<string>()
            ?? throw new MicrosoftLoginException(MicrosoftLoginError.Other, "Xbox Live returned no user hash.");
        string? xuid = xsts["DisplayClaims"]?["xui"]?[0]?["xid"]?.GetValue<string>();

        var mc = await PostJsonAsync("https://api.minecraftservices.com/authentication/login_with_xbox", new JsonObject
        {
            ["identityToken"] = $"XBL3.0 x={uhs};{xstsToken}",
        }, token);
        string mcToken = Str(mc, "access_token");
        int mcExpires = mc["expires_in"]?.GetValue<int>() ?? 86400;

        using var profileRequest = new HttpRequestMessage(HttpMethod.Get, "https://api.minecraftservices.com/minecraft/profile");
        profileRequest.Headers.Authorization = new("Bearer", mcToken);
        using var profileResponse = await _http.SendAsync(profileRequest, token);
        if (profileResponse.StatusCode == System.Net.HttpStatusCode.NotFound)
            throw new MicrosoftLoginException(MicrosoftLoginError.NoMinecraft);
        var profile = await ReadJsonAsync(profileResponse, token);
        if (!profileResponse.IsSuccessStatusCode)
            throw new MicrosoftLoginException(MicrosoftLoginError.Other, $"Minecraft profile HTTP {(int)profileResponse.StatusCode}");

        var cache = new AccountCache
        {
            ClientId = _clientId,
            RefreshToken = refreshToken,
            McToken = mcToken,
            McExpires = DateTimeOffset.UtcNow.AddSeconds(mcExpires),
            Name = Str(profile, "name"),
            Uuid = Str(profile, "id"),
            Xuid = xuid,
        };
        SaveCache(cache);
        return Session(cache);
    }

    private static MSession Session(AccountCache c) => new()
    {
        Username = c.Name,
        UUID = c.Uuid,
        AccessToken = c.McToken,
        UserType = "msa",
        Xuid = c.Xuid,
    };

    // ── HTTP helpers ─────────────────────────────────────────────────────────
    private async Task<JsonObject> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken token, bool allowError = false)
    {
        using var response = await _http.PostAsync(url, new FormUrlEncodedContent(form), token);
        var json = await ReadJsonAsync(response, token);
        if (!response.IsSuccessStatusCode && !allowError)
            throw new MicrosoftLoginException(MicrosoftLoginError.Other,
                json["error_description"]?.GetValue<string>() ?? json["error"]?.GetValue<string>() ?? $"HTTP {(int)response.StatusCode}");
        return json;
    }

    private async Task<JsonObject> PostJsonAsync(string url, JsonObject body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Accept.ParseAdd("application/json");
        using var response = await _http.SendAsync(request, token);
        var json = await ReadJsonAsync(response, token);
        if (!response.IsSuccessStatusCode)
            throw new MicrosoftLoginException(MicrosoftLoginError.Other, $"{new Uri(url).Host} HTTP {(int)response.StatusCode}");
        return json;
    }

    private static async Task<JsonObject> ReadJsonAsync(HttpResponseMessage response, CancellationToken token)
    {
        var text = await response.Content.ReadAsStringAsync(token);
        if (string.IsNullOrWhiteSpace(text)) return new JsonObject();
        try { return JsonNode.Parse(text) as JsonObject ?? new JsonObject(); }
        catch (JsonException) { return new JsonObject(); }
    }

    private static string Str(JsonObject json, string key) =>
        json[key]?.GetValue<string>() is { Length: > 0 } s ? s
            : throw new MicrosoftLoginException(MicrosoftLoginError.Other, $"Missing '{key}' in sign-in response.");

    // ── token cache ──────────────────────────────────────────────────────────
    // Encrypted with DPAPI on Windows. On macOS/Linux the file is readable only by the user.
    private sealed class AccountCache
    {
        public string ClientId { get; set; } = "";
        public string? RefreshToken { get; set; }
        public string McToken { get; set; } = "";
        public DateTimeOffset McExpires { get; set; }
        public string Name { get; set; } = "";
        public string Uuid { get; set; } = "";
        public string? Xuid { get; set; }
    }

    private AccountCache? LoadCache()
    {
        try
        {
            if (!File.Exists(_cacheFile)) return null;
            var bytes = File.ReadAllBytes(_cacheFile);
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Unprotect(bytes, null, DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<AccountCache>(bytes);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private void SaveCache(AccountCache cache)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_cacheFile)!);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(cache);
            if (OperatingSystem.IsWindows())
                bytes = ProtectedData.Protect(bytes, null, DataProtectionScope.CurrentUser);
            var tmp = _cacheFile + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(tmp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(tmp, _cacheFile, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // Not fatal: the player just signs in again next time.
        }
    }
}

internal enum MicrosoftLoginError { Other, Declined, Expired, NoXboxProfile, XboxUnavailableInRegion, AdultVerification, ChildAccount, NoMinecraft }

internal sealed class MicrosoftLoginException(MicrosoftLoginError kind, string? detail = null)
    : Exception(detail ?? kind.ToString())
{
    public MicrosoftLoginError Kind { get; } = kind;
    public string? Detail { get; } = detail;
}
