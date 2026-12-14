using System.Net;
using Dapper;
using Otteretro.Catalog;

namespace Otteretro.Tests;

/// <summary>F1.8 con Steam e IGDB falsos.</summary>
[Collection("FakeHttp")]
public class SteamTests
{
    const string LoginUsers = """
        "users"
        {
            "76561190000000001"
            {
                "AccountName"   "otra"
                "MostRecent"    "0"
            }
            "76561190000000002"
            {
                "AccountName"   "yo"
                "MostRecent"    "1"
            }
        }
        """;

    sealed class FakeServers : HttpMessageHandler
    {
        public string? SteamQuery;
        public string Family = """{ "apps": [] }""";
        public bool FamilyDown;
        public string? StoreItems;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var url = request.RequestUri!.AbsoluteUri;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            string? json = null;
            if (url.StartsWith(Steam.OwnedGamesUrl))
            {
                SteamQuery = request.RequestUri.Query;
                json = """
                    { "response": { "game_count": 3, "games": [
                        { "appid": 70, "name": "Half-Life", "playtime_forever": 600, "rtime_last_played": 1700000000 },
                        { "appid": 220, "name": "Half-Life 2", "playtime_forever": 0, "rtime_last_played": 0 },
                        { "appid": 999, "name": "Algo que IGDB no tiene", "playtime_forever": 5, "rtime_last_played": 0 } ] } }
                    """;
            }
            if (url.Contains("GenerateAccessTokenForApp")) json = FamilyDown ? null : """{ "response": { "access_token": "acceso" } }""";
            if (url.Contains("GetFamilyGroupForUser")) json = """{ "response": { "family_groupid": "5" } }""";
            if (url.Contains("GetSharedLibraryApps")) json = $$"""{ "response": {{Family}} }""";
            if (url.StartsWith(Steam.StoreItemsUrl)) json = StoreItems;
            return json is null
                ? new HttpResponseMessage(HttpStatusCode.NotFound) { Content = new StringContent("[]") }
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
        }
    }

    readonly FakeServers servers = new();

    public SteamTests()
    {
        Steam.Handler = servers;
    }

    static readonly (string, string)[] Keys = [("steam.apiKey", "clave")];

    // header.{"sub":"76561190000000002"}.firma
    const string Token = "e30.eyJzdWIiOiI3NjU2MTE5MDAwMDAwMDAwMiJ9.x";

    /// <summary>Una colección enlaza cada juego, sin repartir sus horas, y cada uno abre su .exe.</summary>
    [Fact]
    public async Task ACollectionLinksEachGameAndFindsItsExe()
    {
        await using var f = new Fixture(Keys);
        Directory.CreateDirectory(f.Tmp["config"]);
        Steam.LoginUsersPath = Path.Combine(f.Tmp["config"], "loginusers.vdf");
        File.WriteAllText(Steam.LoginUsersPath, LoginUsers);
        var game = Path.Combine(f.Tmp["steamapps"], "common", "Coleccion");
        Directory.CreateDirectory(game);
        File.WriteAllText(Path.Combine(game, "Uno.exe"), "");
        File.WriteAllText(Path.Combine(f.Tmp["steamapps"], "appmanifest_70.acf"), "\"installdir\"  \"Coleccion\"");
        using (var c = f.Db.Open())
            c.Execute("""
                INSERT INTO catalog.saga (id, name) VALUES (1, 'S');
                INSERT INTO catalog.game (id, saga_id, name_es) VALUES (1, 1, 'Uno'), (2, 1, 'Dos');
                INSERT INTO catalog.version (id, game_id, platform) VALUES (1, 1, 'pc'), (2, 2, 'pc');
                INSERT INTO catalog.steam_app (app_id, version_id) VALUES (70, 1), (70, 2);
                """);

        for (var i = 0; i < 2; i++) Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status); // dos veces: no duplica

        using (var c = f.Db.Open())
            Assert.Equal(["1|", "2|"], c.Query<string>("SELECT version_id || '|' || IFNULL(playtime, '') FROM source WHERE store_id = '70' ORDER BY version_id"));
        Assert.Equal(Path.Combine(game, "Uno.exe"), Steam.GameExe(f.Db, "70", 1));
        Assert.Null(Steam.GameExe(f.Db, "70", 2));
    }

    /// <summary>#487: con los nombres reales de los packs de Kingdom Hearts.</summary>
    [Fact]
    public void EachGameOfAPackFindsItsExe()
    {
        var first = Steam.Match([(1, "Kingdom Hearts Final Mix"), (2, "Kingdom Hearts: Chain of Memories"), (3, "Kingdom Hearts II"), (4, "Kingdom Hearts Birth by Sleep")],
            ["KINGDOM HEARTS Birth by Sleep FINAL MIX.exe", "KINGDOM HEARTS FINAL MIX.exe", "KINGDOM HEARTS HD 1.5+2.5 Launcher.exe", "KINGDOM HEARTS HD 1.5+2.5 ReMIX.exe",
             "KINGDOM HEARTS II FINAL MIX.exe", "KINGDOM HEARTS Re_Chain of Memories.exe", "KINGDOM HEARTS Theater.exe", "WaitTitleProject.exe"]);
        Assert.Equal(["KINGDOM HEARTS FINAL MIX.exe", "KINGDOM HEARTS Re_Chain of Memories.exe", "KINGDOM HEARTS II FINAL MIX.exe", "KINGDOM HEARTS Birth by Sleep FINAL MIX.exe"],
            new long[] { 1, 2, 3, 4 }.Select(v => first[v]));

        var second = Steam.Match([(5, "Kingdom Hearts 3D: Dream Drop Distance"), (6, "Kingdom Hearts 0.2: Birth by Sleep - A Fragmentary Passage")],
            ["KINGDOM HEARTS Dream Drop Distance.exe", "KINGDOM HEARTS HD 2.8 Final Chapter Prologue.exe", "KINGDOM HEARTS HD 2.8 Launcher.exe", "WaitTitleProject.exe"]);
        Assert.Equal("KINGDOM HEARTS Dream Drop Distance.exe", second[5]);
        Assert.Equal("KINGDOM HEARTS HD 2.8 Final Chapter Prologue.exe", second[6]);

        // Un pack con un solo programa (un emulador): no se adivina.
        Assert.Empty(Steam.Match([(7, "Golden Axe"), (8, "Comix Zone")], ["SEGAGenesisClassics.exe"]));
    }

    /// <summary>Programas, playtests y builds de prueba sin página no se listan; si la tienda falla, no se borra nada.</summary>
    [Fact]
    public async Task ToolsAndPlaytestsAreNotListed()
    {
        await using var f = new Fixture(Keys);
        Steam.LoginUsersPath = f.Tmp["loginusers.vdf"];
        File.WriteAllText(Steam.LoginUsersPath, LoginUsers);
        string Listed()
        {
            using var c = f.Db.Open();
            return string.Join(",", c.Query<long>("SELECT CAST(store_id AS INTEGER) FROM source ORDER BY 1"));
        }

        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status); // la tienda no responde
        Assert.Equal("70,220,999", Listed());

        servers.StoreItems = """{ "response": { "store_items": [ { "appid": 70, "type": 0 }, { "appid": 220, "type": 6 } ] } }""";
        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status);
        Assert.Equal("70,999", Listed()); // 999 no tiene página y su nombre no es de prueba: se queda
    }

    /// <summary>#479: entran los juegos prestados (no los tuyos ni los no compartibles), se quitan al dejar de prestarse y un fallo no borra.</summary>
    [Fact]
    public async Task FamilyLibraryIsAddedRemovedAndKeptOnFailure()
    {
        await using var f = new Fixture([.. Keys, (SteamFamily.Credential, Token)]);
        Steam.LoginUsersPath = f.Tmp["loginusers.vdf"];
        File.WriteAllText(Steam.LoginUsersPath, LoginUsers);
        servers.Family = """
            { "apps": [ { "appid": 70, "name": "Half-Life", "app_type": 1 },
                        { "appid": 400, "name": "Portal", "app_type": 1 },
                        { "appid": 401, "name": "No compartible", "app_type": 1, "exclude_reason": 3 },
                        { "appid": 402, "name": "Una herramienta", "app_type": 4 } ] }
            """;
        string Shared()
        {
            using var c = f.Db.Open();
            return string.Join(",", c.Query<string>("SELECT store_id FROM source WHERE family_shared = 1 ORDER BY store_id"));
        }

        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status);
        Assert.Equal("400", Shared()); // el 70 es tuyo

        servers.FamilyDown = true;
        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status);
        Assert.Equal("400", Shared());
        Assert.True(Steam.Library(f.Db, f.Credentials).FamilyFailed);

        servers.FamilyDown = false;
        servers.Family = """{ "apps": [] }""";
        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status);
        Assert.Equal("", Shared());
        Assert.False(Steam.Library(f.Db, f.Credentials).FamilyFailed);
    }

    /// <summary>Listo cuando de F1.8: después de sincronizar, Half-Life sale como «lo tengo» con sus horas.</summary>
    [Fact]
    public async Task AfterSyncHalfLifeIsOwnedWithItsHours()
    {
        await using var f = new Fixture(Keys);
        Steam.LoginUsersPath = f.Tmp["loginusers.vdf"];
        File.WriteAllText(Steam.LoginUsersPath, LoginUsers);
        using (var c = f.Db.Open())
            c.Execute("""
                INSERT INTO catalog.saga (id, name) VALUES (1, 'Half-Life');
                INSERT INTO catalog.game (id, saga_id, name_es) VALUES (1, 1, 'Half-Life'), (2, 1, 'Half-Life 2');
                INSERT INTO catalog.version (id, game_id, platform, steam_app_id) VALUES (1, 1, 'pc', 70), (2, 2, 'pc', 220);
                """);

        Assert.Equal("done", (await f.Run(Steam.EnqueueSync(f.Db))).Status);
        Assert.Contains("steamid=76561190000000002", servers.SteamQuery);

        using (var c = f.Db.Open())
            Assert.Equal(3, c.ExecuteScalar<int>("SELECT count(*) FROM source WHERE store = 'steam'"));

        using var db = f.Db.Open();
        var halfLife = db.QuerySingle<(string Name, string Saga, long Playtime, string LastPlayed)>("""
            SELECT g.name_es, s.name, o.playtime, o.last_played FROM source o
            JOIN version v ON v.id = o.version_id JOIN game g ON g.id = v.game_id JOIN saga s ON s.id = g.saga_id
            WHERE o.store_id = '70'
            """);
        Assert.Equal(("Half-Life", "Half-Life", 600L), (halfLife.Name, halfLife.Saga, halfLife.Playtime));
        Assert.StartsWith("2023-11-14", halfLife.LastPlayed);
        Assert.Equal("Half-Life 2", db.ExecuteScalar<string>("SELECT g.name_es FROM source o JOIN version v ON v.id = o.version_id JOIN game g ON g.id = v.game_id WHERE o.store_id = '220'"));
        // Lo que IGDB no conoce sigue apareciendo, con su nombre de Steam.
        Assert.Equal("Algo que IGDB no tiene", db.ExecuteScalar<string>("SELECT name FROM source WHERE store_id = '999' AND version_id IS NULL"));
    }

    [Fact]
    public async Task WithoutKeyOrAccountTheTaskSaysWhy()
    {
        await using (var f = new Fixture())
            Assert.Equal("tasks.steam.noKey", (await f.Run(Steam.EnqueueSync(f.Db))).Detail!.Code);
        await using (var f = new Fixture(Keys))
        {
            Steam.LoginUsersPath = f.Tmp["no-existe.vdf"];
            Assert.Equal("tasks.steam.noAccount", (await f.Run(Steam.EnqueueSync(f.Db))).Detail!.Code);
        }
    }
}
