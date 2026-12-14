using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Dapper;
using Otteretro.Api;
using Otteretro.App;
using Otteretro.Data;

namespace Otteretro.Libraries;

/// <summary>
/// Qué instalar (#268): de la receta de <paramref name="Emulator"/> con <paramref name="Version"/>, de una release ya compilada
/// (<paramref name="Url"/>) o de una carpeta o un zip de este equipo (<paramref name="Path"/>; con <paramref name="Adopt"/>, uno
/// instalado a mano). Sin receta, <paramref name="Name"/> dice cómo se llama su carpeta. <paramref name="Reinstall"/>: una versión
/// registrada que perdió su carpeta vuelve desde la librería (decisión 304). <paramref name="Port"/>: el port del catálogo que se
/// instala (#287); sus juegos reciben un perfil con él. <paramref name="Repo"/>: desde su repo (#350), <paramref name="Url"/> es el
/// archivo elegido de una release y al instalar queda una receta local con <paramref name="Console"/> y el ejecutable
/// (<paramref name="Detect"/>, si el archivo trae varios).
/// </summary>
public record InstallJob(string Emulator, string? Version = null, string? Url = null, string? Path = null, bool Adopt = false,
    string? Name = null, string Kind = "emulator", bool Reinstall = false, long? Port = null, string? Repo = null, string? Console = null, string? Detect = null);

/// <param name="Path">Dónde está instalada; null si su disco no está conectado o la carpeta ya no está (se puede reinstalar).</param>
public record EmulatorInstall(string EmulatorId, string Name, string Kind, string Version, string Origin, string? Url, string? File,
    string? Sha256, string InstalledAt, string? Path)
{
    /// <summary>La versión que usan los perfiles del emulador (decisión 331): la de su perfil por defecto o, sin ella, la más nueva
    /// instalada. Un port, la instalada.</summary>
    public bool InUse { get; init; }

    /// <summary>Su carpeta está pero le falta el programa de su receta (#446): se instala de nuevo desde la receta.</summary>
    public bool Broken { get; init; }
}

/// <summary>
/// Instalar emuladores y ports (§8.0, decisiones 287, 293, 302 a 304 y 324 a 326). Cada versión de un emulador va a
/// `Emuladores\<Emulador>\<versión>` y nunca reemplaza otra; un port tiene una sola, en `Ports\<Port>`, que se reemplaza en el lugar. El archivo original queda en la librería privada, `Libreria\` del disco ★ (se muda con la carpeta de datos, que es
/// lo que define el ★). Una sola copia (decisión 335).
/// </summary>
public static class Installs
{
    public const string Kind = "tools.install";
    /// <summary>Nombre de carpeta de la persona: en español.</summary>
    public const string LibraryFolder = "Libreria";

    /// <summary>Para las pruebas: responde en lugar de internet.</summary>
    public static HttpMessageHandler? Handler { get; set; }

    static readonly JsonSerializerOptions Json = JsonSerializerOptions.Web;

    static string Os => OperatingSystem.IsWindows() ? "windows" : "linux";

    record Target(Recipe? Recipe, string Kind, string Name);

    record Row(string Kind, string Name, string? File, string? Sha256);

    static Row? Registered(Database db, string emulator, string version)
    {
        using var c = db.Open();
        return c.QuerySingleOrDefault<Row>("""
            SELECT e.kind, e.name, i.file, i.sha256 FROM emulator_install i JOIN emulator e ON e.id = i.emulator_id
            WHERE i.emulator_id = @emulator AND i.version = @version
            """, new { emulator, version });
    }

    static Target? Resolve(Database db, InstallJob job)
    {
        if (Recipes.Find(job.Emulator) is { Kind: not "complement" } r) return new(r, r.Kind, r.Name);
        using var c = db.Open();
        if (c.QuerySingleOrDefault<Row>("SELECT kind, name, name AS file, name AS sha256 FROM emulator WHERE id = @Emulator", job) is { } e) return new(null, e.Kind, e.Name);
        return job is { Name: { Length: > 0 } name, Kind: "emulator" or "port" } ? new(null, job.Kind, name) : null;
    }

    internal static bool BadName(string? s) => string.IsNullOrWhiteSpace(s) || s.Trim('.').Length == 0 || s.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0;

    /// <summary>
    /// `Emuladores\<Emulador>\<versión>`, una carpeta aunque sirva a varias consolas (decisión 302). Un port, `Ports\<Port>`, sin la
    /// versión (decisión 324): su versión va en <see cref="Recipes.VersionFile"/>.
    /// </summary>
    static string InstallPath(DiskInfo home, Target t, string version) => t.Kind == "port"
        ? System.IO.Path.Combine(home.Path, Disk.DiskFolders[t.Kind], t.Name)
        : System.IO.Path.Combine(home.Path, Disk.DiskFolders[t.Kind], t.Name, version);

    internal static string ShelfPath(string disk, string kind, string emulator, string version) =>
        System.IO.Path.Combine(disk, LibraryFolder, Disk.DiskFolders[kind], emulator, version);

