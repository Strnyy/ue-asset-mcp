using System.Collections.Concurrent;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Exporters;
using CUE4Parse_Conversion.Options;
using Newtonsoft.Json;

namespace UeAssetMcp;

public sealed class ExportRequest
{
    public bool Auto { get; init; } = true;
    public bool Json { get; init; }
    public bool Raw { get; init; }
    public string[]? ClassFilter { get; init; }
    public EMeshFormat MeshFormat { get; init; } = EMeshFormat.ActorX;
    public ETextureFormat TextureFormat { get; init; } = ETextureFormat.Png;
    public EMeshQuality MeshQuality { get; init; } = EMeshQuality.Highest;
    public bool ExportMaterials { get; init; } = true;
    public ETexturePlatform TexturePlatform { get; init; } = ETexturePlatform.DesktopMobile;
    public required string OutputDirectory { get; init; }

    public static (bool auto, bool json, bool raw) ParseModes(string[]? modes)
    {
        if (modes is null || modes.Length == 0) return (true, false, false);
        bool a = false, j = false, r = false;
        foreach (var m in modes)
            switch (m.Trim().ToLowerInvariant())
            {
                case "auto": case "convert": case "model": case "texture": case "animation": a = true; break;
                case "json": case "properties": j = true; break;
                case "raw": case "uasset": r = true; break;
                default: throw new ArgumentException($"Unknown mode '{m}'. Use auto, json or raw.");
            }
        return (a, j, r);
    }

    public static EMeshFormat ParseMeshFormat(string? s) => (s ?? "psk").Trim().ToLowerInvariant() switch
    {
        "psk" or "pskx" or "psa" or "actorx" => EMeshFormat.ActorX,
        "gltf" or "glb" or "gltf2" => EMeshFormat.Gltf2,
        "uemodel" or "ueformat" or "ueanim" => EMeshFormat.UEFormat,
        "usd" or "usda" => EMeshFormat.USD,
        _ => throw new ArgumentException($"Unknown mesh_format '{s}'. Use psk, gltf, uemodel or usd.")
    };

    public static ETextureFormat ParseTextureFormat(string? s) => (s ?? "png").Trim().ToLowerInvariant() switch
    {
        "png" => ETextureFormat.Png,
        "tga" => ETextureFormat.Tga,
        "jpg" or "jpeg" => ETextureFormat.Jpeg,
        "webp" => ETextureFormat.Webp,
        _ => throw new ArgumentException($"Unknown texture_format '{s}'. Use png, tga, jpeg or webp.")
    };

    public ExportOptions ToOptions() => new(
        meshFormat: MeshFormat,
        meshQuality: MeshQuality,
        texturePlatform: TexturePlatform,
        textureFormat: TextureFormat,
        exportMaterials: ExportMaterials);
}

public sealed class ExportReport
{
    public string OutputDirectory { get; set; } = "";
    public int InputFiles { get; set; }
    public int WrittenFiles => Written.Count;
    public int Failures => Failed.Count;
    public ConcurrentBag<string> Written { get; } = [];
    public ConcurrentBag<string> Failed { get; } = [];
    public int SkippedByFilter;
    public TimeSpan Duration { get; set; }

    public string ToText(int maxListed = 150)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Output: {OutputDirectory}");
        sb.AppendLine($"Inputs: {InputFiles}, files written: {WrittenFiles}, failures: {Failures}, skipped by class filter: {SkippedByFilter}, took {Duration.TotalSeconds:F1}s");
        var written = Written.Select(p => Path.GetRelativePath(OutputDirectory, p)).Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (written.Count > 0)
        {
            sb.AppendLine().AppendLine("Written:");
            foreach (var w in written.Take(maxListed)) sb.AppendLine("  " + w);
            if (written.Count > maxListed) sb.AppendLine($"  ... and {written.Count - maxListed} more");
        }
        if (!Failed.IsEmpty)
        {
            sb.AppendLine().AppendLine("Failed:");
            foreach (var f in Failed.Order().Take(60)) sb.AppendLine("  " + f);
            if (Failed.Count > 60) sb.AppendLine($"  ... and {Failed.Count - 60} more (see log)");
        }
        return sb.ToString();
    }
}

public static class Exporting
{
    private const int BatchSize = 250;

