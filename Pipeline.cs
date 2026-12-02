using System.Diagnostics;
using System.Text;

namespace GolfzonExport;

/// <summary>
/// One level as reported by `--list-umaps`. <see cref="Path"/> is the exact mount path `--umap` needs;
/// the size and archive are display-only context, so the picker can tell a 400 KB stub level from the
/// multi-hundred-MB course, and which pak a level actually came from when several are mounted.
/// </summary>
public sealed class UmapEntry(string path, long size, string archive)
{
    public string Path { get; } = path;
    public long Size { get; } = size;
    public string Archive { get; } = archive;

    /// <summary>
    /// Parses the "&lt;path&gt;|&lt;bytes&gt;|&lt;archive&gt;" payload of a `[umap] ` line. Tolerates a
    /// bare path with no trailing fields so an older/newer CLI on the other side degrades to just the
    /// path rather than dropping the level from the picker entirely.
    /// </summary>
    public static UmapEntry? Parse(string payload)
    {
        if (string.IsNullOrWhiteSpace(payload)) return null;

        var parts = payload.Split('|');
        var path = parts[0].Trim();
        if (path.Length == 0) return null;

        var size = parts.Length > 1 && long.TryParse(parts[1].Trim(), out var n) ? n : -1;
        var archive = parts.Length > 2 ? parts[2].Trim() : "";
        return new UmapEntry(path, size, archive);
    }

    /// <summary>
    /// ComboBox renders items by ToString(), so this is the picker's display text. The archive is
    /// deliberately absent: the picker groups by pak, so the enclosing group header already names it
    /// and repeating it on every row would just be noise. The indent is what makes a row read as
    /// belonging to the header above it.
    /// </summary>
    public override string ToString() =>
        Size >= 0 ? $"    {Path}  ({FormatSize(Size)})" : $"    {Path}";

    /// <summary>
    /// Shared by the CLI's own `--list-umaps` output, so a human reading the log and a user reading the
    /// picker see the same rendering of the same number.
    /// </summary>
    public static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double v = bytes;
        var i = 0;
        while (v >= 1024 && i < units.Length - 1) { v /= 1024; i++; }
        return i == 0 ? $"{bytes} B" : $"{v:0.#} {units[i]}";
    }
}

public sealed class PipelineOptions
{
    public string Paks = "";
    public string AesKey = "";
    public string OutputDirectory = "";
    public string Game = "GAME_UE5_3";
    public string? Mappings;
    public string? MappingsDir;
    /// <summary>Mount-path globs forwarded as --exclude to every GolfzonExport stage. The GUI's
    /// "skip Unreal Engine default content" box puts "Engine/**" here.</summary>
    public List<string> Excludes = [];
    /// <summary>Forwarded as --resume to every GolfzonExport stage: skip packages already recorded in
    /// that stage's own <c>meshes/.progress</c> (etc.) from an interrupted earlier run against this
    /// same output folder.</summary>
    public bool Resume;
    // Forwarded as --export-timeout to every GolfzonExport stage (Program.cs default is 120s too, so
    // this only matters when the GUI overrides it). 0 disables the worker process entirely and
    // converts inline instead - "wait forever," useful for content confirmed merely slow rather than
    // stuck (e.g. a big merged foliage-field StaticMesh measured at 281.7s, or a chunked Landscape).
    public int ExportTimeoutSeconds = 120;

    // Forwarded as --workers to every GolfzonExport stage. 0 keeps Program.cs's own default
    // (Environment.ProcessorCount) instead of pinning a specific lane count.
    public int Workers;

    /// <summary>Forwarded as --umap to every GolfzonExport stage: restrict the whole run to this level
    /// and the packages it transitively references (see Program.ResolveUmapClosure) instead of every
    /// package in the paks. Null/empty extracts everything, the pre-existing behaviour.</summary>
    public string? Umap;

    /// <summary>Writes a .level.json per .umap describing actor placement, for rebuilding the level in a
    /// new Unreal project (unreal_import_level.py consumes it). Cheap - seconds - and the only stage that
    /// captures the scene rather than assets.</summary>
    public bool Level = true;

    /// <summary>Landscape geometry as chunked meshes.</summary>
    public bool Landscapes = true;