    /// <summary>Valida y encola la instalación. Devuelve la tarea o el error.</summary>
    public static (long? Task, ApiError? Error) Enqueue(Database db, InstallJob job)
    {
        if (BadName(job.Emulator) || Resolve(db, job) is not { } target || BadName(target.Name)) return (null, ApiError.Of("install.unknownEmulator"));
        var home = Disk.DefaultDisk(db) is { Connected: true } d ? d : null;
        if (job.Reinstall)
        {
            if (home is null) return (null, ApiError.Of("library.notConnected"));
            if (BadName(job.Version) || Registered(db, job.Emulator, job.Version!) is not { File: { } file }) return (null, ApiError.Of("install.notInstalled"));
            // Un port se reinstala sobre la que tenga (decisión 325); un emulador, solo si perdió su carpeta.
            if (target.Kind != "port" && System.IO.Path.Exists(InstallPath(home, target, job.Version!))) return (null, ApiError.Of("install.exists", ("version", job.Version!)));
            if (!File.Exists(System.IO.Path.Combine(ShelfPath(home.Path, target.Kind, job.Emulator, job.Version!), file)))
                return (null, ApiError.Of("install.notInLibrary", ("version", job.Version!)));
            return (TaskQueue.Enqueue(db, Kind, JsonSerializer.Serialize(new InstallJob(job.Emulator, job.Version, Reinstall: true), Json)), null);
        }
        if (job.Path is { } path)
        {
            if (!System.IO.Path.IsPathFullyQualified(path) || !System.IO.Path.Exists(path)) return (null, ApiError.Of("path.notFound"));
            job = job with { Path = Disk.Normalize(path), Url = null, Version = job.Version ?? (Directory.Exists(path) ? Recipes.VersionOf(target.Recipe, path) : null) };
        }
        else if (job.Url is { } url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps) return (null, ApiError.Of("install.badUrl"));
            if (job.Repo is { } repo && (ToolUpdates.Source(repo) is null || job.Detect is { } exe && BadName(exe))) return (null, ApiError.Of("install.badRepo"));
        }
        else if (target.Recipe?.Downloads.Any(d => d.Version == job.Version && d.System == Os) != true)
            return (null, ApiError.Of("install.noDownload"));
        if (BadName(job.Version)) return (null, ApiError.Of("install.noVersion"));
        if (home is null) return (null, ApiError.Of("library.notConnected"));
        var at = InstallPath(home, target, job.Version!);
        if ((Registered(db, job.Emulator, job.Version!) is not null || (target.Kind != "port" && System.IO.Path.Exists(at))) && !Broken(target.Recipe, at))
            return (null, ApiError.Of("install.exists", ("version", job.Version!)));
        return (TaskQueue.Enqueue(db, Kind, JsonSerializer.Serialize(job, Json)), null);
    }

    /// <summary>Lo instalado con su origen, versión y hash, dónde está y cuál está en uso.</summary>
    public static List<EmulatorInstall> List(Database db)
    {
        var onDisk = Recipes.Installed(Disk.ToolRoots(db));
        using var c = db.Open();
        var pinned = c.Query<(string Emulator, string? Version)>("SELECT emulator_id, emulator_version FROM profile WHERE game_version_id IS NULL")
            .ToDictionary(p => p.Emulator, p => p.Version);
        var list = c.Query<EmulatorInstall>("""
            SELECT i.emulator_id AS EmulatorId, e.name, e.kind, i.version, i.origin, i.url, i.file, i.sha256,
                   i.installed_at AS InstalledAt, e.name AS Path
            FROM emulator_install i JOIN emulator e ON e.id = i.emulator_id ORDER BY e.name, i.installed_at
            """).Select(i => i with // Path: se reemplaza por la carpeta en disco (la columna solo le da el tipo a Dapper)
        {
            Path = onDisk.FirstOrDefault(t => t.Kind == i.Kind && t.Name == i.Name && t.Version == i.Version)?.Path,
        }).ToList();
        string? Current(string emulator) =>
            pinned.GetValueOrDefault(emulator) is { } v && list.Any(i => i.EmulatorId == emulator && i.Version == v && i.Kind != "port") ? v
            : list.LastOrDefault(i => i.EmulatorId == emulator && i.Path is not null)?.Version;
        return list.Select(i => i with { InUse = i.Version == Current(i.EmulatorId), Broken = i.Path is not null && Broken(Recipes.Find(i.EmulatorId), i.Path) }).ToList();
    }

    /// <summary>La versión en uso de un emulador; null si no tiene ninguna instalada.</summary>
    public static string? InUse(Database db, string emulator) => List(db).FirstOrDefault(i => i.EmulatorId == emulator && i.InUse)?.Version;

    /// <summary>
    /// El programa de una versión instalada, para «Abrir» en Herramientas (#432): el `detect` de su receta o, sin receta, el .exe
    /// principal de su carpeta.
    /// </summary>
    public static (string? Exe, ApiError? Error) Executable(Database db, string emulator, string version)
    {
        if (List(db).FirstOrDefault(i => i.EmulatorId == emulator && i.Version == version) is not { Path: { } path }) return (null, ApiError.Of("install.notInstalled"));
        var exe = Recipes.Find(emulator) is { } recipe ? System.IO.Path.Combine(path, recipe.Detect)
            : Scan.MainExecutable(path, new DirectoryInfo(path).EnumerateFiles("*.exe", SearchOption.AllDirectories)) is { } main ? System.IO.Path.Combine(path, main) : null;
        return exe is not null && File.Exists(exe) ? (exe, null) : (null, ApiError.Of("install.noProgram"));
    }

    /// <summary>
    /// «Borrar la instalación» (decisión 334): borra la carpeta de una versión que no está en uso; su archivo queda en la librería
    /// (verificado antes) y «Reinstalar» la vuelve a poner. Lo de la persona que esa versión no comparte (su configuración y los
    /// archivos por juego de la receta) se copia antes, verificado, a `_respaldos\<fecha>-instalacion-borrada-<versión>`.
    /// </summary>
    public static async Task<ApiError?> RemoveInstall(Database db, string emulator, string version, CancellationToken ct)
    {
        if (List(db).FirstOrDefault(i => i.EmulatorId == emulator && i.Version == version) is not { Path: { } path } install) return ApiError.Of("install.notInstalled");
        using (var c = db.Open())
            if (install.InUse || install.Kind == "port"
                || c.ExecuteScalar<bool>("SELECT count(*) > 0 FROM profile WHERE emulator_id = @emulator AND emulator_version = @version", new { emulator, version }))
                return ApiError.Of("install.inUse", ("version", version));
        if (await InLibrary(db, install, ct) is { } missing) return missing;
        var mine = Mine(Recipes.Find(emulator));
        var backup = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, SnapshotsFolder, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-instalacion-borrada-{version}");
        try
        {
            foreach (var rel in Files(path).Where(rel => mine.Any(m => Under(rel, m)))) CopyVerified(System.IO.Path.Combine(path, rel), System.IO.Path.Combine(backup, rel));
            Links.DeleteTree(path); // las partidas son enlaces a `_compartido`: se borra el enlace, no lo enlazado
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ApiError.Of("install.removeFailed", ("detail", e.Message));
        }
        catch (TaskException e)
        {
            return e.Error;
        }
        return null;
    }

    /// <summary>Su archivo está en la librería del ★ y es el mismo que se instaló: borrar su carpeta no la pierde.</summary>
    static async Task<ApiError?> InLibrary(Database db, EmulatorInstall install, CancellationToken ct)
    {
        if (Disk.DefaultDisk(db) is not { Connected: true } home) return ApiError.Of("library.notConnected");
        var stored = System.IO.Path.Combine(ShelfPath(home.Path, install.Kind, install.EmulatorId, install.Version), install.File ?? "");
        if (install.File is null || !File.Exists(stored)) return ApiError.Of("install.notInLibrary", ("version", install.Version));
        return await Sha256(stored, ct) != install.Sha256 ? ApiError.Of("install.badHash", ("version", install.Version)) : null;
    }

    /// <summary>
    /// «Quitar el emulador» (#351): borra el programa, todas sus versiones instaladas, solo si cada archivo está en la librería.
    /// Lo de sus perfiles activos sale antes a su carpeta y sus juegos vuelven al perfil por defecto. Las partidas y el contenido
    /// (`_compartido`) y los respaldos se quedan donde están; la configuración y lo que la persona tenía dentro de cada versión se
    /// copian, verificados, a `_respaldos\<fecha>-emulador-quitado-<versión>`. El emulador y sus perfiles siguen registrados:
    /// al instalarlo de nuevo vuelven, con las partidas (la versión nueva se enlaza a `_compartido`).
    /// </summary>
    /// <remarks>ponytail: una versión en un disco desconectado deja su carpeta (sin registro, aparece como no registrada al volver).</remarks>
    public static async Task<ApiError?> RemoveEmulator(Database db, string emulator, CancellationToken ct)
    {
        var installs = List(db).Where(i => i.EmulatorId == emulator).ToList();
        if (installs.Count == 0) return ApiError.Of("install.notInstalled");
        foreach (var install in installs.Where(i => i.Path is not null))
            if (await InLibrary(db, install, ct) is { } missing) return missing;
        var recipe = Recipes.Find(emulator);
        var mine = Mine(recipe).Concat((recipe is null ? [] : recipe.Saves.Concat(recipe.Content))
            .Select(s => s.Replace('\\', '/').TrimEnd('/')).SelectMany(f => new[] { f, f + ".antes-de-otteretro" })).ToList();
        if (Profiles.Release(db, emulator) is { } error) return error;
        try
        {
            foreach (var install in installs)
            {
                if (install.Path is not { } path) continue;
                var port = install.Kind == "port"; // `Ports\<Port>` guarda adentro `_compartido` y `_respaldos`
                var root = port ? path : System.IO.Path.GetDirectoryName(path)!;
                var backup = System.IO.Path.Combine(root, SnapshotsFolder, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-emulador-quitado-{install.Version}");
                foreach (var rel in Files(path).Where(rel => rel != Recipes.VersionFile && mine.Any(m => Under(rel, m))))
                    CopyVerified(System.IO.Path.Combine(path, rel), System.IO.Path.Combine(backup, rel));
                if (!port) Links.DeleteTree(path); // las partidas son enlaces a `_compartido`: se borra el enlace, no lo enlazado
                else
                    foreach (var entry in Directory.EnumerateFileSystemEntries(path).Where(e => System.IO.Path.GetFileName(e) is not (SharedFolder or SnapshotsFolder)))
                        if (File.Exists(entry)) File.Delete(entry);
                        else if (Links.IsLink(entry)) Directory.Delete(entry); // el enlace, no lo enlazado
                        else Links.DeleteTree(entry);
                if (!Directory.EnumerateFileSystemEntries(root).Any()) Directory.Delete(root);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return ApiError.Of("install.removeFailed", ("detail", e.Message));
        }
        catch (TaskException e)
        {
            return e.Error;
        }
        using var c = db.Open();
        using var t = c.BeginTransaction();
        c.Execute("DELETE FROM emulator_install WHERE emulator_id = @emulator", new { emulator }, t);
        c.Execute("UPDATE profile SET emulator_version = NULL WHERE emulator_id = @emulator", new { emulator }, t); // la que se instale
        t.Commit();
        return null;
    }

    public static async Task Run(TaskRun run, CancellationToken ct)
    {
        var job = JsonSerializer.Deserialize<InstallJob>(run.Data!, Json)!;
        await Install(run, job, ct);
        // Un core se juega con el programa de su receta host (#471, melonDS DS con RetroArch): si falta, se instala también.
        if (Recipes.Find(job.Emulator)?.Host is { } id && Recipes.Find(id) is { } host && Profiles.InstallOf(run.Db, id, null) is null
            && (await ToolUpdates.Installable(host, ct, GithubApi.Token(run.Credentials))).FirstOrDefault() is { } latest)
            Enqueue(run.Db, new InstallJob(id, latest.Version, Url: latest.Download));
    }

    /// <summary>Ya ocupada: registrada o con su carpeta en el disco ★ (un port se reemplaza: solo si está registrada).</summary>
    internal static bool Taken(Database db, InstallJob job) =>
        Registered(db, job.Emulator, job.Version!) is not null
        || (Disk.DefaultDisk(db) is { Connected: true } home && Resolve(db, job) is { Kind: not "port" } t && System.IO.Path.Exists(InstallPath(home, t, job.Version!)));

    /// <summary>Instala dentro de otra tarea (cargar un perfil compartido, #282).</summary>
    internal static async Task Install(TaskRun run, InstallJob job, CancellationToken ct)
    {
        var version = job.Version!;
        var target = Resolve(run.Db, job) ?? throw new TaskException(ApiError.Of("install.unknownEmulator"));
        if (Disk.DefaultDisk(run.Db) is not { Connected: true } home) throw new TaskException(ApiError.Of("library.notConnected"));
        var install = InstallPath(home, target, version);
        // Nunca se pisa una versión: ni la registrada (salvo al reinstalarla) ni una carpeta que ya esté ahí. Un port sí se reemplaza
        // (decisión 325), salvo que todavía tenga varias versiones adentro: primero se juntan en una (#316).
        var registered = Registered(run.Db, job.Emulator, version);
        var isPort = target.Kind == "port";
        // Sin el ejecutable de su receta (la receta cambió de archivo, #446) se instala encima, como un port.
        var broken = Broken(target.Recipe, install);
        if (((registered is not null && !job.Reinstall) || (!isPort && System.IO.Path.Exists(install))) && !broken) throw new TaskException(ApiError.Of("install.exists", ("version", version)));
        var replace = (isPort || broken) && Directory.Exists(install);
        if (replace && !File.Exists(System.IO.Path.Combine(install, Recipes.VersionFile))
            && Directory.EnumerateDirectories(install).Any(d => Registered(run.Db, job.Emulator, System.IO.Path.GetFileName(d)) is not null))
            throw new TaskException(ApiError.Of("install.manyVersions", ("name", target.Name)));
        var download = job.Url is null && job.Path is null && !job.Reinstall ? target.Recipe!.Downloads.First(d => d.Version == version && d.System == Os) : null;
        var origin = job.Path is not null ? (job.Adopt ? "adopted" : "upload") : download is not null ? "recipe" : "url";

        var shelf = ShelfPath(home.Path, target.Kind, job.Emulator, version);
        var work = System.IO.Path.Combine(home.Path, LibraryFolder, ".trabajo", run.Id.ToString());
        Directory.CreateDirectory(work);
        try
        {
            string stored, sha;
            if (job.Reinstall)
            {
                // Desde la librería, sin bajar nada, y solo si sigue siendo el mismo archivo.
                run.Report(10, ApiError.Of("install.library"));
                stored = System.IO.Path.Combine(shelf, registered?.File ?? throw new TaskException(ApiError.Of("install.notInstalled")));
                if (!File.Exists(stored)) throw new TaskException(ApiError.Of("install.notInLibrary", ("version", version)));
                sha = await Sha256(stored, ct);
                if (sha != registered.Sha256) throw new TaskException(ApiError.Of("install.badHash", ("version", version)));
            }
            else
            {
                // 1. El archivo original: primero la librería (decisión 292); si no está, la descarga, el zip o la carpeta hecha zip.
                run.Report(5, ApiError.Of("install.fetching", ("version", version)));
                string original;
                // Solo si es el archivo que se pide: la receta puede cambiar de archivo sin cambiar de versión (#446).
                var source = job.Url ?? download?.Url;
                if (Directory.Exists(shelf) && Directory.GetFiles(shelf) is [var kept] && (source is null || System.IO.Path.GetFileName(kept) == UrlFileName(source))) original = kept;
                else if (job.Path is { } path)
                {
                    original = System.IO.Path.Combine(work, File.Exists(path) ? System.IO.Path.GetFileName(path) : $"{target.Name}-{version}.zip");
                    if (File.Exists(path)) File.Copy(path, original, overwrite: true);
                    else ZipFile.CreateFromDirectory(path, original);
                }
                else original = await Download(job.Url ?? download!.Url, work, ct);

                // 2. Hash: el de la receta tiene que coincidir.
                sha = await Sha256(original, ct);
                if (download is not null && !MatchesSri(sha, download.Hash))
                    throw new TaskException(ApiError.Of("install.badHash", ("version", version)));

                // 3. A la librería del ★: copiar, verificar y recién usarla.
                run.Report(40, ApiError.Of("install.library"));
                if (job.Path is null && Directory.Exists(shelf))
                    // El archivo de antes de esa versión se aparta, no se borra.
                    foreach (var old in Directory.GetFiles(shelf).Where(o => !Disk.Same(o, original)))
                        File.Move(old, System.IO.Path.Combine(Directory.CreateDirectory(System.IO.Path.Combine(shelf, ReplacedFolder)).FullName, System.IO.Path.GetFileName(old)), overwrite: true);
                stored = Store(original, shelf);
            }

            // 4. A su carpeta: se extrae al lado y se renombra, así un corte no deja una versión a medias.
            run.Report(60, ApiError.Of("install.extracting", ("path", install)));
            var partial = install + ".parcial";
            if (Directory.Exists(partial)) Directory.Delete(partial, recursive: true);
            if (Archives.IsArchive(stored))
            {
                if (Archives.Extract(stored, partial, [], ct) is { } error) throw new TaskException(error);
                // Una release que trae todo dentro de una carpeta: se usa esa carpeta.
                if (Directory.GetFiles(partial).Length == 0 && Directory.GetDirectories(partial) is [var only])
                {
                    Directory.Move(only, partial + ".x");
                    Directory.Delete(partial);
                    Directory.Move(partial + ".x", partial);
                }
            }
            else if (target.Recipe?.Installer is { } args)
            {
                // Un instalador (NX2navi-Setup.exe, #443): se corre en silencio sobre la carpeta a medias y de ahí sigue como un zip.
                var filled = InstallerArgs(run.Db, target.Recipe, job.Port, args, partial);
                Directory.CreateDirectory(partial);
                await RunInstaller(stored, filled, partial, ct);
            }
            else
            {
                // Un .exe con la versión en el nombre (Steam ROM Manager) va con el nombre que busca la receta (`saveAs`, #274).
                Directory.CreateDirectory(partial);
                File.Copy(stored, System.IO.Path.Combine(partial, target.Recipe?.SaveAs ?? System.IO.Path.GetFileName(stored)));
            }
            // Lo bajado tiene que traer el ejecutable de la receta: si no, quedaba «instalado» y fallaba al jugar (#440).
            if (target.Recipe is { Kind: not "complement" } check && !File.Exists(System.IO.Path.Combine(partial, check.Detect)))
            {
                Directory.Delete(partial, recursive: true);
                throw new TaskException(ApiError.Of("install.detectMissing", ("exe", check.Detect), ("file", System.IO.Path.GetFileName(stored))));
            }
            var local = job.Repo is not null && target.Recipe is null ? LocalRecipe(run.Db, job, target, partial, System.IO.Path.GetFileName(stored)) : null;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(install)!);
            if (replace) Replace(install, partial, target.Recipe, version);
            else Directory.Move(partial, install);
            if (isPort) File.WriteAllText(System.IO.Path.Combine(install, Recipes.VersionFile), version);
            if (target.Recipe is { } recipe)
            {
                Recipes.MakePortable(recipe, install);
                ShareSaves(recipe, install, version);
            }
            if (local is not null) Recipes.SaveLocal(local); // antes del perfil: AddEmulator toma de ella sus consolas

            if (!job.Reinstall)
            {
                // Los perfiles se quedan en la versión que usaban (decisión 332): la nueva no pasa a ser la en uso sola.
                if (!isPort && InUse(run.Db, job.Emulator) is { } before)
                    using (var c = run.Db.Open())
                        c.Execute("UPDATE profile SET emulator_version = @before WHERE emulator_id = @Emulator AND emulator_version IS NULL", new { before, job.Emulator });
                Profiles.AddEmulator(run.Db, job.Emulator, target.Kind, target.Name);
                if (job.Port is { } port) Ports.AddProfiles(run.Db, port, job.Emulator, target.Name);
                using (var c = run.Db.Open())
                    c.Execute("""
                        INSERT INTO emulator_install (emulator_id, version, origin, url, file, sha256, installed_at)
                        VALUES (@Emulator, @version, @origin, @url, @file, @sha, @now)
                        ON CONFLICT (emulator_id, version) DO UPDATE SET origin = excluded.origin, url = excluded.url, file = excluded.file,
                            sha256 = excluded.sha256, installed_at = excluded.installed_at
                        """, new { job.Emulator, version, origin, url = job.Url ?? download?.Url, file = System.IO.Path.GetFileName(stored), sha, now = DateTime.UtcNow.ToString("O") });
            }
            run.Log(ApiError.Of("install.log.done", ("name", target.Name), ("version", version), ("path", install)));
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    /// <summary>Los argumentos de un instalador: {dir} es su carpeta y {rom} (#489), el archivo de tu juego que ese port necesita.</summary>
    static List<string> InstallerArgs(Database db, Recipe recipe, long? port, List<string> args, string dir)
    {
        string? rom = null;
        if (args.Any(a => a.Contains("{rom}")))
        {
            var disks = Disk.List(db).Where(d => d.Connected).ToList();
            using var c = db.Open();
            rom = c.Query<(string LibraryId, string Relative)>("""
                SELECT s.library_id, s.relative_path FROM port p
                JOIN version v ON v.game_id = p.game_id AND v.platform = p.console
                JOIN source s ON s.version_id = v.id AND s.kind = 'file' AND coalesce(s.component, 'BASE') = 'BASE'
                WHERE p.id = @port OR (@port IS NULL AND p.link = @link) ORDER BY s.modified, s.id
                """, new { port, link = recipe.Port })
                .Select(r => disks.FirstOrDefault(d => d.Id == r.LibraryId) is { } disk ? System.IO.Path.Combine(disk.Path, r.Relative) : null)
                .FirstOrDefault(f => f is not null && File.Exists(f))
                ?? throw new TaskException(ApiError.Of("install.needsRom", ("name", recipe.Name)));
        }
        return args.Select(a => a.Replace("{dir}", dir).Replace("{rom}", rom)).ToList();
    }

    /// <summary>Instaladores que traen algunas releases junto al emulador (Fritchii: vc_redist.x64.exe): no son su ejecutable.</summary>
    static async Task RunInstaller(string exe, IEnumerable<string> args, string partial, CancellationToken ct)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) { WorkingDirectory = System.IO.Path.GetDirectoryName(exe)! })
            ?? throw new TaskException(ApiError.Of("install.installerFailed", ("code", "-1")));
        try { await p.WaitForExitAsync(ct); }
        catch (OperationCanceledException)
        {
            p.Kill(entireProcessTree: true);
            await p.WaitForExitAsync(CancellationToken.None);
            Directory.Delete(partial, recursive: true);
            throw;
        }
        if (p.ExitCode == 0) return;
        Directory.Delete(partial, recursive: true);
        throw new TaskException(ApiError.Of("install.installerFailed", ("code", p.ExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture))));
    }

    static readonly System.Text.RegularExpressions.Regex Installer = new(@"^(vc_?redist|unins|setup|install|crashpad|updater)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// La receta local de lo instalado desde su repo (#350): su fuente, el archivo de Windows (por el nombre del
    /// elegido), la consola y el ejecutable, que se busca en la carpeta extraída. Si hay varios y no se eligió uno, la tarea termina
    /// con <c>install.pickExe</c> y la lista: el archivo ya quedó en la librería, así que reintentar con el elegido no vuelve a bajar.
    /// Sin argumentos para lanzar un juego: abre el emulador solo hasta completar la receta.
    /// </summary>
    static Recipe LocalRecipe(Database db, InstallJob job, Target target, string extracted, string file)
    {
        var exes = Directory.EnumerateFiles(extracted, "*.exe").Select(System.IO.Path.GetFileName).OfType<string>().Order().ToList();
        var detect = job.Detect is { } chosen && exes.Contains(chosen) ? chosen
            : exes.Where(e => !Installer.IsMatch(e)).ToList() is [var only] ? only
            : throw new TaskException(exes.Count == 0 ? ApiError.Of("install.noExe") : ApiError.Of("install.pickExe", ("files", string.Join('|', exes))));
        string? folder;
        using (var c = db.Open()) folder = c.ExecuteScalar<string?>("SELECT name FROM console WHERE id = @Console", job);
        return new Recipe(job.Emulator, target.Name, target.Kind, folder ?? "", detect)
        {
            Consoles = job.Console is { } console ? [console] : [],
            Updates = ToolUpdates.Source(job.Repo!),
            Asset = Recipes.AssetPattern(file),
        };
    }

    /// <summary>
    /// Reemplaza un port en el lugar (decisión 325) con la versión ya extraída en <paramref name="partial"/>. Lo de la persona se queda:
    /// `_compartido` y `_respaldos` (partidas y contenido, decisión 308), la configuración, los mods y los archivos por juego de la receta,
    /// y todo archivo que no venga en el paquete nuevo. Antes se copia, verificado, a `_respaldos`; recién entonces se cambia la
    /// carpeta, y la vieja se borra al final, cuando lo nuevo ya está en su lugar.
    /// </summary>
    /// <remarks>ponytail: un corte entre los dos renombres deja `<Port>.anterior` al lado, con todo: se arregla a mano.</remarks>
    static void Replace(string install, string partial, Recipe? recipe, string version)
    {
        var mine = Mine(recipe);
        var kept = Files(install).Where(rel => rel != Recipes.VersionFile
            && (!File.Exists(System.IO.Path.Combine(partial, rel)) || mine.Any(m => Under(rel, m)))).ToList();
        var backup = System.IO.Path.Combine(install, SnapshotsFolder, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-archivos-antes-de-{version}");
        foreach (var rel in kept) CopyVerified(System.IO.Path.Combine(install, rel), System.IO.Path.Combine(backup, rel));
        foreach (var rel in kept) CopyVerified(System.IO.Path.Combine(install, rel), System.IO.Path.Combine(partial, rel), overwrite: true);
        MoveCommon(install, partial);
        var old = install + ".anterior";
        Directory.Move(install, old);
        Directory.Move(partial, install);
        Links.DeleteTree(old); // ya sin lo de la persona: los enlaces se borran, no lo enlazado
    }

    /// <summary>Lo de la persona según la receta, hasta el primer marcador (`data/mods`, `User/GameSettings/`): gana sobre lo que traiga el paquete.</summary>
    static List<string> Mine(Recipe? recipe) =>
        (recipe is null ? [] : recipe.Config.Concat(recipe.PerGame is { } pg ? [.. pg.Config is { } c ? [c] : Array.Empty<string>(), .. pg.Files, .. pg.Mods] : []))
            .Select(p => p.Split('{')[0].Replace('\\', '/').TrimEnd('/')).Where(p => p.Length > 0).ToList();

    static bool Under(string rel, string folder) => rel == folder || rel.StartsWith(folder + "/", StringComparison.Ordinal);

    /// <summary>`_compartido` y `_respaldos` pasan de una carpeta a la otra, en el mismo disco: se renombran.</summary>
    static void MoveCommon(string from, string to)
    {
        foreach (var folder in new[] { SharedFolder, SnapshotsFolder })
            if (Directory.Exists(System.IO.Path.Combine(from, folder)))
            {
                var there = System.IO.Path.Combine(to, folder);
                if (System.IO.Path.Exists(there)) Directory.Move(there, there + ".del-paquete");
                Directory.Move(System.IO.Path.Combine(from, folder), there);
            }
    }

    /// <summary>
    /// Un port de antes, `Ports\<Port>\<versión>` con una o varias, pasa a una sola en `Ports\<Port>`: la más nueva (decisión 327, #316).
    /// Primero copia, verificado, a `_respaldos\<fecha>-antes-de-juntar-versiones\<versión>` lo de la persona de cada versión (lo que
    /// <see cref="Replace"/> conserva: partidas, configuración, mods y lo que no trae la nueva) y lo que se va a pisar; después junta en
    /// la nueva las partidas y lo de la persona (si el mismo archivo está en varias, gana el más reciente) y recién entonces borra las
    /// demás. Los archivos de cada versión siguen en la librería. Devuelve la versión que quedó.
    /// </summary>
    /// <remarks>ponytail: un corte entre los renombres deja `<Port>.nueva` o `<Port>.anterior` al lado, con todo: se arregla a mano.</remarks>
    internal static string JoinVersions(string folder, Recipe? recipe, IReadOnlyList<string> versions)
    {
        string P(params string[] parts) => System.IO.Path.Combine(parts);
        var newest = versions.Order(Comparer<string>.Create((a, b) => EmulatorSettings.Compare(a, b) is var r and not 0 ? r : string.CompareOrdinal(a, b))).Last();
        var keep = P(folder, newest);
        var shared = P(folder, SharedFolder);
        var together = recipe is null ? [] : recipe.Saves.Concat(recipe.Content).Select(s => s.Replace('\\', '/').TrimEnd('/')).ToList();
        var mine = Mine(recipe).Concat(together).ToList();
        // Las partidas que ya están en común (decisión 308) se juntan ahí; lo demás, en la versión nueva.
        string Dest(string rel) => together.Any(s => Under(rel, s) && Directory.Exists(P(shared, s))) ? P(shared, rel) : P(keep, rel);

        var candidates = versions
            .SelectMany(v => Files(P(folder, v)).Where(rel => rel != Recipes.VersionFile
                && (mine.Any(m => Under(rel, m)) || (v != newest && !File.Exists(P(keep, rel))))).Select(rel => (Label: v, Rel: rel, File: P(folder, v, rel))))
            .Concat(together.Where(s => Directory.Exists(P(shared, s)))
                .SelectMany(s => Files(P(shared, s)).Select(rel => (Label: SharedFolder, Rel: s + "/" + rel, File: P(shared, s, rel)))))
            .ToList();
        var winners = candidates.GroupBy(c => c.Rel).Select(g => g.MaxBy(c => File.GetLastWriteTimeUtc(c.File)))
            .Where(w => !Disk.Same(w.File, Dest(w.Rel))).ToList();

        // 1. Respaldo verificado: lo de la persona de cada versión que se borra (salvo lo que la nueva ya tiene igual) y lo que se pisa.
        var backup = P(folder, SnapshotsFolder, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-antes-de-juntar-versiones");
        foreach (var c in candidates.Where(c => c.Label != newest && c.Label != SharedFolder))
            if (!File.Exists(Dest(c.Rel)) || !FolderMove.SameContent(c.File, Dest(c.Rel))) CopyVerified(c.File, P(backup, c.Label, c.Rel));
        foreach (var w in winners.Where(w => File.Exists(Dest(w.Rel))))
            CopyVerified(Dest(w.Rel), P(backup, Dest(w.Rel).StartsWith(shared + System.IO.Path.DirectorySeparatorChar) ? SharedFolder : newest, w.Rel), overwrite: true);
        // 2. Se juntan en la nueva.
        foreach (var w in winners) CopyVerified(w.File, Dest(w.Rel), overwrite: true);
        // 3. Lo que esté suelto junto a las versiones va al respaldo (el mismo disco: se renombra), y la nueva queda en `Ports\<Port>`.
        foreach (var entry in Directory.EnumerateFileSystemEntries(folder)
            .Where(e => System.IO.Path.GetFileName(e) is var name && !versions.Contains(name) && name is not (SharedFolder or SnapshotsFolder)).ToList())
        {
            var to = P(backup, "_sueltos", System.IO.Path.GetFileName(entry));
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(to)!);
            if (File.Exists(entry)) File.Move(entry, to);
            else Directory.Move(entry, to);
        }
        var next = folder + ".nueva";
        Directory.Move(keep, next);
        MoveCommon(folder, next);
        var old = folder + ".anterior";
        Directory.Move(folder, old);
        Directory.Move(next, folder);
        File.WriteAllText(P(folder, Recipes.VersionFile), newest);
        Links.DeleteTree(old); // solo las versiones viejas, con lo de la persona ya respaldado y junto: los enlaces se borran, no lo enlazado
        if (recipe is not null)
        {
            Recipes.MakePortable(recipe, folder);
            ShareSaves(recipe, folder, newest);
        }
        return newest;
    }

    /// <summary>Los archivos de una carpeta, relativos y con `/`, sin entrar a los enlaces ni a `_compartido` y `_respaldos`.</summary>
    static IEnumerable<string> Files(string root)
    {
        var pending = new Stack<string>([root]);
        while (pending.TryPop(out var dir))
        {
            foreach (var file in Directory.EnumerateFiles(dir)) yield return System.IO.Path.GetRelativePath(root, file).Replace('\\', '/');
            foreach (var sub in Directory.EnumerateDirectories(dir))
                if (!Links.IsLink(sub) && !(dir == root && System.IO.Path.GetFileName(sub) is SharedFolder or SnapshotsFolder)) pending.Push(sub);
        }
    }

    /// <summary>Lo común a todas las versiones de un emulador, junto a ellas (decisión 308). Con `_`: no es una versión.</summary>
    public const string SharedFolder = "_compartido";
    /// <summary>Las copias puntuales de lo común, antes de que lo use una versión nueva.</summary>
    public const string SnapshotsFolder = "_respaldos";
    /// <summary>En la librería, el archivo de una versión que la receta cambió por otro (#446).</summary>
    public const string ReplacedFolder = "_reemplazado";

    /// <summary>
    /// Las partidas y el contenido instalado (NAND, dev_hdd0, mlc01) son de todas las versiones (decisión 308): cada carpeta `saves`
    /// y `content` de la receta apunta, con un enlace, a la misma en `Emuladores\<Emulador>\_compartido`. Antes, si ya hay partidas en
    /// común, se hace una copia puntual de ellas (el contenido no: es grande y vuelve a instalarse desde `Juegos\`). Nunca se borra
    /// nada: lo que traiga la versión va a lo común si todavía no existe, y si ya existe queda al lado como `.antes-de-otteretro`.
    /// Unas partidas dentro de una carpeta de contenido (RPCS3: `dev_hdd0\home\…\savedata`) van con ella.
    /// </summary>
    /// <remarks>ponytail: mover una versión a otro disco deja su enlace apuntando a lo común del disco de origen. Una versión de antes
    /// de #280 con contenido propio lo deja en `.antes-de-otteretro` si lo común ya existe: no se mezclan.</remarks>
    public static void ShareSaves(Recipe recipe, string install, string version)
    {
        var folders = recipe.Content.Concat(recipe.Saves.Where(s => !recipe.Content.Any(c => s.StartsWith(c + "/", StringComparison.Ordinal)))).ToList();
        // Ya enlazada (se repite): no es una versión nueva para lo común.
        if (folders.All(folder => Links.IsLink(System.IO.Path.Combine(install, folder)))) return;
        var root = recipe.Kind == "port" ? install : System.IO.Path.GetDirectoryName(install)!; // un port: `Ports\<Port>\_compartido`
        var shared = System.IO.Path.Combine(root, SharedFolder);
        var snapshot = System.IO.Path.Combine(root, SnapshotsFolder, $"{DateTime.Now:yyyy-MM-dd-HHmmss}-antes-de-{version}");
        foreach (var save in recipe.Saves.Select(s => System.IO.Path.Combine(shared, s)))
            if (Directory.Exists(save) && Directory.EnumerateFiles(save, "*", SearchOption.AllDirectories).Any())
                Snapshot(save, System.IO.Path.Combine(snapshot, System.IO.Path.GetRelativePath(shared, save)));
        foreach (var folder in folders)
        {
            var inside = System.IO.Path.Combine(install, folder);
            var common = System.IO.Path.Combine(shared, folder);
            if (!Links.IsLink(inside) && Directory.Exists(inside))
            {
                if (!Directory.EnumerateFileSystemEntries(inside).Any()) Directory.Delete(inside);
                else if (!Directory.Exists(common))
                {
                    Directory.CreateDirectory(System.IO.Path.GetDirectoryName(common)!);
                    Directory.Move(inside, common); // la misma carpeta del emulador: se renombra
                }
                else Directory.Move(inside, inside + ".antes-de-otteretro");
            }
            Directory.CreateDirectory(common);
            Links.Point(inside, common);
        }
    }

    /// <summary>Copia toda la carpeta, forzando la escritura y verificando cada archivo.</summary>
    static void Snapshot(string from, string to)
    {
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
            CopyVerified(file, System.IO.Path.Combine(to, System.IO.Path.GetRelativePath(from, file)));
    }

    static void CopyVerified(string file, string target, bool overwrite = false)
    {
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(target)!);
        File.Copy(file, target, overwrite);
        FolderMove.FlushToDisk(target);
        if (!FolderMove.SameContent(file, target)) throw new TaskException(ApiError.Of("move.copyMismatch", ("path", file), ("detail", target)));
    }

    /// <summary>
    /// Copia <paramref name="file"/> a la carpeta <paramref name="shelf"/> de la librería, fuerza la escritura y la verifica. Si ya hay
    /// un archivo ahí, tiene que ser el mismo: la librería nunca se pisa. Devuelve la ruta en la librería.
    /// </summary>
    public static string Store(string file, string shelf)
    {
        var to = System.IO.Path.Combine(shelf, System.IO.Path.GetFileName(file));
        if (Disk.Same(file, to)) return to;
        if (Directory.Exists(shelf) && Directory.GetFiles(shelf) is { Length: > 0 } there)
        {
            if (there is [var same] && Disk.Same(same, to) && FolderMove.SameContent(file, to)) return to;
            throw new TaskException(ApiError.Of("install.libraryTaken", ("path", shelf)));
        }
        Directory.CreateDirectory(shelf);
        File.Copy(file, to + ".tmp", overwrite: true);
        FolderMove.FlushToDisk(to + ".tmp");
        if (!FolderMove.SameContent(file, to + ".tmp"))
        {
            File.Delete(to + ".tmp");
            throw new TaskException(ApiError.Of("move.copyMismatch", ("path", file), ("detail", System.IO.Path.GetFileName(file))));
        }
        File.Move(to + ".tmp", to);
        return to;
    }

    /// <summary>El SHA-256 en hexadecimal contra el hash SRI de la receta (`sha256-` y base64, como Nix).</summary>
    public static bool MatchesSri(string sha256Hex, string sri) => "sha256-" + Convert.ToBase64String(Convert.FromHexString(sha256Hex)) == sri;

    internal static async Task<string> Sha256(string file, CancellationToken ct)
    {
        await using var stream = File.OpenRead(file);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct));
    }

    static string UrlFileName(string url) => System.IO.Path.GetFileName(Uri.UnescapeDataString(new Uri(url).AbsolutePath));

    /// <summary>Instalada pero sin el ejecutable de su receta (#440, #446): no arranca, y se puede volver a instalar encima.</summary>
    public static bool Broken(Recipe? recipe, string install) =>
        recipe is { Kind: not "complement", Detect: { Length: > 0 } detect } && Directory.Exists(install) && !File.Exists(System.IO.Path.Combine(install, detect));

    static async Task<string> Download(string url, string folder, CancellationToken ct)
    {
        using var http = Handler is null ? new HttpClient() : new HttpClient(Handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromMinutes(30);
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Otteretro");
        using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        var name = UrlFileName(url);
        var file = System.IO.Path.Combine(folder, BadName(name) ? "descarga" : name);
        await using (var output = File.Create(file)) await response.Content.CopyToAsync(output, ct);
        FolderMove.FlushToDisk(file);
        return file;
    }
}
