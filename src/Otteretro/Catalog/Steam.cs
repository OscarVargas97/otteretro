using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Otteretro.Api;
using Otteretro.App;
using Otteretro.Data;

namespace Otteretro.Catalog;

/// <param name="Shared">Cuántos juegos hay prestados.</param>
public record SteamLibrary(bool HasKey, string? SyncedAt, bool Syncing, bool FamilyConnected, bool FamilyFailed, long Shared);

/// <summary>
/// Lo comprado en Steam como «lo tengo · versión PC», con horas y última vez (F1.8, §6.6). Tarea `steam.sync`:
/// lee la cuenta detectada en loginusers.vdf, pide `GetOwnedGames` y guarda cada juego como origen de tienda.
/// Lo que no está en el catálogo aparece igual en tu colección, sin datos del catálogo.
/// </summary>
public static partial class Steam
{
    public const string OwnedGamesUrl = "https://api.steampowered.com/IPlayerService/GetOwnedGames/v1/";

    /// <summary>Para las pruebas: el manejador HTTP falso y la ruta de un loginusers.vdf de ejemplo.</summary>
    public static HttpMessageHandler? Handler { get; set; }
    public static string? LoginUsersPath { get; set; }

    static readonly HttpClient Shared = new() { Timeout = TimeSpan.FromSeconds(30) };

    record Owned(OwnedResponse? Response);
    record OwnedResponse(OwnedGame[]? Games);
    record OwnedGame(long Appid, string? Name, long PlaytimeForever, long RtimeLastPlayed);
    /// <summary>Encola la sincronización; si ya hay una esperando o en curso, es esa.</summary>
    public static long EnqueueSync(Database db) => Pending(db) ?? TaskQueue.Enqueue(db, "steam.sync", "{}");

    static long? Pending(Database db)
    {
        using var c = db.Open();
        return c.ExecuteScalar<long?>("SELECT id FROM task WHERE kind = 'steam.sync' AND status IN ('queued', 'running') LIMIT 1");
    }

    public static HttpClient Http() => Handler is null ? Shared : new HttpClient(Handler);

    public static SteamLibrary Library(Database db, Credentials credentials)
    {
        using var c = db.Open();
        var settings = c.Query<(string Name, string Value)>("SELECT name, value FROM setting WHERE machine_id = '' AND name LIKE 'steam.%'")
            .ToDictionary(x => x.Name, x => x.Value);
        return new(!string.IsNullOrEmpty(credentials.Read("steam.apiKey")), settings.GetValueOrDefault(SyncedAt), Pending(db) is not null,
            credentials.Read(SteamFamily.Credential) is not null, settings.GetValueOrDefault(FamilyFailed) == "1",
            c.ExecuteScalar<long>("SELECT count(*) FROM source WHERE kind = 'store' AND store = 'steam' AND family_shared = 1"));
    }

    /// <summary>Deja de pedir el préstamo familiar y quita lo que venía prestado.</summary>
    public static void DisconnectFamily(Database db, Credentials credentials)
    {
        credentials.Delete(SteamFamily.Credential);
        using var c = db.Open();
        c.Execute("DELETE FROM source WHERE kind = 'store' AND store = 'steam' AND family_shared = 1");
        c.Execute("DELETE FROM setting WHERE machine_id = '' AND name = @FamilyFailed", new { FamilyFailed });
    }

    const string SyncedAt = "steam.syncedAt";
    const string FamilyFailed = "steam.familyFailed";

    public static async Task Sync(TaskRun run, CancellationToken ct)
    {
        var key = run.Credentials.Read("steam.apiKey");
        if (string.IsNullOrEmpty(key)) throw new TaskException(ApiError.Of("tasks.steam.noKey"));
        var account = DetectAccount(LoginUsers()) ?? throw new TaskException(ApiError.Of("tasks.steam.noAccount"));

        // La clave va en la URL: por eso no pasa por api_cache y nunca se escribe la URL en un error o en el log.
        var http = Http();
        using var response = await http.GetAsync($"{OwnedGamesUrl}?key={Uri.EscapeDataString(key)}&steamid={account}&include_appinfo=1&include_played_free_games=1", ct);
        if (response.StatusCode is System.Net.HttpStatusCode.Unauthorized or System.Net.HttpStatusCode.Forbidden)
            throw new TaskException(ApiError.Of("tasks.steam.badKey"));
        if (!response.IsSuccessStatusCode) throw new TaskException(ApiError.Of("tasks.steam.failed", ("status", ((int)response.StatusCode).ToString())));
        var games = JsonSerializer.Deserialize<Owned>(await response.Content.ReadAsStringAsync(ct), new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower })
            ?.Response?.Games ?? [];