    /// <summary>The landscape's heightmap and per-layer weightmaps at full course extent, into
    /// <c>landscape_maps/</c>. Separate from Landscapes because it is a different deliverable, not a
    /// variation on it: the chunk meshes are geometry to place, these images are what a real Unreal
    /// Landscape is rebuilt from - and only a real Landscape can grow landscape grass. Cheap (no mesh
    /// is built, so none of the memory pressure chunking exists to bound) and needed by the grass
    /// pass, so it defaults on.</summary>
    public bool LandscapeMaps = true;
    /// <summary>Static/skeletal meshes as .glb, plus each material's .json sidecar and the textures that
    /// material references - which is what unreal_import_level.py rebuilds materials from.</summary>
    public bool Meshes = true;
    /// <summary>Every texture in scope as .png. Broader than what the mesh stage incidentally writes, and
    /// the importer's fallback when a material instance's own sidecar records no textures.</summary>
    public bool Textures = true;

    /// <summary>FoliageType and LandscapeGrassType parameters as .json, into <c>foliage/</c>. This game's
    /// grass exists ONLY as these parameters plus a landscape weightmap - no instances are cooked - so
    /// this is the only record of which mesh to scatter and how densely, and unreal_import_level.py needs
    /// it to build the grass. Seconds to run: it serializes property blocks and converts no geometry.
    /// </summary>
    public bool Foliage = true;

    /// <summary>Re-links each mesh's textures onto its .glb with Blender, into <c>meshes_textured/</c>.
    /// Off by default and last in the plan: it needs the Meshes and Textures stages to have run, needs
    /// Blender installed, and its output is for use OUTSIDE Unreal - the Unreal importer builds better
    /// materials from the sidecars than glTF import can from embedded textures.</summary>
    public bool Materialize;

    /// <summary>Puts a terrain material on each landscape chunk .glb with Blender, into
    /// <c>landscape_textured/</c>. Unlike Materialize this one IS worth having on the Unreal path: the
    /// chunk .glb carries a material name and nothing else, so without it the importer has to rebuild a
    /// terrain material from weightmaps node by node. Needs the Level, Landscapes and Textures stages -
    /// Level because the course-wide baked texture is found by map name and placed by QuadExtent, both of
    /// which only the manifest records.</summary>
    public bool MaterializeLandscape;

    /// <summary>blender.exe for the Materialize stages. Null/empty auto-detects (PATH, then the usual
    /// install folders); see Pipeline.ResolveBlender.</summary>
    public string? BlenderExe;
}

/// <summary>
/// Runs the whole extraction end to end.
///
/// The stages are executed as child processes rather than inline calls, deliberately: the extraction
/// stages re-invoke this same executable in CLI mode, so the UI and the command line always run
/// identical code. Every stage streams its output to the log callback so the UI shows real progress
/// instead of freezing.
/// </summary>
public static class Pipeline
{
    public sealed record Stage(string Name, string Exe, string[] Args, string? Note = null,
                               string? OutDir = null);

