using System.Text;
using System.Text.RegularExpressions;
using CUE4Parse.UE4.Versions;

namespace UeAssetMcp;

/// <summary>Looks at an installed game folder and suggests how to open it (archives, project, UE version, EGame).</summary>
public static partial class GameDetection
{
    public sealed record ArchiveInfo(string Path, string Extension, long Size);

    public sealed class Result
    {
        public string Directory { get; init; } = "";
        public List<ArchiveInfo> Archives { get; } = [];
        public List<string> PakFolders { get; } = [];
        public string? ProjectName { get; set; }
        public List<string> Executables { get; } = [];
        public string? EngineBranch { get; set; }
        public (int Major, int Minor)? EngineVersion { get; set; }
        public List<string> SuggestedGames { get; } = [];
        public List<string> MappingsFiles { get; } = [];
        public int IgnoredArchives { get; set; }
    }

    public static bool IsUnderContentPaks(string path)
        => path.Replace('\\', '/').Contains("/Content/Paks/", StringComparison.OrdinalIgnoreCase);

    private static readonly string[] ArchiveExtensions = [".pak", ".utoc"];

    public static Result Detect(string directory, bool scanExecutable = true)
    {
        var dir = Path.GetFullPath(directory);
        if (!System.IO.Directory.Exists(dir)) throw new DirectoryNotFoundException($"Folder not found: {dir}");
        var r = new Result { Directory = dir };

        foreach (var f in SafeEnumerate(dir, "*.*"))
        {
            var ext = Path.GetExtension(f);
            if (ArchiveExtensions.Contains(ext, StringComparer.OrdinalIgnoreCase))
                r.Archives.Add(new ArchiveInfo(f, ext.TrimStart('.').ToLowerInvariant(), new FileInfo(f).Length));
            else if (ext.Equals(".usmap", StringComparison.OrdinalIgnoreCase))
                r.MappingsFiles.Add(f);
        }

        // Unreal keeps its archives in <Project>/Content/Paks; other .pak files (e.g. Chromium resources) are ignored.
        var ue = r.Archives.Where(a => IsUnderContentPaks(a.Path)).ToList();
        if (ue.Count > 0 && ue.Count < r.Archives.Count)
        {
            r.IgnoredArchives = r.Archives.Count - ue.Count;
            r.Archives.Clear();
            r.Archives.AddRange(ue);
        }
        r.PakFolders.AddRange(r.Archives.Select(a => Path.GetDirectoryName(a.Path)!).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));
        r.ProjectName = GuessProjectName(r.Archives);

        r.Executables.AddRange(FindExecutables(dir, r.ProjectName));
        if (scanExecutable)
        {
            foreach (var exe in r.Executables)
            {
                var branch = FindEngineBranch(exe);
                if (branch is null) continue;
                r.EngineBranch = branch;
                r.EngineVersion = ParseEngineVersion(branch);
                break;
            }
        }

