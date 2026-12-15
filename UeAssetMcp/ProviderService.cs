using System.Diagnostics;
using System.Reflection;
using CUE4Parse.Compression;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.FileProvider.Vfs;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.IO.Objects;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Versions;
using Serilog;

namespace UeAssetMcp;

/// <summary>Owns the CUE4Parse file provider (mounted paks) and a folder index over its files.</summary>
public sealed class ProviderService
{
    public McpConfig Config { get; }

    private readonly Lock _lock = new();
    private Task<DefaultFileProvider>? _init;

    public ProviderService(McpConfig config)
    {
        Config = config;
        var name = config.DefaultProfileName;
        if (name is not null) SetProfile(name, config.Profiles[name]);
    }

    /// <summary>Name of the open game profile ("adhoc" for one opened by directory), or null if none is configured.</summary>
    public string? ProfileName { get; private set; }

    /// <summary>Settings of the open game.</summary>
    public GameProfile Profile { get; private set; } = new();

    public string State { get; private set; } = "not started";
    public string? InitError { get; private set; }
    public TimeSpan InitDuration { get; private set; }
    public DirIndex? Index { get; private set; }
    public bool IncludeMods { get; set; }
    public List<string> SkippedModArchives { get; } = [];

    private void SetProfile(string name, GameProfile profile)
    {
        ProfileName = name;
        Profile = profile.Clone();
        IncludeMods = profile.IncludeMods;
    }

    public void StartWarmup()
    {
        if (ProfileName is not null) _ = GetAsync();
    }

    public Task<DefaultFileProvider> GetAsync()
    {
        lock (_lock)
        {
            if (ProfileName is null)
                return Task.FromException<DefaultFileProvider>(new InvalidOperationException(
                    "No game is open. Add a game to config.json (see config.example.json) or call open_game with a directory."));
            if (_init is null || _init.IsFaulted)
                _init = Task.Run(InitCore);
            return _init;
        }
    }

    public async Task<DefaultFileProvider> ReloadAsync(bool? includeMods = null)
    {
        if (includeMods is not null) IncludeMods = includeMods.Value;
        await CloseAsync();
        return await GetAsync();
    }

    /// <summary>Unmounts the current game and opens another profile.</summary>
    public async Task<DefaultFileProvider> OpenAsync(string name, GameProfile profile)
    {
        await CloseAsync();
        lock (_lock) SetProfile(name, profile);
        return await GetAsync();
    }

    private async Task CloseAsync()
    {
        Task<DefaultFileProvider>? old;
        lock (_lock)
        {
            old = _init;
            _init = null;
        }
        if (old is not null)
        {
            try { (await old).Dispose(); } catch { /* failed init: nothing to dispose */ }
        }
        Index = null;
        State = "not started";
    }

    /// <summary>True if this archive counts as a mod for the open profile.</summary>
    public bool IsModArchive(string archivePath) => McpConfig.MatchesAny(archivePath, Profile.ModArchivePatterns);

    private async Task<DefaultFileProvider> InitCore()
    {
        var sw = Stopwatch.StartNew();
        try
        {
            InitError = null;
            State = "loading native libraries";
            await ZlibHelper.InitializeAsync(Config.Resolve(Config.ZlibDll));
            await OodleHelper.InitializeAsync(Config.Resolve(Config.OodleDll));

            var profile = Profile;
            var game = Enum.Parse<EGame>(profile.Game, true);
            var platform = Enum.Parse<ETexturePlatform>(profile.TexturePlatform, true);
            var gameDir = Config.Resolve(profile.GameDirectory) ?? throw new InvalidOperationException($"GameDirectory is not set for game '{ProfileName}'.");
            if (!Directory.Exists(gameDir))
                throw new DirectoryNotFoundException($"Game directory not found: {gameDir}");

            State = "scanning archives";
            SkippedModArchives.Clear();
            var exclude = IncludeMods ? null : profile.ModArchivePatterns;
            var provider = new FilteredFileProvider(gameDir, new VersionContainer(game, platform), exclude, SkippedModArchives);

            var mappings = Config.Resolve(profile.Mappings);
            if (mappings is not null)
            {
                if (!File.Exists(mappings))
                    throw new FileNotFoundException($"Mappings file not found: {mappings}");
                provider.MappingsContainer = new FileUsmapTypeMappingsProvider(mappings);
            }

            provider.Initialize();

            State = "mounting with AES keys";
            var keys = new List<KeyValuePair<FGuid, FAesKey>>();
            var mainKey = McpConfig.ResolveSecret(profile.AesKey);
            keys.Add(new(new FGuid(), mainKey is null ? new FAesKey(new byte[32]) : new FAesKey(mainKey)));
            if (profile.DynamicKeys is not null)
                foreach (var (guid, key) in profile.DynamicKeys)
                    keys.Add(new(new FGuid(guid), new FAesKey(McpConfig.ResolveSecret(key)!)));
            await provider.SubmitKeysAsync(keys);
            provider.PostMount();
            provider.LoadVirtualPaths();

            if (!string.IsNullOrWhiteSpace(profile.Language))
            {
                State = "loading localization";
                try { provider.LoadLocalization(Enum.Parse<ELanguage>(profile.Language, true)); }
                catch (Exception e) { Log.Warning(e, "Localization failed"); }
            }

            State = "building folder index";
            Index = DirIndex.Build(provider.Files.Values);

            InitDuration = sw.Elapsed;
            State = "ready";
            return provider;
        }
        catch (Exception e)
        {
            InitError = e.ToString();
            State = "failed";
            Log.Error(e, "Provider init failed");
            throw;
        }
    }