    public static IReadOnlyList<string> Validate(PipelineOptions o)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(o.Paks) || (!Directory.Exists(o.Paks) && !File.Exists(o.Paks)))
            errors.Add("Paks path does not exist.");
        if (string.IsNullOrWhiteSpace(o.OutputDirectory))
            errors.Add("Output folder is required.");

        // Checked here rather than left to fail at the stage: the Materialize stages run last, so a missing
        // Blender would otherwise surface after every long extraction stage has already finished.
        if (o.Materialize || o.MaterializeLandscape)
        {
            if (ResolveBlender(o.BlenderExe) is null)
                errors.Add(string.IsNullOrWhiteSpace(o.BlenderExe)
                    ? "Materialize needs Blender: none found on PATH or under Program Files\\Blender Foundation. "
                      + "Set the Blender path, or untick the Materialize steps."
                    : $"Blender not found at {o.BlenderExe}.");
        }
        if (o.Materialize)
        {
            if (!File.Exists(Path.Combine(ScriptDirectory, "blender_materialize.py")))
                errors.Add("blender_materialize.py is missing from " + ScriptDirectory + ".");
            if (!o.Meshes || !o.Textures)
                errors.Add("Materialize reads the Meshes and Textures stages' output - tick both, or run "
                           + "it after a run that produced them.");
        }
        if (o.MaterializeLandscape)
        {
            if (!File.Exists(Path.Combine(ScriptDirectory, "blender_landscape_materialize.py")))
                errors.Add("blender_landscape_materialize.py is missing from " + ScriptDirectory + ".");
            // Level is as load-bearing here as Landscapes: without the manifest's Umap + QuadExtent the
            // script cannot find or place the baked course texture, and silently drops to a layer blend -
            // the difference between the course's real colours and an average of its detail textures.
            if (!o.Landscapes || !o.Textures || !o.Level)
                errors.Add("Materialize landscape reads the Level, Landscapes and Textures stages' output - "
                           + "tick all three, or run it after a run that produced them.");
        }

        var key = (o.AesKey ?? "").Trim();
        if (key.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) key = key[2..];
        if (key.Length != 64 || !key.All(Uri.IsHexDigit))
            errors.Add("AES key must be 64 hex digits (an optional 0x prefix is fine).");

        return errors;
    }

    /// <summary>
    /// blender.exe for the Materialize stage: the explicit path if given, else PATH, else the newest
    /// versioned install folder, else null.
    ///
    /// Auto-detection rather than a required setting because Blender's Windows installer does not put
    /// itself on PATH, so "blender" alone fails on a machine that plainly has it installed. The
    /// highest-numbered folder wins: ordinal-descending on the folder name is right for "Blender 4.2" vs
    /// "Blender 3.6" and wrong only if someone has a two-digit major beside a one-digit one, which the
    /// explicit setting covers.
    /// </summary>
    public static string? ResolveBlender(string? configured)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return File.Exists(configured) ? Path.GetFullPath(configured) : null;

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(dir)) continue;
            string candidate;
            try { candidate = Path.Combine(dir.Trim(), "blender.exe"); } catch { continue; }
            if (File.Exists(candidate)) return candidate;
        }

        foreach (var root in new[]
                 {
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                     Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                 })
        {
            var baseDir = Path.Combine(root, "Blender Foundation");
            if (!Directory.Exists(baseDir)) continue;
            foreach (var versionDir in Directory.GetDirectories(baseDir)
                         .OrderByDescending(d => Path.GetFileName(d), StringComparer.OrdinalIgnoreCase))
            {
                var candidate = Path.Combine(versionDir, "blender.exe");
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    /// <summary>
    /// A pak file can be passed instead of a folder; CUE4Parse mounts directories, so use its parent.
    /// </summary>
    public static string ResolvePaksDirectory(string paks) =>
        File.Exists(paks) ? Path.GetDirectoryName(Path.GetFullPath(paks))! : Path.GetFullPath(paks);

    public static string NormalizeKey(string key)
    {
        var k = (key ?? "").Trim();
        return k.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? k : "0x" + k;
    }

    public static List<Stage> Plan(PipelineOptions o)
    {
        var self = Environment.ProcessPath ?? "GolfzonExport.exe";

        var paks = ResolvePaksDirectory(o.Paks);
        var key = NormalizeKey(o.AesKey);
        var outDir = Path.GetFullPath(o.OutputDirectory);

        var landscapeDir = Path.Combine(outDir, "landscape");
        var landscapeMapsDir = Path.Combine(outDir, "landscape_maps");
        var foliageDir = Path.Combine(outDir, "foliage");
        var meshDir = Path.Combine(outDir, "meshes");
        var texDir = Path.Combine(outDir, "textures");

        // Excludes and --resume go in `common` so every stage honours them.
        string[] common = [
            "--paks", paks, "--aes", key, "--game", o.Game,
            .. o.Excludes.SelectMany(x => new[] { "--exclude", x }),
            .. o.Resume ? ["--resume"] : Array.Empty<string>(),
            "--export-timeout", o.ExportTimeoutSeconds.ToString(),
            .. o.Workers > 0 ? ["--workers", o.Workers.ToString()] : Array.Empty<string>(),
            // Each stage re-walks the closure once in its own orchestrator process (~6s on the dev
            // copy's Practice_park1) - worth it to keep every stage independently runnable, and far
            // cheaper than the stage's actual conversion work either way.
            .. !string.IsNullOrWhiteSpace(o.Umap) ? ["--umap", o.Umap!] : Array.Empty<string>(),
        ];

        // Meshes/Textures/Audio each re-invoke this same exe as a fresh child process (see RunAsync
        // below), and every child mounts the same immutable paks for this one run - so if no explicit
        // --mappings was given, brute-forcing the whole usmaps/ archive independently in all three
        // children is pure waste; the answer cannot differ between them. Have the first such stage
        // discover it AND save its pick to a temp file (--save-mappings), then point every later
        // GolfzonExport.exe stage straight at that file with plain --mappings, skipping the sweep
        // entirely for them.
        var autoDiscover = string.IsNullOrWhiteSpace(o.Mappings) && !string.IsNullOrWhiteSpace(o.MappingsDir);
        var resolvedMappingsPath = Path.Combine(Path.GetTempPath(), $"GolfzonExport_{Guid.NewGuid():N}.usmap");
        var discoverArgs = new List<string> { "--mappings-dir", o.MappingsDir ?? "", "--save-mappings", resolvedMappingsPath };
        var resolvedArgs = new List<string> { "--mappings", resolvedMappingsPath };
        var explicitArgs = new List<string>();
        if (!string.IsNullOrWhiteSpace(o.Mappings)) { explicitArgs.Add("--mappings"); explicitArgs.Add(o.Mappings!); }
        if (!string.IsNullOrWhiteSpace(o.MappingsDir)) { explicitArgs.Add("--mappings-dir"); explicitArgs.Add(o.MappingsDir!); }

        var discovered = false;
        List<string> NextMapArgs()
        {
            if (!autoDiscover) return explicitArgs;
            if (discovered) return resolvedArgs;
            discovered = true;
            return discoverArgs;
        }

        var levelDir = Path.Combine(outDir, "level");

        var stages = new List<Stage>();

        // First, deliberately: it is the cheapest stage (seconds - it reads headers and property blocks,
        // converts nothing) and it is the one that says what the level actually contains, so having it
        // land before the long conversion stages means a run that gets interrupted still leaves behind a
        // usable description of the scene. It also needs no mesh output to exist first - the mesh paths it
        // records are predicted from package paths, not discovered on disk.
        if (o.Level)
            stages.Add(new Stage("Level manifest", self,
                [.. common, .. NextMapArgs(), "--types", "level", "--out", levelDir],
                "actor placement + lighting as .level.json, for unreal_import_level.py", levelDir));

        // Early, right behind the level manifest: it is the input the grass pass depends on and it is
        // cheap (no mesh, so no vertex buffers - see Program.ExportLandscapeMaps), so an interrupted run
        // should already have left it behind rather than lose it to the hours of conversion that follow.
        // The timeout floor matches the Landscapes stage: one dispatch covers the entire landscape, and
        // every component's vertices are still walked to fill the pixels, so 120s would cut it short.
        if (o.LandscapeMaps)
            stages.Add(new Stage("Landscape maps", self,
                [.. common, .. NextMapArgs(), "--types", "landscape", "--landscape-maps", "--no-materials",
                 "--export-timeout", Math.Max(o.ExportTimeoutSeconds, 1800).ToString(),
                 "--out", landscapeMapsDir],
                "full-extent heightmap + weightmaps + landscape_info.json, for rebuilding a real Landscape",
                landscapeMapsDir));

        // Landscape geometry. --no-materials is forced: ExportLandscapeChunked would otherwise decode
        // the landscape's full layered material once (on chunk 0), and nothing on the Unreal path
        // consumes it - the importer rebuilds materials from the mesh stage's own sidecars, and an
        // Unreal landscape wants per-layer weightmaps driving a layered material rather than one baked
        // blend. The course's textures still come from the Textures stage.
        //
        // --export-timeout is floored at 1800s rather than following `common`'s general value: one
        // dispatch covers every chunk of one Landscape actor end to end (measured 670.6s for 1024
        // components in 16 chunks of 64 on Practice_park1), not per-chunk like every other stage, so the
        // usual 120s default would kill it partway through - a timeout mid-run only drops the chunks not
        // yet reached, not ones already written (DispatchToWorkerAsync returns whatever it already read
        // before the deadline), but a real course map may have more components than this one and
        // deserves the headroom rather than a partial result by default.
        if (o.Landscapes)
            stages.Add(new Stage("Landscapes", self,
                [.. common, .. NextMapArgs(), "--types", "landscape", "--landscape-chunk", "64",
                 "--no-materials",
                 "--export-timeout", Math.Max(o.ExportTimeoutSeconds, 1800).ToString(),
                 "--out", landscapeDir],
                "chunked mesh only - course textures come from the Textures stage", landscapeDir));

        // Materials are deliberately left ON here (no --no-materials): each material's .json sidecar and
        // the textures it references are exactly what unreal_import_level.py rebuilds Unreal materials
        // from, so this stage's incidental material output is load-bearing, not a side effect.
        if (o.Meshes)
            stages.Add(new Stage("Meshes", self,
                [.. common, .. NextMapArgs(), "--types", "mesh", "--format", "glb", "--out", meshDir],
                "glb + per-material .json sidecars + their textures", meshDir));

        if (o.Textures)
            stages.Add(new Stage("Textures", self,
                [.. common, .. NextMapArgs(), "--types", "texture", "--textures", "png", "--out", texDir],
                "full texture set - the importer's fallback when a material sidecar lists none", texDir));

        // Cheap, and the grass pass cannot run without it: the densities and the mesh each surface
        // scatters live nowhere else, since this game cooks no foliage instances at all.
        if (o.Foliage)
            stages.Add(new Stage("Foliage", self,
                [.. common, .. NextMapArgs(), "--types", "foliage", "--out", foliageDir],
                "FoliageType + LandscapeGrassType parameters as .json - what the grass is made of",
                foliageDir));

        // Last, and not this executable: it consumes what the Meshes and Textures stages wrote, so it has
        // nothing to do until both have run. Blender is the only thing here that can open a .glb, rewire
        // its material nodes and write it back - CUE4Parse writes glTF but does not re-author it.
        if (o.Materialize)
        {
            var blender = ResolveBlender(o.BlenderExe) ?? "blender.exe";
            var script = Path.Combine(ScriptDirectory, "blender_materialize.py");
            var texturedDir = Path.Combine(outDir, "meshes_textured");
            stages.Add(new Stage("Materialize (Blender)", blender,
                // Everything after the bare `--` belongs to the script, not to Blender; that separator is
                // how Blender hands arguments through to --python.
                ["--background", "--factory-startup", "--python", script, "--",
                 "--mesh-root", meshDir, "--tex-root", texDir, "--out", texturedDir],
                "textured .glb copies for use outside Unreal - see the note in blender_materialize.py",
                texturedDir));
        }

        if (o.MaterializeLandscape)
        {
            var blender = ResolveBlender(o.BlenderExe) ?? "blender.exe";
            var script = Path.Combine(ScriptDirectory, "blender_landscape_materialize.py");
            var landscapeTexturedDir = Path.Combine(outDir, "landscape_textured");
            // --level-root rather than --manifest: the manifest's file name is the map's, mirrored under the
            // pak's own folder tree, so it is not known until the Level stage has actually run. The script
            // searches that root and picks per chunk.
            stages.Add(new Stage("Materialize landscape (Blender)", blender,
                ["--background", "--factory-startup", "--python", script, "--",
                 "--landscape-root", landscapeDir, "--tex-root", texDir, "--level-root", levelDir,
                 "--out", landscapeTexturedDir],
                "terrain-textured chunk .glb - the importer prefers these over rebuilding a material",
                landscapeTexturedDir));
        }

        return stages;
    }

    /// <summary>
    /// Where the .py / .ps1 stage scripts live: beside the sources, not in bin/ or publish/, so walk
    /// up from the executable. AppContext.BaseDirectory is the assembly's own folder in every launch
    /// mode used here (the self-contained app/GolfzonExport.exe, or dotnet.exe running the
    /// framework-dependent dll from bin/Release/...). Environment.ProcessPath is wrong for the latter -
    /// it names the dotnet.exe host, not the assembly - which silently sent ScriptDirectory (and this
    /// class's log file) to C:\Users\Administrator\.dotnet instead of Tools/GolfzonExport.
    /// </summary>
    public static string ScriptDirectory => FindScriptDirectory(AppContext.BaseDirectory);

    /// <summary>Scripts sit beside the sources, not in bin/, so walk up from the assembly location.</summary>
    public static string FindScriptDirectory(string start)
    {
        var d = new DirectoryInfo(start);
        while (d != null)
        {
            // Probed by a file that is actually shipped: this used to look for blender_terrain.py, which
            // was removed with the old pipeline, so the walk always fell through to `start` and the
            // Materialize stage would have looked for its script in bin/ instead of beside the sources.
            if (File.Exists(Path.Combine(d.FullName, "blender_materialize.py"))) return d.FullName;
            d = d.Parent;
        }
        return start;
    }

    public static async Task<bool> RunAsync(PipelineOptions o, Action<string> log, CancellationToken ct)
    {
        var stages = Plan(o);
        Directory.CreateDirectory(Path.GetFullPath(o.OutputDirectory));

        log($"output : {Path.GetFullPath(o.OutputDirectory)}");
        log($"paks   : {ResolvePaksDirectory(o.Paks)}");
        log($"stages : {stages.Count}");
        log("");

        var sw = Stopwatch.StartNew();
        var results = new List<(string Name, int Files, bool Warned, double Seconds)>();
        for (var i = 0; i < stages.Count; i++)
        {
            if (ct.IsCancellationRequested) { log("cancelled."); return false; }
            var s = stages[i];
            var stageStart = sw.Elapsed;
            log($"=== [{i + 1}/{stages.Count}] {s.Name} ===" + (s.Note is null ? "" : $"   ({s.Note})"));
            // Log the exact command. Without this a stage that silently exports nothing - the usual
            // symptom of a missing --mappings - looks identical to one that had nothing to export.
            log($"    > {Quote(s.Exe)} {string.Join(' ', s.Args.Select(Quote))}");

            var code = await RunProcessAsync(s.Exe, s.Args, log, ct);

            // Cancelling mid-stage kills this exact process (RunProcessAsync's own ct.Register), so a
            // Cancel click always surfaces here as a nonzero exit code from a process we just killed
            // ourselves - checked before the exit-code branch below so it reads as "cancelled.", not
            // as a genuine stage failure/"aborting." (found 2026-08-06: a user clicking Cancel during
            // a run stuck retrying pathological SimpleWind/PivotPainter meshes saw "stage failed with
            // exit code -1" and no exception anywhere, which looked exactly like an unlogged crash).
            if (ct.IsCancellationRequested) { log("cancelled."); return false; }

            if (code != 0)
            {
                log($"    stage failed with exit code {code}");
                log("aborting.");
                return false;
            }
            // A stage can exit 0 having produced nothing at all - that is exactly how the wrong
            // --game slipped through once - so check the output actually appeared.
            var files = 0;
            var warned = false;
            if (s.OutDir != null)
            {
                files = Directory.Exists(s.OutDir)
                    ? Directory.EnumerateFiles(s.OutDir, "*", SearchOption.AllDirectories).Count()
                    : 0;
                if (files == 0)
                {
                    warned = true;
                    log($"    WARNING: produced no files in {s.OutDir} - check the engine version, " +
                        "AES key and mappings above");
                }
                else
                {
                    log($"    {files:N0} file(s) in {s.OutDir}");
                }
            }
            results.Add((s.Name, files, warned, (sw.Elapsed - stageStart).TotalSeconds));
            log("");
        }

        // A per-stage file count scrolls off screen in a long GUI run long before it finishes, so the
        // final thing on screen was just "done in Xs" with no indication of what that time produced -
        // this recaps every stage's result in one place at the very end.
        log("=== Summary ===");
        foreach (var r in results)
            log($"    {(r.Warned ? "[WARN]" : "[ ok ]")} {r.Name,-24} {r.Files,8:N0} file(s)  ({r.Seconds,6:F1}s)");
        log("");
        var totalFiles = results.Sum(r => r.Files);
        var warnings = results.Count(r => r.Warned);
        log($"total: {totalFiles:N0} file(s) across {stages.Count} stage(s) in {sw.Elapsed.TotalSeconds:F1}s" +
            (warnings > 0 ? $", {warnings} warning(s)" : ""));
        log("");

        log($"done in {sw.Elapsed.TotalSeconds:F1}s");
        log("note: grass and volumetric clouds have no meshes in these paks, so nothing is exported");
        log("      for them - only their textures. See README.");
        return true;
    }

    private static string Quote(string s) => s.Contains(' ') ? $"\"{s}\"" : s;

    private static async Task<int> RunProcessAsync(string exe, string[] args, Action<string> log,
                                                   CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);
        // Tells a re-invoked GolfzonExport.exe child not to open its own GolfzonExport.log: this
        // process already captures and re-logs everything it prints below, and a second writer on the
        // same path crashes with a sharing violation (or, if shared, truncates/duplicates the log).
        // Every stage is this same exe re-invoked, so this always applies.
        psi.Environment["GOLFZONEXPORT_SUPERVISED"] = "1";

        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => { if (e.Data != null) log("    " + e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) log("    " + e.Data); };

        // A stage exe that will not start at all (missing, not an executable, wrong architecture) has to
        // report as a failed stage like any other, not throw out of RunAsync: unhandled, it takes down the
        // whole run with a stack trace instead of the "stage N failed" line the caller is set up to handle,
        // and in the GUI it kills the window. The realistic trigger is a bad Blender path.
        try
        {
            p.Start();
        }
        catch (Exception exc) when (exc is System.ComponentModel.Win32Exception
                                        or InvalidOperationException or PlatformNotSupportedException)
        {
            log($"    cannot start {exe}: {exc.Message}");
            return -1;
        }
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();

        using var reg = ct.Register(() => { try { if (!p.HasExited) p.Kill(true); } catch { } });
        await p.WaitForExitAsync(CancellationToken.None);
        return p.ExitCode;
    }

    /// <summary>
    /// Every .umap mount path in the given paks, for the GUI's level picker.
    ///
    /// Runs as a child process (`--list-umaps`) rather than mounting in-process, for the same reason
    /// the stages do: mounting several hundred archives allocates a provider and a full file index that
    /// would otherwise stay alive in the GUI process for the rest of the session, and every repeat
    /// paks-folder change would pile up another one. A child's memory goes away when it exits.
    ///
    /// Returns an empty list rather than throwing on any failure (bad key, unreadable folder, no paks):
    /// this only populates a dropdown, and the run itself validates its inputs properly later.
    /// </summary>
    public static async Task<List<UmapEntry>> ListUmapsAsync(PipelineOptions o, CancellationToken ct)
    {
        var found = new List<UmapEntry>();
        if (string.IsNullOrWhiteSpace(o.Paks) || (!Directory.Exists(o.Paks) && !File.Exists(o.Paks)))
            return found;

        var self = Environment.ProcessPath ?? "GolfzonExport.exe";
        string[] args = [
            "--paks", ResolvePaksDirectory(o.Paks), "--aes", NormalizeKey(o.AesKey),
            "--game", o.Game, "--list-umaps",
        ];

        try
        {
            await RunProcessAsync(self, args, line =>
            {
                // RunProcessAsync indents everything it relays, so match on the marker rather than
                // anchoring to the start of the line.
                var marker = line.IndexOf("[umap] ", StringComparison.Ordinal);
                if (marker < 0) return;
                var entry = UmapEntry.Parse(line[(marker + "[umap] ".Length)..].Trim());
                if (entry != null) found.Add(entry);
            }, ct);
        }
        catch
        {
            return found;
        }

        found.Sort((a, b) => StringComparer.OrdinalIgnoreCase.Compare(a.Path, b.Path));
        return found;
    }

    public static string? FindMappings()
    {
        // ScreenGolf.usmap is the confirmed-correct mapping for the actual client game - it scores
        // 8/8 probes once --game is GAME_UE5_1 (found 2026-08-06: the earlier 5/8 score was never a
        // mapping problem, it was GAME_UE5_3 misreading the *versioned* Nanite/texture binary readers
        // downstream of the property block). Checking for it by name skips the multi-file sweep in
        // app/usmaps/ entirely for the common case; still falls back to that sweep via MappingsDir if
        // this exact file isn't present, e.g. a checkout set up only for the other Golfzon demo build.
        var pinned = Path.Combine(AppContext.BaseDirectory, "usmaps", "ScreenGolf.usmap");
        if (File.Exists(pinned)) return pinned;

        var scripts = ScriptDirectory;
        var p = Path.Combine(scripts, "Mappings.usmap");
        return File.Exists(p) ? p : null;
    }

    /// <summary>
    /// usmaps/ lives beside the executable itself (app/usmaps), not beside the .py/.ps1 sources like
    /// ScriptDirectory's other lookups: it moved there so the published app/ folder is self-contained
    /// and can be copied/distributed without the 266 MB archive tagging along with the source tree.
    /// A re-invoked child (Pipeline.cs spawns stages as child processes of this same exe) still finds
    /// it correctly, since it also runs from app/.
    /// </summary>
    public static string? FindMappingsDir()
    {
        var d = Path.Combine(AppContext.BaseDirectory, "usmaps");
        return Directory.Exists(d) ? d : null;
    }
}