        // Si el préstamo falla (token vencido, Steam caído), lo tuyo se guarda igual y lo prestado queda como estaba.
        List<(long AppId, string? Name)>? family = null;
        var failed = false;
        if (run.Credentials.Read(SteamFamily.Credential) is { } token)
            try { family = await SteamFamily.Shared(http, token, ct); }
            catch (Exception e) when (e is HttpRequestException or JsonException)
            {
                failed = true;
                run.Log(ApiError.Of("tasks.steam.familyFailed"), "warn");
            }

        // Programas y playtests no son juegos: ni se guardan ni se quedan.
        var all = games.Select(g => (g.Appid, g.Name)).Concat(family ?? []).ToList();
        var hidden = await NotGames(http, all, ct);
        games = games.Where(g => !hidden.Contains(g.Appid)).ToArray();
        family = family?.Where(a => !hidden.Contains(a.AppId)).ToList();

        using (var c = run.Db.Open())
        using (var t = c.BeginTransaction())
        {
            c.Execute("DELETE FROM source WHERE kind = 'store' AND store = 'steam' AND store_id IN @ids", new { ids = hidden.Select(x => x.ToString()).ToArray() }, t);
            foreach (var g in games)
            {
                var row = new { id = g.Appid.ToString(), g.Name, g.PlaytimeForever, last = g.RtimeLastPlayed > 0 ? DateTimeOffset.FromUnixTimeSeconds(g.RtimeLastPlayed).UtcDateTime.ToString("O") : null };
                if (c.Execute("UPDATE source SET name = @Name, playtime = @PlaytimeForever, last_played = @last, family_shared = 0 WHERE kind = 'store' AND store = 'steam' AND store_id = @id", row, t) == 0)
                    c.Execute("INSERT INTO source (kind, store, store_id, name, playtime, last_played) VALUES ('store', 'steam', @id, @Name, @PlaytimeForever, @last)", row, t);
            }
            if (family is not null)
            {
                var owned = games.Select(g => g.Appid).ToHashSet();
                var shared = family.Where(a => !owned.Contains(a.AppId)).ToList();
                c.Execute("DELETE FROM source WHERE kind = 'store' AND store = 'steam' AND family_shared = 1 AND store_id NOT IN @ids",
                    new { ids = shared.Select(a => a.AppId.ToString()).ToArray() }, t);
                foreach (var (appId, name) in shared)
                {
                    var row = new { id = appId.ToString(), name };
                    if (c.Execute("UPDATE source SET name = @name, family_shared = 1 WHERE kind = 'store' AND store = 'steam' AND store_id = @id", row, t) == 0)
                        c.Execute("INSERT INTO source (kind, store, store_id, name, family_shared) VALUES ('store', 'steam', @id, @name, 1)", row, t);
                }
            }
            foreach (var (name, value) in new[] { (SyncedAt, DateTime.UtcNow.ToString("O")), (FamilyFailed, failed ? "1" : "0") })
                c.Execute("INSERT INTO setting (machine_id, name, value) VALUES ('', @name, @value) ON CONFLICT (name, machine_id) DO UPDATE SET value = excluded.value",
                    new { name, value }, t);
            Link(c, t);
            t.Commit();
        }
        run.Report(100, ApiError.Of("tasks.steam.synced", ("count", games.Length.ToString())));
    }

    public const string StoreItemsUrl = "https://api.steampowered.com/IStoreBrowseService/GetItems/v1/";
    const int Software = 6, Playtest = 12;

    /// <summary>
    /// Lo que no es un juego según la tienda: programas y playtests. Sin página (no tiene tipo) solo si el nombre lo dice, porque un juego
    /// retirado de la tienda tampoco la tiene. Si la tienda no responde, no se oculta nada.
    /// </summary>
    static async Task<HashSet<long>> NotGames(HttpClient http, List<(long AppId, string? Name)> apps, CancellationToken ct)
    {
        var hidden = new HashSet<long>();
        try
        {
            foreach (var batch in apps.Chunk(100))
            {
                var query = JsonSerializer.Serialize(new
                {
                    ids = batch.Select(a => new { appid = a.AppId }),
                    context = new { language = "english", country_code = "US" },
                });
                using var response = await http.GetAsync($"{StoreItemsUrl}?input_json={Uri.EscapeDataString(query)}", ct);
                if (!response.IsSuccessStatusCode) return [];
                using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                if (!json.RootElement.GetProperty("response").TryGetProperty("store_items", out var items)) return [];
                var types = items.EnumerateArray().Where(i => i.TryGetProperty("type", out _) && i.TryGetProperty("appid", out _))
                    .ToDictionary(i => i.GetProperty("appid").GetInt64(), i => i.GetProperty("type").GetInt32());
                foreach (var (id, name) in batch)
                    if (types.TryGetValue(id, out var type) ? type is Software or Playtest : TestBuild().IsMatch(name ?? "")) hidden.Add(id);
            }
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
        return hidden;
    }

    [GeneratedRegex(@"\bplaytest\b|\bPTS\b|\bstaging branch\b|\btest server\b", RegexOptions.IgnoreCase)]
    private static partial Regex TestBuild();

    /// <summary>
    /// Enlaza lo de Steam con sus versiones de PC: las que dice el catálogo en `steam_app` (ediciones y colecciones, con una fila por
    /// juego) y, si no dice nada, la que tiene ese `steam_app_id`. Las horas de una colección no son de cada juego: se quitan.
    /// </summary>
    public static void Link(Microsoft.Data.Sqlite.SqliteConnection c, Microsoft.Data.Sqlite.SqliteTransaction? t = null)
    {
        var mapped = c.Query<(long AppId, long VersionId)>("SELECT a.app_id, a.version_id FROM steam_app a JOIN version v ON v.id = a.version_id", transaction: t)
            .ToLookup(a => a.AppId.ToString(), a => a.VersionId);
        var single = c.Query<(long AppId, long Id)>("SELECT steam_app_id, id FROM version WHERE platform IN ('pc', 'pcvr') AND steam_app_id IS NOT NULL ORDER BY platform", transaction: t)
            .ToLookup(v => v.AppId.ToString(), v => v.Id);
        var rows = c.Query<(long Id, long? VersionId, string StoreId)>("SELECT id, version_id, store_id FROM source WHERE kind = 'store' AND store = 'steam'", transaction: t);
        foreach (var app in rows.GroupBy(r => r.StoreId))
        {
            var targets = mapped[app.Key].Any() ? mapped[app.Key].Order().ToList() : single[app.Key].Take(1).ToList();
            if (targets.Count == 0) continue;
            var first = app.First().Id;
            if (!app.Select(r => r.VersionId ?? 0).Order().SequenceEqual(targets))
            {
                c.Execute("UPDATE source SET version_id = @version WHERE id = @first", new { version = targets[0], first }, t);
                c.Execute("DELETE FROM source WHERE kind = 'store' AND store = 'steam' AND store_id = @id AND id <> @first", new { id = app.Key, first }, t);
                foreach (var version in targets.Skip(1))
                    c.Execute("""
                        INSERT INTO source (kind, store, store_id, name, family_shared, version_id)
                        SELECT kind, store, store_id, name, family_shared, @version FROM source WHERE id = @first
                        """, new { version, first }, t);
            }
            if (targets.Count > 1)
                c.Execute("UPDATE source SET playtime = NULL, last_played = NULL WHERE kind = 'store' AND store = 'steam' AND store_id = @id", new { id = app.Key }, t);
        }
    }

    /// <summary>Para las pruebas: si el cliente de Steam está abierto.</summary>
    public static Func<bool> Running { get; set; } = () => System.Diagnostics.Process.GetProcessesByName("steam").Length > 0;

    /// <summary>El .exe de un juego dentro de un pack instalado, o null si no se sabe con seguridad (se abre el pack).</summary>
    public static string? GameExe(Database db, string appId, long version)
    {
        List<(long Version, string Name)> games;
        using (var c = db.Open())
            games = c.Query<(long, string)>("SELECT v.id, g.name_es FROM steam_app a JOIN version v ON v.id = a.version_id JOIN game g ON g.id = v.game_id WHERE a.app_id = @appId", new { appId }).ToList();
        if (games.Count < 2 || InstallFolder(appId) is not { } folder || !Directory.Exists(folder)) return null;
        var exes = Directory.GetFiles(folder, "*.exe").Select(f => Path.GetFileName(f)).ToList();
        return Match(games, exes).TryGetValue(version, out var exe) ? Path.Combine(folder, exe) : null;
    }

    /// <summary>
    /// Qué .exe es cada juego de un pack, por nombre: mismas palabras; si no, todas las del .exe dentro del título; y si al final queda un
    /// solo juego y un solo .exe de la misma serie, ese. Lanzadores e instaladores no cuentan.
    /// </summary>
    public static Dictionary<long, string> Match(IReadOnlyList<(long Version, string Name)> games, IReadOnlyList<string> exes)
    {
        static List<string> Words(string text) => Regex.Split(text.ToLowerInvariant(), "[^a-z0-9]+")
            .Where(w => w.Length > 0 && w is not ("the" or "re" or "hd" or "remix" or "final" or "mix")).ToList();
        var left = games.ToDictionary(g => g.Version, g => Words(g.Name));
        var free = exes.Where(e => !Regex.IsMatch(e, "launcher|theater|waittitle|unins|setup|crash|redist|config", RegexOptions.IgnoreCase))
            .ToDictionary(e => e, e => Words(Path.GetFileNameWithoutExtension(e)));
        var found = new Dictionary<long, string>();
        void Take(Func<List<string>, List<string>, bool> fits)
        {
            var pairs = left.SelectMany(g => free.Where(e => e.Value.Count > 0 && fits(e.Value, g.Value)).Select(e => (g.Key, e.Key))).ToList();
            foreach (var (game, exe) in pairs.Where(p => pairs.Count(x => x.Item1 == p.Item1) == 1 && pairs.Count(x => x.Item2 == p.Item2) == 1))
            {
                found[game] = exe;
                left.Remove(game);
                free.Remove(exe);
            }
        }
        Take((exe, game) => exe.Order().SequenceEqual(game.Order()));
        Take((exe, game) => !exe.Except(game).Any());
        if (found.Count > 0 && left.Count == 1) Take((exe, game) => game.Count > 0 && exe[0] == game[0]);
        return found;
    }

    static string? InstallFolder(string appId)
    {
        if (LoginUsers() is not { } vdf || Path.GetDirectoryName(Path.GetDirectoryName(vdf)) is not { } root) return null;
        var list = Path.Combine(root, "steamapps", "libraryfolders.vdf");
        var libraries = new[] { root }.Concat(File.Exists(list)
            ? VdfValue("path").Matches(File.ReadAllText(list)).Select(m => m.Groups[1].Value.Replace(@"\\", @"\")) : []);
        foreach (var library in libraries)
        {
            var manifest = Path.Combine(library, "steamapps", $"appmanifest_{long.Parse(appId)}.acf");
            if (File.Exists(manifest) && Regex.Match(File.ReadAllText(manifest), "\"installdir\"\\s*\"([^\"]+)\"") is { Success: true } m)
                return Path.GetFullPath(Path.Combine(library, "steamapps", "common", m.Groups[1].Value));
        }
        return null;
    }

    static Regex VdfValue(string key) => new($"\"{key}\"\\s*\"([^\"]+)\"");

    /// <summary>La cuenta con la que se entró por última vez (MostRecent), o la primera; null si no hay Steam.</summary>
    public static string? DetectAccount(string? vdfPath)
    {
        if (vdfPath is null || !File.Exists(vdfPath)) return null;
        var users = UserBlock().Matches(File.ReadAllText(vdfPath)).Select(m => (Id: m.Groups[1].Value, Body: m.Groups[2].Value)).ToList();
        return users.Where(u => MostRecent().IsMatch(u.Body)).Concat(users).Select(u => u.Id).FirstOrDefault();
    }

    /// <summary>El nombre de usuario (AccountName) de una cuenta: así la elige Steam ROM Manager.</summary>
    public static string? AccountName(string vdfPath, string id) =>
        UserBlock().Matches(File.ReadAllText(vdfPath)).FirstOrDefault(m => m.Groups[1].Value == id) is { } m
            && AccountNameField().Match(m.Groups[2].Value) is { Success: true } name ? name.Groups[1].Value : null;

    /// <summary>El loginusers.vdf de este equipo (o el de las pruebas); la carpeta de Steam es la de dos niveles arriba.</summary>
    public static string? LoginUsers() => LoginUsersPath ?? DefaultLoginUsersPath();

    // ponytail: rutas por defecto de Steam; si está en otro lugar se suma un ajuste cuando aparezca el caso.
    static string? DefaultLoginUsersPath()
    {
        string? root = null;
        if (OperatingSystem.IsWindows())
            root = Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamPath", null) as string
                   ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Steam");
        else
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            root = new[] { ".local/share/Steam", ".steam/steam" }.Select(p => Path.Combine(home, p)).FirstOrDefault(Directory.Exists);
        }
        return root is null ? null : Path.Combine(root, "config", "loginusers.vdf");
    }

    [GeneratedRegex("\"(\\d{17})\"\\s*\\{([^}]*)\\}")]
    private static partial Regex UserBlock();

    [GeneratedRegex("\"AccountName\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase)]
    private static partial Regex AccountNameField();

    [GeneratedRegex("\"MostRecent\"\\s*\"1\"", RegexOptions.IgnoreCase)]
    private static partial Regex MostRecent();
}