    // ---------- path helpers ----------

    /// <summary>Turns "/Game/X", "<Project>/Content/X", "X.X" object paths and file paths into a game file.</summary>
    public static bool TryResolveFile(AbstractFileProvider provider, string input, out GameFile file)
    {
        var p = input.Trim().Replace('\\', '/');
        if (provider.TryGetGameFile(p, out file!)) return true;

        var trimmed = p.TrimStart('/');
        if (provider.TryGetGameFile(trimmed, out file!)) return true;

        // object path "Pkg.Obj" or "Pkg.Obj:Sub" -> package
        var noSub = p.Contains(':') ? p[..p.IndexOf(':')] : p;
        var lastSlash = noSub.LastIndexOf('/');
        var dot = noSub.LastIndexOf('.');
        if (dot > lastSlash)
        {
            var pkg = noSub[..dot];
            foreach (var ext in new[] { ".uasset", ".umap" })
                if (provider.TryGetGameFile(pkg + ext, out file!)) return true;
        }
        else
        {
            foreach (var ext in new[] { ".uasset", ".umap" })
                if (provider.TryGetGameFile(noSub + ext, out file!)) return true;
        }

        file = null!;
        return false;
    }

    public static GameFile ResolveFile(AbstractFileProvider provider, string input)
        => TryResolveFile(provider, input, out var f) ? f : throw new KeyNotFoundException($"No game file matches '{input}'. Use search_files to find the right path.");

    /// <summary>Normalizes a folder path to the index form ("<Project>/Content/Characters").</summary>
    public static string NormalizeDir(AbstractFileProvider provider, string? input)
    {
        if (string.IsNullOrWhiteSpace(input)) return "";
        var p = input.Trim().Replace('\\', '/').Trim('/');
        if (p.StartsWith("Game/", StringComparison.OrdinalIgnoreCase) || p.Equals("Game", StringComparison.OrdinalIgnoreCase))
            p = provider.ProjectName + "/Content" + p[4..];
        return p;
    }