    public static readonly JsonSerializerSettings JsonSettings = new() { Formatting = Formatting.Indented };

    public static string SerializeExports(IEnumerable<UObject> exports) => JsonConvert.SerializeObject(exports, JsonSettings);

    public static async Task<ExportReport> ExportAsync(AbstractFileProvider provider, IReadOnlyList<GameFile> files, ExportRequest req, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var outDir = Path.GetFullPath(req.OutputDirectory);
        Directory.CreateDirectory(outDir);
        var report = new ExportReport { OutputDirectory = outDir, InputFiles = files.Count };
        var options = req.ToOptions();
        var parallel = new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ct };

        foreach (var batch in files.Chunk(BatchSize))
        {
            ct.ThrowIfCancellationRequested();

            // raw data gets its own session: it shares ObjectPath with the converted export and would be de-duplicated
            if (req.Raw)
            {
                var rawSession = new ExportSession { MaxDegreeOfParallelism = Environment.ProcessorCount };
                foreach (var f in batch) rawSession.Add(new RawDataExporter(f, provider));
                Collect(report, await rawSession.RunAsync(outDir, options, null, ct));
            }

            if (!req.Auto && !req.Json) continue;

            var session = new ExportSession { MaxDegreeOfParallelism = Environment.ProcessorCount };
            var sessionLock = new Lock();
            await Parallel.ForEachAsync(batch, parallel, async (file, token) =>
            {
                if (!file.IsUePackage)
                {
                    // non-package files (wem, bnk, ini, json, ...) are only meaningful raw
                    if (req.Auto && !req.Raw)
                        lock (sessionLock) session.Add(new RawDataExporter(file, provider));
                    return;
                }

                CUE4Parse.UE4.Assets.IPackage pkgResult;
                try { pkgResult = await provider.LoadPackageAsync(file).ConfigureAwait(false); }
                catch (Exception e)
                {
                    report.Failed.Add($"{file.Path}: could not load package: {e.GetType().Name}: {e.Message}");
                    return;
                }

                var exports = new List<UObject>();
                for (var i = 0; i < pkgResult.ExportsLazy.Length; i++)
                {
                    try { exports.Add(pkgResult.ExportsLazy[i].Value); }
                    catch (Exception e) { report.Failed.Add($"{file.Path} export #{i}: {e.GetType().Name}: {e.Message}"); }
                }

                var wroteJson = false;
                if (req.Json)
                {
                    WriteJson(outDir, file, exports, report);
                    wroteJson = true;
                }

                if (!req.Auto) return;
                var added = 0;
                foreach (var export in exports)
                {
                    if (req.ClassFilter is { Length: > 0 } && !req.ClassFilter.Any(c => export.ExportType.Contains(c, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    try
                    {
                        lock (sessionLock) session.Add(export);
                        added++;
                    }
                    catch (NotSupportedException) { }
                    catch (Exception e) { report.Failed.Add($"{file.Path}:{export.Name}: {e.GetType().Name}: {e.Message}"); }
                }

                if (added == 0)
                {
                    if (req.ClassFilter is { Length: > 0 }) { Interlocked.Increment(ref report.SkippedByFilter); return; }
                    if (!wroteJson) WriteJson(outDir, file, exports, report); // FModel-like fallback: properties
                }
            }).ConfigureAwait(false);

            Collect(report, await session.RunAsync(outDir, options, null, ct));
        }

        report.Duration = sw.Elapsed;
        return report;
    }

    private static void WriteJson(string outDir, GameFile file, List<UObject> exports, ExportReport report)
    {
        try
        {
            var path = Path.Combine(outDir, file.PathWithoutExtension.Replace('/', Path.DirectorySeparatorChar) + ".json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, SerializeExports(exports));
            report.Written.Add(path);
        }
        catch (Exception e)
        {
            report.Failed.Add($"{file.Path} (json): {e.GetType().Name}: {e.Message}");
        }
    }

    private static void Collect(ExportReport report, IReadOnlyList<ExportResult> results)
    {
        foreach (var r in results)
        {
            if (r.Success && r.DiskFilePaths is not null)
                foreach (var p in r.DiskFilePaths) report.Written.Add(p);
            else if (!r.Success)
                report.Failed.Add($"{r.ObjectPath}: {r.Error?.GetType().Name}: {r.Error?.Message}");
        }
    }
}