        var hints = new List<string>();
        if (r.ProjectName is not null) hints.Add(r.ProjectName);
        hints.Add(Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)));
        r.SuggestedGames.AddRange(SuggestGames(r.EngineVersion, hints));
        return r;
    }

    private static IEnumerable<string> SafeEnumerate(string dir, string pattern)
    {
        var opts = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        return System.IO.Directory.EnumerateFiles(dir, pattern, opts);
    }

    /// <summary>"X/MyGame/Content/Paks" (or a sub-folder of it) -> "MyGame".</summary>
    public static string? ProjectOf(string pathInsidePaks)
    {
        var parts = pathInsidePaks.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var i = parts.Length - 1; i >= 2; i--)
            if (parts[i].Equals("Paks", StringComparison.OrdinalIgnoreCase) && parts[i - 1].Equals("Content", StringComparison.OrdinalIgnoreCase))
                return parts[i - 2];
        return null;
    }

    /// <summary>The project that owns the most archive data (so the game wins over e.g. Engine/Programs/CrashReportClient).</summary>
    public static string? GuessProjectName(IEnumerable<ArchiveInfo> archives)
        => archives
            .Select(a => (project: ProjectOf(Path.GetDirectoryName(a.Path) + "/"), a.Size))
            .Where(x => x.project is not null)
            .GroupBy(x => x.project!, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(g => g.Sum(x => x.Size))
            .Select(g => g.Key)
            .FirstOrDefault();

    /// <summary>Shipping executables first (Binaries/Win64/*-Shipping.exe), then other exes in Binaries folders.</summary>
    public static List<string> FindExecutables(string dir, string? projectName)
    {
        var exes = SafeEnumerate(dir, "*.exe")
            .Where(e => e.Replace('\\', '/').Contains("/Binaries/", StringComparison.OrdinalIgnoreCase))
            .ToList();
        return exes
            .OrderByDescending(e => Path.GetFileName(e).Contains("-Shipping", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => projectName is not null && Path.GetFileName(e).StartsWith(projectName, StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(e => new FileInfo(e).Length)
            .ToList();
    }

    [GeneratedRegex(@"\+\+UE(?<major>[45])\+(?:Release|Main|Dev)[-+](?<ver>[0-9]+\.[0-9]+)?[A-Za-z0-9_.\-+]*", RegexOptions.CultureInvariant)]
    private static partial Regex BranchRegex();

    /// <summary>
    /// Searches an executable for the engine branch string Unreal compiles in ("++UE5+Release-5.3").
    /// Returns null if not found (packed or protected executables often hide it).
    /// </summary>
    public static string? FindEngineBranch(string exePath, int chunkSize = 16 * 1024 * 1024)
    {
        var ascii = "++UE"u8.ToArray();
        var utf16 = Encoding.Unicode.GetBytes("++UE");
        const int tail = 256;
        using var fs = new FileStream(exePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16, FileOptions.SequentialScan);
        var buf = new byte[chunkSize + tail];
        var carry = 0;
        int read;
        while ((read = fs.Read(buf, carry, chunkSize)) > 0)
        {
            var len = carry + read;
            var span = buf.AsSpan(0, len);
            var final = fs.Position >= fs.Length;
            var hit = ExtractBranch(span, ascii, false, final) ?? ExtractBranch(span, utf16, true, final);
            if (hit is not null) return hit;
            carry = Math.Min(tail, len);
            Array.Copy(buf, len - carry, buf, 0, carry);
        }
        return null;
    }

    // A string cut off by the end of a chunk is skipped here; the carried-over tail finds it whole in the next chunk.
    private static string? ExtractBranch(ReadOnlySpan<byte> data, byte[] needle, bool wide, bool final)
    {
        var offset = 0;
        while (true)
        {
            var i = data[offset..].IndexOf(needle);
            if (i < 0) return null;
            var start = offset + i;
            var sb = new StringBuilder();
            var step = wide ? 2 : 1;
            var cut = true;
            for (var p = start; p + step <= data.Length && sb.Length < 120; p += step)
            {
                var c = (char) data[p];
                if ((wide && data[p + 1] != 0) || c < 0x21 || c > 0x7e) { cut = false; break; }
                sb.Append(c);
            }
            if (sb.Length >= 120) cut = false;
            var s = sb.ToString();
            if ((!cut || final) && BranchRegex().IsMatch(s)) return BranchRegex().Match(s).Value;
            offset = start + needle.Length;
        }
    }

    /// <summary>"++UE5+Release-5.3" -> (5, 3); "++UE4+Release-4.27-CL-123" -> (4, 27); unknown -> null.</summary>
    public static (int Major, int Minor)? ParseEngineVersion(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch)) return null;
        var m = BranchRegex().Match(branch);
        if (!m.Success || !m.Groups["ver"].Success) return null;
        var parts = m.Groups["ver"].Value.Split('.');
        return int.TryParse(parts[0], out var major) && int.TryParse(parts[1], out var minor) ? (major, minor) : null;
    }

    /// <summary>
    /// Accepts "5.3", "UE5.3", "GAME_UE5_3" or any EGame name ("GAME_MarvelRivals") and returns the EGame name.
    /// </summary>
    public static string NormalizeGame(string input)
    {
        var s = input.Trim();
        if (Enum.TryParse<EGame>(s, true, out var g) && !int.TryParse(s, out _)) return g.ToString();
        if (Enum.TryParse<EGame>("GAME_" + s, true, out g)) return g.ToString();
        var m = Regex.Match(s, @"^(?:UE)?\s*([45])[._ ]([0-9]+)$", RegexOptions.IgnoreCase);
        if (m.Success && Enum.TryParse<EGame>($"GAME_UE{m.Groups[1].Value}_{m.Groups[2].Value}", true, out g)) return g.ToString();
        throw new ArgumentException($"Unknown UE version or EGame '{input}'. Use e.g. '5.3', 'GAME_UE5_3' or a game-specific name; detect_game lists suggestions.");
    }

    /// <summary>
    /// Game-specific EGame names whose name matches a hint (project or folder name), then the generic one for the
    /// detected engine version. Game-specific entries matter: some games change the package format.
    /// </summary>
    public static List<string> SuggestGames((int Major, int Minor)? version, IEnumerable<string> nameHints)
    {
        var result = new List<string>();
        var names = Enum.GetNames<EGame>();
        foreach (var hint in nameHints.Select(Simplify).Where(h => h.Length >= 4).Distinct())
        {
            foreach (var n in names)
            {
                if (!n.StartsWith("GAME_", StringComparison.Ordinal) || n.StartsWith("GAME_UE", StringComparison.Ordinal)) continue;
                var simple = Simplify(n[5..]);
                if (simple.Length >= 4 && IsCloseMatch(simple, hint) && !result.Contains(n))
                    result.Add(n);
            }
        }
        if (version is { } v)
        {
            var generic = $"GAME_UE{v.Major}_{v.Minor}";
            if (Enum.TryParse<EGame>(generic, out _) && !result.Contains(generic)) result.Add(generic);
        }
        return result;
    }

    // equal, or one contains the other and they are of similar length ("marvelrivals" ~ "marvelrivalsdemo", not "marvel")
    private static bool IsCloseMatch(string a, string b)
    {
        if (a == b) return true;
        var (shortS, longS) = a.Length <= b.Length ? (a, b) : (b, a);
        return longS.Contains(shortS) && shortS.Length >= 0.6 * longS.Length;
    }

    private static string Simplify(string s) => new(s.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
}
