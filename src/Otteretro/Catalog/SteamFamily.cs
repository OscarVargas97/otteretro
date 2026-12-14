using System.Buffers.Text;
using System.Text.Json;
using Dapper;
using Otteretro.Api;
using Otteretro.App;
using Otteretro.Data;
using QRCoder;

namespace Otteretro.Catalog;

/// <summary><c>pending</c> (con el QR a escanear), <c>done</c>, <c>otherAccount</c> o <c>expired</c>.</summary>
public record SteamLogin(string Status, string? Qr);

/// <summary>
/// El préstamo familiar (§6.6, T1, #479). La clave Web API no lo ve: se inicia sesión una vez escaneando un QR con la app de Steam y
/// queda un token de meses, cifrado. Todo va por la API web, sin abrir otra sesión de cliente de Steam.
/// </summary>
public static class SteamFamily
{
    public const string Credential = "steam.family";
    const string Api = "https://api.steampowered.com/";

    record Pending(string ClientId, string RequestId, string Qr, string Account);
    static Pending? pending;

    public static async Task<SteamLogin> Begin(HttpClient http, string account, CancellationToken ct)
    {
        var r = await Post(http, "IAuthenticationService/BeginAuthSessionViaQR/v1/", new() { ["device_friendly_name"] = "Otteretro", ["platform_type"] = "1" }, ct);
        pending = new(Text(r, "client_id")!, Text(r, "request_id")!, Png(Text(r, "challenge_url")!), account);
        return new("pending", pending.Qr);
    }

    /// <summary>Pregunta si ya escanearon. Solo vale la cuenta detectada en el equipo.</summary>
    public static async Task<SteamLogin> Poll(HttpClient http, Credentials credentials, CancellationToken ct)
    {
        if (pending is not { } p) return new("expired", null);
        JsonElement r;
        try { r = await Post(http, "IAuthenticationService/PollAuthSessionStatus/v1/", new() { ["client_id"] = p.ClientId, ["request_id"] = p.RequestId }, ct); }
        catch (HttpRequestException) { pending = null; return new("expired", null); }
        if (Text(r, "refresh_token") is { Length: > 0 } token)
        {
            pending = null;
            if (SteamId(token) != p.Account) return new("otherAccount", null);
            credentials.Save(Credential, token);
            return new("done", null);
        }
        // Steam cambia el QR cada tanto.
        pending = p = p with
        {
            ClientId = Text(r, "new_client_id") is { Length: > 0 } id ? id : p.ClientId,
            Qr = Text(r, "new_challenge_url") is { Length: > 0 } url ? Png(url) : p.Qr,
        };
        return new("pending", p.Qr);
    }

    /// <summary>Los juegos que te presta tu familia (sin los tuyos ni los que no se pueden compartir).</summary>
    public static async Task<List<(long AppId, string? Name)>> Shared(HttpClient http, string refreshToken, CancellationToken ct)
    {
        var steamId = SteamId(refreshToken) ?? throw new HttpRequestException("token");
        var access = Text(await Post(http, "IAuthenticationService/GenerateAccessTokenForApp/v1/", new() { ["refresh_token"] = refreshToken, ["steamid"] = steamId }, ct), "access_token")
            ?? throw new HttpRequestException("token");
        // El token va en la URL: nunca se escribe la URL en un error ni en el log.
        var group = await Get(http, $"IFamilyGroupsService/GetFamilyGroupForUser/v1/?access_token={Uri.EscapeDataString(access)}&steamid={steamId}", ct);
        if (Text(group, "family_groupid") is not { Length: > 0 } family || family == "0") return [];
        var library = await Get(http, $"IFamilyGroupsService/GetSharedLibraryApps/v1/?access_token={Uri.EscapeDataString(access)}&family_groupid={family}&steamid={steamId}&include_own=false", ct);
        // Sin la lista no se sabe qué prestan: mejor fallar que borrar lo que ya estaba.
        if (!library.TryGetProperty("apps", out var apps)) throw new HttpRequestException("apps");
        return apps.EnumerateArray()
            .Where(a => Number(a, "exclude_reason") == 0 && Number(a, "app_type") == 1)
            .Select(a => (Number(a, "appid"), Text(a, "name"))).ToList();
    }

    /// <summary>El dueño del token: el `sub` de su JWT.</summary>
    public static string? SteamId(string token)
    {
        try
        {
            using var payload = JsonDocument.Parse(Base64Url.DecodeFromChars(token.Split('.')[1]));
            return payload.RootElement.GetProperty("sub").GetString();
        }
        catch (Exception e) when (e is FormatException or JsonException or IndexOutOfRangeException or KeyNotFoundException) { return null; }
    }

    static string Png(string url)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(url, QRCodeGenerator.ECCLevel.M);
        return "data:image/png;base64," + Convert.ToBase64String(new PngByteQRCode(data).GetGraphic(6));
    }

    static async Task<JsonElement> Post(HttpClient http, string path, Dictionary<string, string> form, CancellationToken ct)
    {
        using var response = await http.PostAsync(Api + path, new FormUrlEncodedContent(form), ct);
        return await Read(response, ct);
    }

    static async Task<JsonElement> Get(HttpClient http, string path, CancellationToken ct)
    {
        using var response = await http.GetAsync(Api + path, ct);
        return await Read(response, ct);
    }

    static async Task<JsonElement> Read(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode) throw new HttpRequestException($"{(int)response.StatusCode}", null, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        return json.RootElement.TryGetProperty("response", out var r) ? r.Clone() : throw new HttpRequestException("response");
    }

    static string? Text(JsonElement e, string name) => e.TryGetProperty(name, out var v) ? v.ToString() : null;

    static long Number(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
}