    /// <summary>"<Project>/Content/A/B.uasset" -> "/Game/A/B" (the package name UE uses in references).</summary>
    public static string ToPackageName(AbstractFileProvider provider, GameFile file)
    {
        var p = file.PathWithoutExtension;
        var prefix = provider.ProjectName + "/Content/";
        if (p.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            return "/Game/" + p[prefix.Length..];
        // plugins: "Proj/Plugins/.../PluginName/Content/X" -> "/PluginName/X"
        var idx = p.IndexOf("/Content/", StringComparison.OrdinalIgnoreCase);
        if (idx > 0)
        {
            var before = p[..idx];
            var plugin = before[(before.LastIndexOf('/') + 1)..];
            if (p.StartsWith("Engine/Content/", StringComparison.OrdinalIgnoreCase)) plugin = "Engine";
            return "/" + plugin + "/" + p[(idx + "/Content/".Length)..];
        }
        return "/" + p;
    }

    // ---------- dependency helpers ----------

    private static readonly FieldInfo[] IoPackageFields =
        typeof(IoPackage).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

    /// <summary>Package ids this Zen package imports, read without loading the imported packages.</summary>
    public static FPackageId[]? GetImportedPackageIds(IoPackage pkg)
    {
        foreach (var f in IoPackageFields)
        {
            var val = f.GetValue(pkg);
            if (val is null) continue;
            var idsField = val.GetType().GetField("ImportedPackageIds", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (idsField?.GetValue(val) is FPackageId[] ids) return ids;
        }
        return null;
    }

    /// <summary>Hard dependencies as package names (/Game/...).</summary>
    public static List<string> GetDependencies(AbstractFileProvider provider, IPackage pkg)
    {
        var result = new List<string>();
        switch (pkg)
        {
            case IoPackage io:
            {
                var ids = GetImportedPackageIds(io);
                if (ids is not null && provider is AbstractVfsFileProvider vfs)
                {
                    foreach (var id in ids)
                        result.Add(vfs.FilesById.TryGetValue(id, out var f) ? ToPackageName(provider, f) : $"<unknown package id 0x{id.id:X16}>");
                }
                else
                {
                    foreach (var dep in io.ImportedPackages.Value)
                        if (dep is not null) result.Add(dep.Name);
                }
                break;
            }
            case Package legacy:
                foreach (var imp in legacy.ImportMap)
                    if (imp.ClassName.Text == "Package")
                        result.Add(imp.ObjectName.Text);
                break;
        }
        return result.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Soft references (/Game/... strings in the name map).</summary>
    public static List<string> GetSoftReferences(IPackage pkg, string selfName)
        => pkg.NameMap
            .Select(n => n.Name ?? "")
            .Where(n => n.StartsWith('/') && n.Length > 2 && n.IndexOf('/', 1) > 0 && !n.Equals(selfName, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
}

/// <summary>DefaultFileProvider that skips archives matching wildcard patterns (installed mods).</summary>
public sealed class FilteredFileProvider(string dir, VersionContainer versions, string[]? excludePatterns, List<string> skipped)
    : DefaultFileProvider(dir, SearchOption.AllDirectories, versions, StringComparer.OrdinalIgnoreCase)
{
    public override void RegisterVfs(FileInfo file)
    {
        if (McpConfig.MatchesAny(file.FullName, excludePatterns))
        {
            lock (skipped) skipped.Add(file.Name);
            return;
        }
        base.RegisterVfs(file);
    }
}

/// <summary>Folder tree over the provider's file list, for fast listing.</summary>
public sealed class DirIndex
{
    public sealed class Node
    {
        public readonly SortedSet<string> Dirs = new(StringComparer.OrdinalIgnoreCase);
        public readonly List<GameFile> Files = [];
        public int TotalFiles;
    }

    public Dictionary<string, Node> Nodes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public int FileCount { get; private set; }

    /// <summary>Paths present in more than one archive: path -> lower-priority copies (the winner is in Nodes).</summary>
    public Dictionary<string, List<GameFile>> Shadowed { get; } = new(StringComparer.OrdinalIgnoreCase);

    public static string ArchiveOf(GameFile f) => f is CUE4Parse.UE4.VirtualFileSystem.VfsEntry ve ? ve.Vfs.Name : "loose file";

    /// <summary>Note like " [from mod.pak, overrides base.utoc]" for files that exist in several archives.</summary>
    public string OverrideNote(GameFile f)
        => Shadowed.TryGetValue(f.Path, out var lower)
            ? $"  [from {ArchiveOf(f)}, overrides {string.Join(", ", lower.Select(ArchiveOf).Distinct())}]"
            : "";

    public static DirIndex Build(IEnumerable<GameFile> files)
    {
        var idx = new DirIndex();
        var root = idx.Nodes[""] = new Node();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files) // highest-priority archive first
        {
            if (f.IsUePackagePayload) continue; // .uexp/.ubulk belong to their .uasset
            if (!seen.Add(f.Path))
            {
                if (!idx.Shadowed.TryGetValue(f.Path, out var list)) idx.Shadowed[f.Path] = list = [];
                list.Add(f);
                continue;
            }
            idx.FileCount++;
            var dir = f.Directory == f.Path ? "" : f.Directory;
            idx.GetOrAdd(dir).Files.Add(f);

            // walk up, registering folders and counting files
            var cur = dir;
            root.TotalFiles++;
            while (cur.Length > 0)
            {
                var node = idx.GetOrAdd(cur);
                node.TotalFiles++;
                var slash = cur.LastIndexOf('/');
                var parent = slash < 0 ? "" : cur[..slash];
                var name = slash < 0 ? cur : cur[(slash + 1)..];
                idx.GetOrAdd(parent).Dirs.Add(name);
                cur = parent;
            }
        }
        foreach (var n in idx.Nodes.Values)
            n.Files.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase));
        return idx;
    }

    private Node GetOrAdd(string dir)
    {
        if (!Nodes.TryGetValue(dir, out var n))
            Nodes[dir] = n = new Node();
        return n;
    }

    /// <summary>All files under a folder (recursive or not).</summary>
    public IEnumerable<GameFile> FilesUnder(string dir, bool recursive)
    {
        if (!Nodes.TryGetValue(dir, out var node)) yield break;
        foreach (var f in node.Files) yield return f;
        if (!recursive) yield break;
        foreach (var sub in node.Dirs)
            foreach (var f in FilesUnder(dir.Length == 0 ? sub : dir + "/" + sub, true))
                yield return f;
    }
}



