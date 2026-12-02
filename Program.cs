using System.Diagnostics;
using System.Runtime;
using System.Text.RegularExpressions;
using System.Threading;
using CUE4Parse_Conversion;
using CUE4Parse_Conversion.Animations;
using CUE4Parse_Conversion.Landscape;
using CUE4Parse_Conversion.Meshes;
using CUE4Parse_Conversion.Sounds;
using CUE4Parse_Conversion.Textures;
using CUE4Parse_Conversion.Textures.BC;
using CUE4Parse.UE4.Assets.Exports.Component;
using CUE4Parse.UE4.Assets.Exports.Component.Landscape;
using CUE4Parse.UE4.Assets.Exports.Engine;
using CUE4Parse.UE4.Assets.Exports.Internationalization;
using CUE4Parse.UE4.Assets.Exports.Material;
using CUE4Parse_Conversion.Materials;
using CUE4Parse.UE4.Assets.Exports.Sound;
using CUE4Parse.UE4.Assets.Exports.Sound.Node;
using Newtonsoft.Json;
using CUE4Parse.Encryption.Aes;
using CUE4Parse.FileProvider;
using CUE4Parse.FileProvider.Objects;
using CUE4Parse.MappingsProvider.Usmap;
using CUE4Parse.UE4.Assets;
using CUE4Parse.UE4.Assets.Exports;
using CUE4Parse.UE4.Assets.Exports.Actor;
using CUE4Parse.UE4.Assets.Exports.Animation;
using CUE4Parse.UE4.Assets.Exports.SkeletalMesh;
using CUE4Parse.UE4.Assets.Exports.StaticMesh;
using CUE4Parse.UE4.Assets.Exports.Texture;
using CUE4Parse.UE4.Objects.Core.Misc;
using CUE4Parse.UE4.Objects.UObject;
using CUE4Parse.UE4.Versions;
using CUE4Parse.UE4.VirtualFileSystem;
using Serilog;

namespace GolfzonExport;

/// <summary>
/// Headless batch mesh exporter for Golfzon Vision 2 NX, built on the same CUE4Parse stack FModel
/// uses. Same shape as <c>Tools/DrgExport</c>, with the one thing that tool cannot do: the Golfzon
/// paks all carry an encrypted index, so keys have to be submitted before the archives will mount.
/// </summary>
public static class Program
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    public static int Main(string[] args)
    {
        // Formatting stays invariant everywhere, which is what InvariantGlobalization used to guarantee
        // implicitly before it had to be turned off (see the csproj: it crashed the UI on any IME
        // switch). Without this, a client running under e.g. ko-KR or de-DE would format the numbers in
        // the .level.json and the log with that locale's separators - and the manifest is read back by
        // unreal_import_level.py, where "1,5" instead of "1.5" is a parse error, not a cosmetic
        // difference. Culture *lookup* still works, which is all WinForms needed.
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        System.Globalization.CultureInfo.DefaultThreadCurrentCulture = invariant;
        System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = invariant;
        Thread.CurrentThread.CurrentCulture = invariant;

        // No arguments means it was launched from Explorer: show the UI. With arguments it behaves
        // exactly as before, but the project is now WinExe so stdout has to be reattached to the
        // parent console for CLI output to appear.
        if (args.Length == 0)
        {
            ApplicationConfiguration.Initialize();

            // Dark title bar, scroll bars, combobox drop-downs and system colours - the parts of the
            // window that are drawn by Windows itself and so cannot be recoloured from managed code.
            // MainForm paints the controls to match; this handles everything around them.
            // Still gated behind the WFO5001 experimental diagnostic in .NET 10, hence the pragma; the
            // worst case if it ever changes behaviour is cosmetic, so it is not worth guarding further.
#pragma warning disable WFO5001
            Application.SetColorMode(SystemColorMode.Dark);
#pragma warning restore WFO5001

            Application.Run(new MainForm());
            return 0;
        }

        AttachConsole(-1);

        // Pipeline.cs re-invokes this same exe as a child process per stage and already captures and
        // re-logs every line the child prints (see RunProcessAsync), so a supervised child must not
        // also open the log file itself: its parent - a standalone --pipeline run or the GUI - holds
        // that file open for the whole run, and a second exclusive writer either crashes on a sharing
        // violation or, if opened non-exclusively, truncates/duplicates what the parent already wrote.
        StreamWriter? logFile = null;
        if (Environment.GetEnvironmentVariable("GOLFZONEXPORT_SUPERVISED") != "1")
        {
            var logPath = Path.Combine(Pipeline.ScriptDirectory, "GolfzonExport.log");
            logFile = new StreamWriter(logPath, append: false) { AutoFlush = true };
            Console.SetOut(new TeeTextWriter(Console.Out, logFile));
            Console.SetError(new TeeTextWriter(Console.Error, logFile));
        }

        Options opts;
        try
        {
            opts = Options.Parse(args);
        }
        catch (ArgumentException e)
        {
            Console.Error.WriteLine($"error: {e.Message}");
            Console.Error.WriteLine();
            Options.PrintUsage();
            return 2;
        }

        if (opts.ShowHelp)
        {
            Options.PrintUsage();
            return 0;
        }

        // CUE4Parse reports real problems (missing LODs, unsupported vertex formats) through Serilog.
        // With no sink configured those warnings vanish and a failed export looks like an empty one.
        if (opts.Verbose)
        {
            // Serilog's console sink writes through Console.Out, which is already redirected to the
            // TeeTextWriter above, so these lines land in the log file too without a second sink.
            Log.Logger = new LoggerConfiguration()
                .MinimumLevel.Debug()
                .WriteTo.Console(outputTemplate: "       [{Level:u3}] {Message:lj}{NewLine}{Exception}")
                .CreateLogger();
        }

        // --pipeline drives the same multi-stage run the UI does, so it can be verified headlessly.
        if (opts.RunPipeline)
        {
            var po = new PipelineOptions
            {
                Paks = opts.PaksDirectory,
                AesKey = opts.PipelineKey ?? "",
                OutputDirectory = opts.OutputDirectory,
                Game = opts.Game.ToString(),
                Mappings = opts.MappingsFile ?? Pipeline.FindMappings(),
                MappingsDir = opts.MappingsDir ?? Pipeline.FindMappingsDir(),
                Excludes = opts.Excludes,
                Resume = opts.Resume,
                ExportTimeoutSeconds = opts.ExportTimeoutMs / 1000,
                Umap = opts.Umap,
                Workers = opts.Workers,
                BlenderExe = opts.Blender,
            };
            if (opts.Steps != null)
            {
                var s = opts.Steps;
                po.Level = s.Contains("level");
                po.Landscapes = s.Contains("landscape");
                // Its own token, not implied by "landscape": one produces chunk meshes to place, the
                // other the images a real Landscape is rebuilt from, and a grass pass wants only the
                // second - "--steps landscapemaps" is minutes where "landscape" is hours.
                po.LandscapeMaps = s.Contains("landscapemaps");
                po.Meshes = s.Contains("mesh");
                po.Textures = s.Contains("texture");
                po.Foliage = s.Contains("foliage");
                // Off unless named, matching PipelineOptions' own defaults and the UI's unticked boxes:
                // both need Blender, and neither should start running because a --steps list left them out.
                po.Materialize = s.Contains("materialize");
                po.MaterializeLandscape = s.Contains("materializelandscape");
            }

            var problems = Pipeline.Validate(po);
            if (problems.Count > 0)
            {
                foreach (var p in problems) Console.Error.WriteLine($"error: {p}");
                return 2;
            }

            var okRun = Pipeline.RunAsync(po, Console.WriteLine, CancellationToken.None)
                .GetAwaiter().GetResult();
            return okRun ? 0 : 1;
        }

        Console.WriteLine($"paks    : {opts.PaksDirectory}");
        Console.WriteLine($"game    : {opts.Game}");
        Console.WriteLine($"format  : {opts.MeshFormat} (textures: {opts.TextureFormat}, lods: {opts.LodFormat})");
        Console.WriteLine($"output  : {opts.OutputDirectory}");
        Console.WriteLine($"filters : {(opts.Filters.Count == 0 ? "<all meshes>" : string.Join(", ", opts.Filters))}");
        if (opts.Excludes.Count > 0)
            Console.WriteLine($"excludes: {string.Join(", ", opts.Excludes)}");
        Console.WriteLine();

        InitializeDetex();

        using var provider = new DefaultFileProvider(
            opts.PaksDirectory, SearchOption.AllDirectories, new VersionContainer(opts.Game));

        provider.Initialize();

        // Every Golfzon package is cooked with PKG_UnversionedProperties, so property tags carry no
        // names or types and a .usmap is mandatory - without one every load throws MappingException.
        if (opts.MappingsFile != null)
        {
            provider.MappingsContainer = new FileUsmapTypeMappingsProvider(opts.MappingsFile);
            Console.WriteLine($"mappings: {opts.MappingsFile}");
        }

        if (opts.DumpSchema != null)
        {
            if (provider.MappingsContainer?.MappingsForGame is not { } tm)
            {
                Console.Error.WriteLine("error: --dump-schema needs --mappings");
                return 2;
            }

            var parser = new UsmapParser(opts.MappingsFile!);
            Console.WriteLine($"usmap version={parser.Version} packageVersion=UE4:{parser.PackageVersion.FileVersionUE4}/UE5:{parser.PackageVersion.FileVersionUE5} " +
                              $"netCL={parser.NetCL} types={tm.Types.Count}");

            if (!tm.Types.TryGetValue(opts.DumpSchema, out var struc))
            {
                Console.Error.WriteLine($"error: type '{opts.DumpSchema}' not in mappings");
                return 2;
            }

            // CUE4Parse resolves unversioned property indices with the derived class's own
            // properties first, then the super's, so walk the same order the serializer will.
            var total = struc.CountProperties(true);
            Console.WriteLine($"{struc.Name} : {struc.SuperType ?? "<none>"}  own={struc.PropertyCount} flattened={total}");
            for (var i = 0; i < total; i++)
            {
                if (!struc.TryGetValue(i, out var info)) { Console.WriteLine($"  [{i,3}] <gap>"); continue; }
                var t = info.MappingType;
                var desc = t.Type + (t.StructType != null ? $"<{t.StructType}>" : "") +
                           (t.InnerType?.StructType != null ? $"<{t.InnerType.StructType}>" : "");
                Console.WriteLine($"  [{i,3}] {info.Name,-40} {desc}");
            }

            return 0;
        }

        // Keys must be submitted between Initialize and Mount: SubmitKeys is what mounts the
        // encrypted-index archives, Mount only picks up whatever is left unencrypted.
        if (opts.Keys.Count > 0)
        {
            var unlocked = provider.SubmitKeys(opts.Keys);
            Console.WriteLine($"submitted {opts.Keys.Count} key(s), unlocked {unlocked} archive(s)");
        }

        var mounted = provider.Mount();
        provider.PostMount();

        Console.WriteLine($"mounted {mounted} further archive(s), {provider.Files.Count} file(s) indexed");

        // Deliberately before the mappings block below: listing levels needs nothing but the mount
        // index (no deserialization, so no .usmap), and the auto-select sweep it would otherwise sit
        // behind costs minutes on a retail install - unacceptable for something the GUI runs just to
        // fill a dropdown the moment a paks folder is picked. Machine-readable
        // "[umap] <path>|<bytes>|<archive>|<human size>" prefix so the GUI can pick these out of the
        // surrounding human-facing preamble (no mount path or pak name can contain '|', so it is
        // unambiguous).
        if (opts.ListUmaps)
        {
            var umaps = provider.Files
                .Where(kv => kv.Key.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
                .Where(kv => opts.Matches(kv.Key))
                .GroupBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .Select(g => g.First().Value)
                .OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var f in umaps)
            {
                // The .umap itself is only the package header; the exports (and so nearly all of a
                // level's real weight) live in the sibling payload files, which is what makes a
                // 500 KB header vs a 900 MB course distinguishable in the picker.
                var size = f.Size;
                foreach (var ext in GameFile.UePackagePayloadExtensions)
                    if (provider.Files.TryGetValue($"{f.PathWithoutExtension}.{ext}", out var payload))
                        size += payload.Size;

                // Exact bytes stay in field 2 for the GUI (which formats them itself and must not
                // round-trip through a lossy "717.2 MB"); the trailing field is purely for whoever is
                // reading this as console/log text, and UmapEntry.Parse ignores anything past field 3.
                var archive = f is VfsEntry vfs ? vfs.Vfs.Name : "loose";
                Console.WriteLine($"[umap] {f.Path}|{size}|{archive}|{UmapEntry.FormatSize(size)}");
            }
            Console.WriteLine();
            Console.WriteLine($"{umaps.Count} level(s) found");
            return 0;
        }

        // Fall back to searching a directory of mappings when no single file was supplied. This runs
        // after Mount because probing needs real packages to deserialize.
        if (opts.MappingsFile == null && opts.MappingsDir != null)
        {
            var chosen = AutoSelectMappings(provider, opts.MappingsDir);
            if (chosen != null)
            {
                opts.MappingsFile = chosen;
                provider.MappingsContainer = new FileUsmapTypeMappingsProvider(chosen);
                if (opts.SaveMappings != null)
                {
                    File.Copy(chosen, opts.SaveMappings, true);
                    Console.WriteLine($"saved a copy to {opts.SaveMappings} for future runs");
                }
            }
            else
            {
                provider.MappingsContainer = null;
            }
        }
        if (provider.RequiredKeys.Count > 0)
        {
            Console.WriteLine($"warning: {provider.RequiredKeys.Count} archive(s) still need a key and were skipped:");
            foreach (var guid in provider.RequiredKeys)
                Console.WriteLine($"         {guid}");
        }

        // A worker is this same exe, re-invoked by the orchestrator below with the mapping already
        // resolved (never --mappings-dir - the sweep only needs to run once). It skips every other mode
        // entirely: its only job is "read a package path from stdin, convert it, print result lines,
        // repeat" until stdin closes.
        if (opts.WorkerMode)
            return RunWorkerLoop(provider, opts);

        // --list-files works off the mount index alone, so it still answers "what is in here?" when
        // no mappings file is available and nothing will parse.
        if (opts.ListFiles)
        {
            var names = provider.Files
                .Where(kv => opts.Matches(kv.Key))
                .OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            long totalSize = 0;
            foreach (var (n, file) in names)
            {
                totalSize += file.Size;
                Console.WriteLine($"{file.Size,12}  {n}");
            }
            Console.WriteLine();
            Console.WriteLine($"{names.Count} file(s) match the filters, {totalSize:N0} bytes");
            return 0;
        }

        // A census reads export class names straight out of the package export map. That table is
        // plain name/index data written before any property block, so it needs no .usmap and no
        // deserialization - which makes it the only trustworthy answer to "what is actually in here?"
        // when a borrowed mapping might be silently failing to deserialize exports.
        if (opts.Census)
        {
            var classTally = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var failTally = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var hits = new List<string>();
            int scanned = 0, unreadable = 0;

            foreach (var path in provider.Files.Keys.Where(IsPackage).Where(opts.Matches)
                         .OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                scanned++;
                try
                {
                    if (!provider.TryGetGameFile(path, out var gameFile)) { unreadable++; continue; }
                    var pkg = provider.LoadPackage(gameFile);
                    if (pkg is not Package legacy) { unreadable++; continue; }

                    foreach (var exp in legacy.ExportMap)
                    {
                        var cls = exp.ClassIndex.Name;
                        classTally[cls] = classTally.GetValueOrDefault(cls) + 1;
                        if (opts.CensusClass != null && cls.Equals(opts.CensusClass, StringComparison.OrdinalIgnoreCase))
                            hits.Add($"{path} :: {exp.ObjectName.Text}");
                    }
                }
                catch (Exception e)
                {
                    unreadable++;
                    var key = e.GetType().Name;
                    failTally[key] = failTally.GetValueOrDefault(key) + 1;
                }
            }

            Console.WriteLine($"scanned {scanned} package(s), {unreadable} unreadable");
            Console.WriteLine();
            Console.WriteLine("export classes by count:");
            foreach (var (cls, n) in classTally.OrderByDescending(kv => kv.Value))
                Console.WriteLine($"  {n,7:N0}  {cls}");

            if (failTally.Count > 0)
            {
                Console.WriteLine();
                Console.WriteLine("header read failures:");
                foreach (var (k, n) in failTally.OrderByDescending(kv => kv.Value))
                    Console.WriteLine($"  {n,7:N0}  {k}");
            }

            if (opts.CensusClass != null)
            {
                Console.WriteLine();
                Console.WriteLine($"{hits.Count} export(s) of class '{opts.CensusClass}':");
                foreach (var h in hits) Console.WriteLine($"  {h}");
            }

            return 0;
        }

        // --umap narrows the run to one level plus everything it references, instead of every package in
        // the paks. Computed before the ordinary filters so --filter/--exclude still compose on top.
        HashSet<string>? umapClosure = null;
        if (opts.Umap != null)
        {
            umapClosure = ResolveUmapClosure(provider, opts.Umap, opts.Verbose);
            if (umapClosure.Count == 0)
            {
                Console.Error.WriteLine($"error: --umap '{opts.Umap}' resolved to nothing - is that a real .umap mount path? (--list-umaps prints them)");
                return 2;
            }
        }

        // --raw is content-agnostic, so it gets the whole index to choose from; the conversion paths
        // only ever make sense for packages.
        var candidates = provider.Files.Keys
            .Where(p => opts.Raw || IsPackage(p))
            .Where(p => umapClosure == null || umapClosure.Contains(p))
            .Where(opts.Matches)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .ToList();

        Console.WriteLine($"{candidates.Count} package(s) match the filters");
        Console.WriteLine();

        var exportOptions = new ExporterOptions
        {
            MeshFormat = opts.MeshFormat,
            TextureFormat = opts.TextureFormat,
            LodFormat = opts.LodFormat,
            ExportMaterials = opts.ExportMaterials,
            ExportMorphTargets = opts.ExportMorphTargets,
            // Defaults to true in CUE4Parse, which silently overrides --textures for every float
            // format - 3,102 of this game's textures land as huge .hdr files instead of the png asked
            // for. Opt in with --hdr instead.
            ExportHdrTexturesAsHdr = opts.HdrAsHdr,
        };

        // --list needs no destination, and OutputDirectory is allowed to be empty in that mode.
        DirectoryInfo? outputDirectory = null;
        if (!opts.ListOnly)
        {
            outputDirectory = new DirectoryInfo(opts.OutputDirectory);
            outputDirectory.Create();
        }

        if (opts.Raw)
        {
            var rawRoot = outputDirectory!;
            var rawCount = 0;
            foreach (var path in candidates)
            {
                if (opts.Limit > 0 && rawCount >= opts.Limit) break;

                // SavePackage only understands .uasset/.umap and their sidecars; anything else in the
                // index (.uproject, .ini, .png, ...) has to go through SaveAsset as a single file.
                var parts = IsPackage(path)
                    ? provider.SavePackage(path)
                    : new Dictionary<string, byte[]> { [path] = provider.SaveAsset(path) };

                foreach (var (name, bytes) in parts)
                {
                    var dest = new FileInfo(Path.Combine(rawRoot.FullName, name.Replace('/', Path.DirectorySeparatorChar)));
                    dest.Directory!.Create();
                    File.WriteAllBytes(dest.FullName, bytes);
                    Console.WriteLine($"[ raw ] {bytes.Length,10:N0}  {name}");
                }
                rawCount++;
            }
            Console.WriteLine();
            Console.WriteLine($"saved {rawCount} package(s) raw to {rawRoot.FullName}");
            return 0;
        }

        var sw = Stopwatch.StartNew();
        int exported = 0, skipped = 0, failed = 0, considered = 0, resumed = 0;

        // A package is appended to this file once it is fully handled, but only when nothing about it
        // failed - a clean export or a legitimate "nothing of the selected types" skip both count as
        // done, while any [fail] line (including a worker timeout) deliberately leaves it out so a
        // later --resume run retries it instead of treating "attempted" the same as "done." The file
        // still always exists (opened unconditionally below) so a run killed midway (crash, --cancel,
        // a power loss on what can be an hours-long run against 218,254+ packages) always has whatever
        // succeeded so far for a later --resume to pick up. --resume decides whether the *existing*
        // file is read and its entries skipped; without it the file is truncated and rebuilt from
        // scratch, matching the pre-existing always-start-fresh behaviour.
        HashSet<string>? alreadyDone = null;
        StreamWriter? progressWriter = null;
        if (outputDirectory != null)
        {
            var progressPath = Path.Combine(outputDirectory.FullName, ".progress");
            if (opts.Resume && File.Exists(progressPath))
            {
                alreadyDone = new HashSet<string>(File.ReadLines(progressPath));
                Console.WriteLine($"resuming: {alreadyDone.Count:N0} package(s) already done in {progressPath}");
            }
            progressWriter = new StreamWriter(progressPath, append: opts.Resume) { AutoFlush = true };
        }

        if (opts.ListOnly)
        {
            // Listing only ever loads and inspects a package - it never converts one - and nothing
            // here has ever been observed to hang, so it stays fully in-process with no worker
            // involved at all; the watchdog is kept as a safety net anyway since it costs nothing idle.
            var stallThreshold = TimeSpan.FromSeconds(20);
            var watchPath = "";
            var lastActivityMs = Environment.TickCount64;
            var watchdog = new System.Threading.Timer(_ =>
            {
                var idleMs = Environment.TickCount64 - Volatile.Read(ref lastActivityMs);
                if (idleMs > stallThreshold.TotalMilliseconds)
                    Console.WriteLine($"[wait] no progress for {idleMs / 1000}s, stuck on: {Volatile.Read(ref watchPath)}");
            }, null, stallThreshold, stallThreshold);

            foreach (var path in candidates)
            {
                if (opts.Limit > 0 && exported >= opts.Limit) break;
                considered++;
                Volatile.Write(ref watchPath, $"{path} (loading)");
                Volatile.Write(ref lastActivityMs, Environment.TickCount64);

                List<UObject> targets;
                try
                {
                    targets = FindExportables(provider, path, opts, opts.Verbose);
                }
                catch (Exception e)
                {
                    failed++;
                    Console.WriteLine($"[fail] {path}");
                    Console.WriteLine($"       load: {Describe(e)}");
                    continue;
                }

                if (targets.Count == 0)
                {
                    skipped++;
                    if (opts.Verbose) Console.WriteLine($"[skip] {path} (nothing of the selected types)");
                    continue;
                }

                foreach (var target in targets)
                {
                    if (opts.Limit > 0 && exported >= opts.Limit) break;
                    exported++;
                    Console.WriteLine($"[list] {target.ExportType,-16} {path}");
                    if (opts.Verbose) DescribeMesh(target);
                }
            }

            watchdog.Dispose();
        }
        else
        {
            // Real export: the actual conversion runs in a separate, persistent worker process (this
            // same exe, re-invoked with --worker-mode) instead of in-process, specifically so a
            // pathological asset can be dealt with by *killing* the process outright - which the OS
            // guarantees reclaims every byte it was holding - instead of merely abandoning an in-process
            // thread that keeps running (and keeps its memory) for the rest of the stage.
            //
            // Found 2026-08-03 on the client's full retail install: SM_carall3.uasset hung *inside*
            // CUE4Parse's StaticMesh->glTF conversion (the package itself loaded fine) for 858s+ against
            // a legitimate worst case of ~83s elsewhere in the same run, and then 6 more assets in one
            // pack (Work02/SF_Buildings) hung the same way in the same run. Abandoning each one in-place
            // (the previous fix) meant every stuck thread's memory stayed allocated for the rest of the
            // stage regardless of how many piled up, and the client reported RSS past 3 GB from exactly
            // that. Killing the whole worker process instead reclaims all of it, every time, at the
            // cost of a respawn (~2s: mounting the same paks again) only when something actually hangs.
            //
            // opts.ExportTimeoutMs == 0 skips the worker process entirely and converts inline - matches
            // "wait forever" from before this design: with no timeout there is nothing to kill for.
            var useWorker = opts.ExportTimeoutMs > 0 && opts.MappingsFile != null;
            var stallThreshold = TimeSpan.FromSeconds(20);

            if (useWorker)
            {
                // A pool of N independent lanes instead of one worker: each lane owns its own worker
                // process end to end (spawn, dispatch, respawn on that lane's own timeouts, final
                // teardown) and never touches another lane's process, so this parallelizes the same way
                // N separate single-worker runs would if candidates were split into N files up front -
                // just without actually splitting anything, since work is handed out from one shared,
                // Interlocked cursor over the same candidate list. The counters and the resume file are
                // the only state every lane touches, so those are the only things guarded here.
                var laneCount = Math.Max(1, Math.Min(
                    opts.Workers > 0 ? opts.Workers : Environment.ProcessorCount,
                    candidates.Count));
                Console.WriteLine(laneCount > 1
                    ? $"converting with {laneCount} worker processes in parallel"
                    : "converting with 1 worker process");

                var nextIndex = -1;
                var progressLock = new object();
                var lanes = new Task[laneCount];

                for (var lane = 0; lane < laneCount; lane++)
                {
                    lanes[lane] = Task.Run(() =>
                    {
                        var worker = SpawnWorker(BuildWorkerArgs(args, opts.MappingsFile!));
                        try
                        {
                            while (true)
                            {
                                if (opts.Limit > 0 && Volatile.Read(ref exported) >= opts.Limit) break;
                                var i = Interlocked.Increment(ref nextIndex);
                                if (i >= candidates.Count) break;
                                var path = candidates[i];
                                Interlocked.Increment(ref considered);

                                if (alreadyDone != null && alreadyDone.Contains(path))
                                {
                                    Interlocked.Increment(ref resumed);
                                    lock (progressLock) progressWriter?.WriteLine(path);
                                    continue;
                                }

                                {
                                    // Package size is a cheap, already-known proxy for conversion cost - not a
                                    // real prediction (a small package can still be a genuine hang), but it means
                                    // a small hung asset still dies close to the floor while a legitimately huge
                                    // one (SM_BlackAlder_Field_03: 47.9 MB across .uasset/.uexp/.ubulk, measured
                                    // 281.7s) gets proportionally more room instead of a flat timeout that is
                                    // either too short for big content or too long for small hangs. 0 stays 0 -
                                    // that is the explicit "wait forever, no worker" opt-out and must not scale.
                                    var timeoutMs = opts.ExportTimeoutMs > 0
                                        ? ComputePackageTimeoutMs(provider, path, opts.ExportTimeoutMs)
                                        : 0;
                                    var (lines, timedOut, crashed) = DispatchToWorkerAsync(worker, path, timeoutMs, stallThreshold)
                                        .GetAwaiter().GetResult();

                                    var sawResult = false;
                                    var hadFailure = false;
                                    foreach (var line in lines)
                                    {
                                        Console.WriteLine(line);
                                        if (line.StartsWith("[ ok ]", StringComparison.Ordinal)) { Interlocked.Increment(ref exported); sawResult = true; }
                                        else if (line.StartsWith("[fail]", StringComparison.Ordinal)) { Interlocked.Increment(ref failed); sawResult = true; hadFailure = true; }
                                    }

                                    if (timedOut || crashed)
                                    {
                                        Interlocked.Increment(ref failed);
                                        hadFailure = true;
                                        var why = timedOut
                                            ? $"still converting after {timeoutMs / 1000}s"
                                            : "worker process exited unexpectedly";
                                        Console.WriteLine($"[fail] {path} ({why}, worker process killed and replaced - its " +
                                                          "memory is fully reclaimed, not merely abandoned - raise or disable " +
                                                          "with --export-timeout <seconds>, 0 to convert inline)");
                                        try { if (!worker.Process.HasExited) worker.Process.Kill(entireProcessTree: true); } catch { }
                                        worker.Dispose();
                                        worker = SpawnWorker(BuildWorkerArgs(args, opts.MappingsFile!));
                                    }
                                    else if (!sawResult)
                                    {
                                        Interlocked.Increment(ref skipped);
                                    }

                                    // Recorded only when nothing about this package failed - a package
                                    // with any [fail] line (including a timeout) is deliberately left
                                    // out of .progress so the next --resume run retries it instead of
                                    // treating "attempted" the same as "done." A fully successful export
                                    // or a legitimate "nothing of the selected types" skip both count as
                                    // done, since re-scanning either wastes time for no benefit. Locked
                                    // because every lane shares this one file.
                                    if (!hadFailure)
                                        lock (progressLock) progressWriter?.WriteLine(path);
                                }
                            }
                        }
                        finally
                        {
                            worker.Stdin.Close();
                            if (!worker.Process.WaitForExit(5000))
                                try { worker.Process.Kill(entireProcessTree: true); } catch { }
                            worker.Dispose();
                        }
                    });
                }

                Task.WaitAll(lanes);
            }
            else
            {
                foreach (var path in candidates)
                {
                    if (opts.Limit > 0 && exported >= opts.Limit) break;
                    considered++;

                    if (alreadyDone != null && alreadyDone.Contains(path))
                    {
                        resumed++;
                        continue;
                    }

                    var hadFailure = false;
                    var hadTargets = ProcessOnePackage(provider, path, opts, exportOptions!, outputDirectory!, line =>
                    {
                        Console.WriteLine(line);
                        if (line.StartsWith("[ ok ]", StringComparison.Ordinal)) exported++;
                        else if (line.StartsWith("[fail]", StringComparison.Ordinal)) { failed++; hadFailure = true; }
                    });
                    if (!hadTargets) skipped++;

                    // See the worker-pool lane loop above for why this is conditional: a package with
                    // any failure is left out of .progress so --resume retries it instead of treating
                    // "attempted" as "done."
                    if (!hadFailure) progressWriter?.WriteLine(path);
                }
            }
        }

        progressWriter?.Dispose();
        sw.Stop();
        Console.WriteLine();
        Console.WriteLine($"considered {considered}, {(opts.ListOnly ? "listed" : "exported")} {exported}, " +
                          $"skipped {skipped}, failed {failed}" +
                          (resumed > 0 ? $", resumed {resumed} from a previous run" : "") +
                          $" in {sw.Elapsed.TotalSeconds:F1}s");
        if (outputDirectory != null && exported > 0)
            Console.WriteLine($"output: {outputDirectory.FullName}");

        return failed > 0 && exported == 0 ? 1 : 0;
    }

    /// <summary>
    /// Every package the given level references, transitively, plus the level itself.
    ///
    /// A prefix filter on the level's own folder is NOT a substitute for this and was rejected as the
    /// mechanism: on the one course inspected in detail (ScreenGolf's Practice_park1) the landscape's
    /// own material pulls its layer textures out of <c>Content/MAEOakForest/...</c> and
    /// <c>Content/RuralAustralia/...</c> - entirely different trees from the .umap - so a folder filter
    /// would silently drop most of what makes the course look like anything.
    ///
    /// Walks the package header's import table only. For a legacy <see cref="Package"/> the imports
    /// whose ClassName is "Package" name the referenced packages directly, and reading them costs just
    /// the header (name/import/export tables) - exports stay lazy, so no property deserialization
    /// happens here. That keeps the walk affordable even when the closure runs to thousands of packages.
    ///
    /// Known limit, worth stating rather than papering over: this sees only *hard* references - the ones
    /// compiled into the import table. Anything resolved at runtime through a soft path
    /// (FSoftObjectPath, asset-registry lookups, level streaming by name) is invisible here and will be
    /// missing from the closure. So treat the result as "the level and its compiled-in dependencies",
    /// not a guaranteed-complete view of everything the game would eventually load for that course.
    /// </summary>
    /// <summary>
    /// Makes the software BC decoder available, or says why it is not.
    ///
    /// Detex ships as an embedded resource inside CUE4Parse-Conversion and has to be written to disk and
    /// handed to DetexHelper before anything can decode the BC formats it covers. Nothing did that here,
    /// so every texture needing it threw "Detex decompression failed: not initialized" - on
    /// Aberdeen_in_02 that was 29 textures and, because a mesh export decodes its materials' textures, 7
    /// meshes with it: the entire MarketPlace oak and birch tree set. FModel does the same thing at
    /// startup (ApplicationViewModel.InitDetex); this is the CLI's equivalent.
    /// </summary>
    private static void InitializeDetex()
    {
        try
        {
            var target = Path.Combine(AppContext.BaseDirectory, DetexHelper.DLL_NAME);
            if (!File.Exists(target))
            {
                // Staged under a unique name and moved into place, because --workers starts several
                // copies of this exe at once: LoadDll does a plain File.Create on the path, so writing
                // straight to the shared target would have workers either fighting over the handle or,
                // worse, one loading the half-written file another is still copying.
                var staging = Path.Combine(AppContext.BaseDirectory,
                                           $"{DetexHelper.DLL_NAME}.{Environment.ProcessId}.tmp");
                try
                {
                    if (DetexHelper.LoadDll(staging))
                    {
                        try { File.Move(staging, target); }
                        catch (IOException) { /* another worker won the race; its copy is as good */ }
                    }
                }
                finally
                {
                    if (File.Exists(staging)) { try { File.Delete(staging); } catch { } }
                }
            }

            if (File.Exists(target))
                DetexHelper.Initialize(target);
            else
                Console.WriteLine("note: Detex.dll unavailable - textures in the BC formats it decodes " +
                                  "will fail, and so will meshes that reference them");
        }
        catch (Exception e)
        {
            // Never fatal: most textures do not need Detex, and losing some is better than losing the run.
            Console.WriteLine($"note: could not initialize Detex ({e.GetType().Name}: {e.Message}) - " +
                              "some textures may fail to decode");
        }
    }

    private static HashSet<string> ResolveUmapClosure(IFileProvider provider, string umap, bool verbose)
    {
        var closure = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!provider.TryGetGameFile(umap, out var seed))
        {
            Console.Error.WriteLine($"error: --umap '{umap}' is not in the mount index");
            return closure;
        }

        var queue = new Queue<string>();
        closure.Add(seed.Path);
        queue.Enqueue(seed.Path);

        var sw = Stopwatch.StartNew();
        int visited = 0, unreadable = 0;
        while (queue.Count > 0)
        {
            var path = queue.Dequeue();
            visited++;

            IPackage? package;
            // Non-throwing on purpose: one dependency that fails to parse must not abort the whole
            // closure - it just means that subtree goes unexplored, which is still far better than
            // falling back to "extract everything".
            try
            {
                if (!provider.TryLoadPackage(path, out package) || package == null) { unreadable++; continue; }
            }
            catch { unreadable++; continue; }

            if (package is not Package legacy) continue;

            foreach (var import in legacy.ImportMap)
            {
                if (!import.ClassName.Text.Equals("Package", StringComparison.Ordinal)) continue;
                var referenced = import.ObjectName.Text;
                if (string.IsNullOrEmpty(referenced)) continue;
                if (!provider.TryGetGameFile(referenced, out var depFile)) continue;
                if (closure.Add(depFile.Path)) queue.Enqueue(depFile.Path);
            }
        }

        sw.Stop();
        Console.WriteLine($"umap    : {seed.Path}");
        Console.WriteLine($"closure : {closure.Count:N0} package(s) referenced transitively " +
                          $"({visited:N0} visited, {unreadable:N0} unreadable) in {sw.Elapsed.TotalSeconds:F1}s");
        Console.WriteLine("          hard references only - soft/runtime-resolved assets are not visible here");
        if (verbose)
            foreach (var p in closure.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                Console.WriteLine($"          {p}");
        Console.WriteLine();
        return closure;
    }

    /// <summary>
    /// A worker process's whole job: read one package path per line from stdin, convert it, print
    /// result lines to stdout exactly as the orchestrator would have printed them itself, then a
    /// sentinel line so the orchestrator knows this package is finished. Exits when stdin closes.
    /// The provider is already mounted with the mapping already resolved by the orchestrator (always
    /// passed as --mappings, never --mappings-dir - the sweep only ever needs to run once).
    /// </summary>
    private static int RunWorkerLoop(DefaultFileProvider provider, Options opts)
    {
        var exportOptions = new ExporterOptions
        {
            MeshFormat = opts.MeshFormat,
            TextureFormat = opts.TextureFormat,
            LodFormat = opts.LodFormat,
            ExportMaterials = opts.ExportMaterials,
            ExportMorphTargets = opts.ExportMorphTargets,
            ExportHdrTexturesAsHdr = opts.HdrAsHdr,
        };
        var outputDirectory = new DirectoryInfo(opts.OutputDirectory);
        outputDirectory.Create();

        // Everything Main already printed before calling here (the paks:/game:/.../mappings:/
        // submitted/mounted lines) is still sitting in the stdout pipe unread, since nothing drains it
        // until the orchestrator's first dispatch starts reading - found 2026-08-03 by testing: without
        // this sentinel, that whole preamble gets vacuumed up as part of the *first* dispatched
        // package's response and misattributed to it in the relayed log (harmless for counting, since
        // none of those lines start with "[ ok ]"/"[fail]", but confusing and fragile - anything else
        // printed during startup, e.g. Serilog output under --verbose, would land the same way). The
        // orchestrator's SpawnWorker reads and discards everything up to this line before dispatching
        // anything, so only genuine per-package output ever reaches a dispatch's response.
        Console.WriteLine("##READY##");

        var lastCollectMs = Environment.TickCount64;
        string? path;
        while ((path = Console.In.ReadLine()) != null)
        {
            // Same time-throttled, non-blocking, non-compacting collect as before - this worker is now
            // the process actually decoding textures and mesh buffers, so it is the one whose LOH needs
            // encouraging back toward the OS, not the orchestrator (which barely allocates at all).
            if (Environment.TickCount64 - lastCollectMs > 60_000)
            {
                lastCollectMs = Environment.TickCount64;
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }

            ProcessOnePackage(provider, path, opts, exportOptions, outputDirectory, Console.WriteLine);
            Console.WriteLine("##DONE##");
        }
        return 0;
    }

    /// <summary>
    /// Converts every matching export in one package, reporting each line through <paramref
    /// name="report"/> instead of writing to Console directly - the worker's report is Console.WriteLine
    /// itself (so the line becomes an IPC line the orchestrator reads back), while the --export-timeout 0
    /// inline fallback in Main both prints AND tallies its own counters from the same lines. Returns
    /// whether the package had any matching export at all, since a worker response with zero "[ ok ]"/
    /// "[fail]" lines is exactly how the orchestrator infers "nothing of the selected types" without
    /// needing a distinct wire message for it.
    /// </summary>
    private static bool ProcessOnePackage(IFileProvider provider, string path, Options opts,
        ExporterOptions exportOptions, DirectoryInfo outputDirectory, Action<string> report)
    {
        // Handled ahead of FindExportables and separately from it: a level manifest describes the
        // package as a whole (what is placed where), not one convertible export inside it, so it does
        // not fit the "find matching exports, convert each" shape everything else uses. It still runs
        // through this method rather than its own loop so it inherits the worker process, the per-package
        // timeout and the .progress/--resume bookkeeping for free.
        var wroteLevel = false;
        if (opts.IncludeLevel && path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                if (provider.TryLoadPackage(path, out var levelPackage) && levelPackage != null &&
                    LevelManifest.TryWrite(levelPackage, path, MeshExtension(opts.MeshFormat),
                                           outputDirectory, out var levelPath, report))
                {
                    wroteLevel = true;
                    report($"[ ok ] Level            {Relative(outputDirectory, levelPath)}");
                    // The manifest names these materials but cannot carry their textures, so they are
                    // written here as ordinary sidecars - the same files the importer already looks for.
                    if (levelPackage is Package legacyLevel)
                        ExportLevelOnlyMaterials(legacyLevel, exportOptions, outputDirectory, report);
                }
            }
            catch (Exception e)
            {
                report($"[fail] {path} (Level)");
                report($"       level: {Describe(e)}");
                wroteLevel = true; // reported, so this package is not a silent skip
            }
        }

        List<UObject> targets;
        try
        {
            targets = FindExportables(provider, path, opts, opts.Verbose);
        }
        catch (Exception e)
        {
            report($"[fail] {path}");
            report($"       load: {Describe(e)}");
            return true;
        }

        if (targets.Count == 0)
        {
            if (wroteLevel) return true;
            if (opts.Verbose) report($"[skip] {path} (nothing of the selected types)");
            return false;
        }

        foreach (var target in targets)
        {
            // A Landscape actor can produce several output files from one target (one per component
            // batch, see ExportLandscapeChunked), so it reports its own lines instead of fitting the
            // single wrote/savedPath shape every other exporter below uses.
            if (target is ALandscapeProxy landscape)
            {
                if (opts.LandscapeMapsOnly)
                    ExportLandscapeMaps(landscape, path, exportOptions, outputDirectory, report);
                else
                    ExportLandscapeChunked(landscape, path, exportOptions, outputDirectory, opts.LandscapeChunkSize, report);
                continue;
            }

            try
            {
                bool wrote;
                string savedPath;
                if (opts.IncludeFoliage && IsFoliageDefinition(target.ExportType))
                {
                    // Straight to JSON: there is no geometry on a foliage type, only the parameters that
                    // say which mesh to scatter and how thickly, and those are exactly what a rebuild
                    // needs. CUE4Parse's own UObject serializer is used so nothing has to be picked out
                    // by hand and quietly dropped when this game names a property differently.
                    var json = System.Text.Encoding.UTF8.GetBytes(
                        Newtonsoft.Json.JsonConvert.SerializeObject(target, Newtonsoft.Json.Formatting.Indented));
                    savedPath = WriteExportFile(target, outputDirectory, "json", json);
                    wrote = true;
                }
                else if (target is UTexture texture)
                    wrote = TryWriteTexture(texture, exportOptions, outputDirectory, out savedPath);
                else
                    wrote = new Exporter(target, exportOptions).TryWriteToDir(outputDirectory, out _, out savedPath);

                report(wrote
                    ? $"[ ok ] {target.ExportType,-16} {Relative(outputDirectory, savedPath)}"
                    : $"[fail] {path} ({target.ExportType}: exporter wrote nothing)");
            }
            catch (Exception e)
            {
                report($"[fail] {path} ({target.ExportType})");
                report($"       export: {Describe(e)}");
            }
        }
        return true;
    }

    /// <summary>
    /// Exports a Landscape actor as several smaller meshes instead of one giant merged one.
    /// <see cref="LandscapeExporter"/> merges every component it is handed into a single mesh - fine
    /// for a handful of components, but ScreenGolf's real course (Practice_park1, found 2026-08-06)
    /// has 1024 of them, and merging all of them at once builds a roughly 65-million-vertex mesh that
    /// ran for 16 minutes before throwing OutOfMemoryException on a 16 GB machine. Calling it once per
    /// batch of <paramref name="chunkSize"/> components instead caps peak memory to roughly that
    /// fraction of a full merge, in exchange for N separate meshes instead of one welded one - the same
    /// tradeoff blender_terrain.py already documents for FluxCoastlineMap's mixed-resolution tiles.
    /// </summary>
    private static void ExportLandscapeChunked(ALandscapeProxy landscape, string path, ExporterOptions exportOptions,
        DirectoryInfo outputDirectory, int chunkSize, Action<string> report)
    {
        var refs = landscape.LandscapeComponents;
        if (refs.Length == 0)
        {
            report($"[fail] {path} (Landscape: no components)");
            return;
        }

        // Resolved once up front rather than per chunk: this is cheap object-header work (unlike the
        // vertex-buffer allocation chunking exists to bound), and TryConvert would otherwise redo it
        // from scratch inside every chunk's call.
        var components = new ULandscapeComponent[refs.Length];
        for (var i = 0; i < refs.Length; i++)
            components[i] = refs[i].Load<ULandscapeComponent>()!;

        // Mirrors ExporterBase's own constructor (PackagePath/ExportName) so the un-chunked and
        // chunked naming stay consistent - same package-relative path, just with a chunk suffix. Shared
        // with the level manifest, which records this prefix so an importer can find these files.
        var baseName = LevelManifest.ChunkPathPrefix(landscape);
        var chunkCount = (components.Length + chunkSize - 1) / chunkSize;

        // Forced off on every chunk but the first: measured 2026-08-06 on Practice_park1 (found via
        // per-call timing that isolated it - heightmap/weightmap decode was sub-millisecond, so the
        // ~5 minutes every single chunk took, chunk size 1 or 32 alike, could only be Gltf's material
        // export re-decoding the landscape's own surface material and *all* of its layer textures from
        // scratch on every call. That material is identical across every chunk of the same Landscape,
        // so baking it into all 1024 chunk files is pure duplication - confirmed by disabling it:
        // ~1s/chunk instead of ~5min/chunk, a ~300x difference for zero loss on the *mesh* output
        // (those textures are already exported once, correctly, by the ordinary --types texture pass).
        //
        // Chunk 0 still pays that cost once, unless the caller opted materials off entirely with
        // --no-materials: blender_landscape_materialize.py needs the real material json + layer
        // textures somewhere on disk to blend onto the chunk meshes, and they only need writing once
        // per landscape, not once per chunk - the sidecar files land at the material's own package
        // path (see MaterialExporter2), not under this landscape's output folder, so every later chunk
        // would just rewrite the exact same files for nothing.
        var chunkOptions = exportOptions;
        chunkOptions.ExportMaterials = false;

        for (var c = 0; c < chunkCount; c++)
        {
            var batch = components.Skip(c * chunkSize).Take(chunkSize).ToArray();
            var chunkName = $"{baseName}_chunk{c:D3}of{chunkCount - 1:D3}";
            try
            {
                var wrote = new LandscapeExporter(landscape, batch, c == 0 ? exportOptions : chunkOptions, nameOverride: chunkName)
                    .TryWriteToDir(outputDirectory, out _, out var savedPath);
                report(wrote
                    ? $"[ ok ] Landscape        {Relative(outputDirectory, savedPath)}  ({batch.Length} component(s), chunk {c + 1}/{chunkCount})"
                    : $"[fail] {path} (Landscape chunk {c + 1}/{chunkCount}: exporter wrote nothing)");
            }
            catch (Exception e)
            {
                report($"[fail] {path} (Landscape chunk {c + 1}/{chunkCount})");
                report($"       export: {Describe(e)}");
            }
        }
    }

    /// <summary>
    /// Exports the Landscape's heightmap and weightmaps once, at full course extent, and no mesh.
    ///
    /// This is the input a *real* Unreal Landscape is rebuilt from, and rebuilding one is the only way
    /// to get landscape grass: the grass system generates from a Landscape's painted weightmaps, so a
    /// course whose ground is imported chunk meshes cannot grow a single blade no matter how the grass
    /// types are configured. <see cref="ExportLandscapeChunked"/> cannot supply it - each chunk's
    /// heightmap.png covers only that chunk's components and records nothing about where its rectangle
    /// sat, so the chunks are unstitchable after the fact.
    ///
    /// Un-chunked is safe here precisely because the mesh is skipped: the OutOfMemoryException that
    /// forced chunking came from merging ~65M vertices, and MeshConverter.TryConvert allocates those
    /// buffers only under ELandscapeExportFlags.Mesh. Without it the peak is the images themselves -
    /// tens of MB for a 4336x4336 course.
    ///
    /// A landscape_info.json sidecar goes beside them, because the PNGs alone are not enough to rebuild
    /// the landscape faithfully: the importer needs the resolution, the section layout and the draw
    /// scale, none of which a PNG records. It also measures the heightmap it just wrote - a wrong
    /// heightmap imports without complaint and simply puts the course at the wrong height, so the
    /// distribution of pixel values and the elevation span they imply are reported rather than trusted.
    /// </summary>
    private static void ExportLandscapeMaps(ALandscapeProxy landscape, string path, ExporterOptions exportOptions,
        DirectoryInfo outputDirectory, Action<string> report)
    {
        var refs = landscape.LandscapeComponents;
        if (refs.Length == 0)
        {
            report($"[fail] {path} (Landscape: no components)");
            return;
        }

        var components = new List<ULandscapeComponent>(refs.Length);
        foreach (var componentRef in refs)
        {
            var component = componentRef.Load<ULandscapeComponent>();
            if (component != null) components.Add(component);
        }
        if (components.Count == 0)
        {
            report($"[fail] {path} (Landscape: no component resolved)");
            return;
        }

        // Materials off unconditionally: the layer textures this landscape's material references are
        // already exported, once and correctly, by the texture stage - and decoding them here measured
        // ~5 minutes for nothing (see ExportLandscapeChunked). Nothing in the maps output uses them.
        var mapOptions = exportOptions;
        mapOptions.ExportMaterials = false;

        string mapsDir;
        try
        {
            var exporter = new LandscapeExporter(landscape, components.ToArray(), mapOptions,
                ELandscapeExportFlags.Heightmap | ELandscapeExportFlags.Weightmap);
            if (!exporter.TryWriteToDir(outputDirectory, out _, out var savedPath))
            {
                report($"[fail] {path} (Landscape maps: exporter wrote nothing)");
                return;
            }
            mapsDir = Path.GetDirectoryName(savedPath) ?? outputDirectory.FullName;
        }
        catch (Exception e)
        {
            report($"[fail] {path} (Landscape maps)");
            report($"       export: {Describe(e)}");
            return;
        }

        var heightmap = Path.Combine(mapsDir, "heightmap.png");
        // Everything this landscape's own export writes lands in one folder, so a directory listing is
        // the weightmap list - minus anything named heightmap*, which covers both the heightmap itself
        // and the preview written beside it. The prefix match matters: the preview is written AFTER this
        // listing, so on the next run into the same folder a stale one is sitting there waiting to be
        // mistaken for a layer, and a bogus layer name reaches the material as a layer nothing paints.
        var weightmaps = Directory.Exists(mapsDir)
            ? Directory.GetFiles(mapsDir, "*.png")
                .Select(Path.GetFileName)
                .Where(n => n != null && !n.StartsWith("heightmap", StringComparison.OrdinalIgnoreCase))
                .Select(n => n!)
                .OrderBy(n => n, StringComparer.OrdinalIgnoreCase)
                .ToList()
            : [];

        var info = LandscapeInfo(landscape, components, heightmap, weightmaps, report);
        try
        {
            var infoPath = Path.Combine(mapsDir, "landscape_info.json");
            File.WriteAllText(infoPath, JsonConvert.SerializeObject(info, Formatting.Indented));
            report($"[ ok ] Landscape maps   {Relative(outputDirectory, infoPath)}");
        }
        catch (Exception e)
        {
            report($"       info: {Describe(e)}");
        }
    }

    /// <summary>
    /// One line per landscape-component row, showing how much of each component is pinned at the ends of
    /// the height range: <c>.</c> none, <c>1</c>-<c>9</c> that many tenths, <c>#</c> all of it. A flat
    /// component (every pixel identical) is marked <c>=</c>, which no real terrain produces.
    ///
    /// The grid is deliberately aligned to the landscape's own components, because that is what tells the
    /// two causes apart. Terrain clamped by a small Z scale makes shapes that ignore component borders -
    /// a shoreline, a plateau along one edge. A texel-addressing fault cannot: it repeats identically per
    /// component, or takes out whole components at once.
    /// </summary>
    private static List<string> ClippedMap(long[,]? clipped, long[,]? total, int[,]? min, int[,]? max)
    {
        var lines = new List<string>();
        if (clipped == null || total == null || min == null || max == null) return lines;
        var rows = clipped.GetLength(0);
        var cols = clipped.GetLength(1);
        lines.Add($"clipped per component ({cols}x{rows}, '.' none  1-9 tenths  '#' all  '=' flat):");
        for (var y = 0; y < rows; y++)
        {
            var line = new System.Text.StringBuilder("  ");
            for (var x = 0; x < cols; x++)
            {
                var count = total[y, x];
                if (count == 0) { line.Append(' '); continue; }
                if (min[y, x] == max[y, x]) { line.Append('='); continue; }
                var share = (double)clipped[y, x] / count;
                line.Append(share <= 0 ? '.' : share >= 1 ? '#' : (char)('0' + Math.Min(9, (int)(share * 10) + 1)));
            }
            lines.Add(line.ToString());
        }
        return lines;
    }

    /// <summary>The same per-component clipping shares as <see cref="ClippedMap"/>, as integer percents
    /// for the sidecar - the log's map is for reading, this is for querying.</summary>
    private static int[][]? ClippedGrid(long[,]? clipped, long[,]? total)
    {
        if (clipped == null || total == null) return null;
        var rows = clipped.GetLength(0);
        var cols = clipped.GetLength(1);
        var grid = new int[rows][];
        for (var y = 0; y < rows; y++)
        {
            grid[y] = new int[cols];
            for (var x = 0; x < cols; x++)
                grid[y][x] = total[y, x] == 0 ? -1 : (int)Math.Round(clipped[y, x] * 100.0 / total[y, x]);
        }
        return grid;
    }

    /// <summary>
    /// Writes a small 8-bit copy of the heightmap so the terrain can simply be looked at, which no
    /// summary statistic substitutes for. Values between the given bounds are stretched across the full
    /// grey range; anything at the encoding's limits is left pure black or white, so clipped areas stay
    /// visible as shapes rather than blending into the low and high ends of the terrain.
    /// </summary>
    private static void WritePreview(string path, ushort[,] samples, int low, int high)
    {
        var rows = samples.GetLength(0);
        var cols = samples.GetLength(1);
        var span = Math.Max(1, high - low);
        using var image = new SixLabors.ImageSharp.Image<SixLabors.ImageSharp.PixelFormats.L8>(cols, rows);
        for (var y = 0; y < rows; y++)
            for (var x = 0; x < cols; x++)
            {
                var value = samples[y, x];
                byte grey;
                if (value == 0) grey = 0;
                else if (value == 65535) grey = 255;
                else grey = (byte)Math.Clamp((value - low) * 253.0 / span + 1, 1, 254);
                image[x, y] = new SixLabors.ImageSharp.PixelFormats.L8(grey);
            }
        // A stream rather than the path overload: that one is an extension method on the ImageSharp
        // namespace, which this file deliberately does not import (Image would collide).
        using var output = File.Create(path);
        image.Save(output, new SixLabors.ImageSharp.Formats.Png.PngEncoder());
    }

    /// <summary>
    /// The facts a rebuilt Landscape needs that the PNGs do not carry, gathered for
    /// <c>landscape_info.json</c>, plus a measurement of what actually landed in the heightmap.
    ///
    /// The measurement is not decoration. A heightmap that is wrong is not obviously wrong - it imports
    /// fine and produces plausible-looking terrain at the wrong height - so the numbers that would expose
    /// it (the real distribution of pixel values, and the elevation span they imply in metres) are
    /// reported rather than assumed. Deliberately NOT measured from ULandscapeComponent.CachedLocalBox,
    /// which an earlier version of this used: in cooked data those boxes span the encoding's entire
    /// theoretical range (exactly -256..256 local units, i.e. pixel 0..65535), so they describe the
    /// format rather than the course and any conclusion drawn from them is vacuous.
    /// </summary>
    private static object LandscapeInfo(ALandscapeProxy landscape, List<ULandscapeComponent> components,
        string heightmapPath, List<string> weightmaps, Action<string> report)
    {
        int minX = int.MaxValue, minY = int.MaxValue, maxX = int.MinValue, maxY = int.MinValue;
        double componentZMin = double.MaxValue, componentZMax = double.MinValue;
        foreach (var component in components)
        {
            component.GetComponentExtent(ref minX, ref minY, ref maxX, ref maxY);
            // Only to confirm the components are coplanar in Z, which they are on a single-Landscape
            // course: heights live in the heightmap, not in per-component offsets. A nonzero spread here
            // would mean the pieces sit at different altitudes and one flat heightmap cannot express it.
            var relative = component.GetRelativeLocation();
            componentZMin = Math.Min(componentZMin, relative.Z);
            componentZMax = Math.Max(componentZMax, relative.Z);
        }
        var width = minX == int.MaxValue ? 0 : maxX - minX + 1;
        var height = minY == int.MaxValue ? 0 : maxY - minY + 1;

        var root = landscape.GetOrDefault<FPackageIndex?>("RootComponent")?.Load<USceneComponent>();
        var transform = root?.GetAbsoluteTransform();
        var scale = transform?.Scale3D;
        var scaleZ = scale?.Z ?? 100.0;

        // Read back what was written, and keep a full 65536-bin histogram rather than just min/max: the
        // extremes alone cannot distinguish a course that genuinely spans the range from one with a
        // handful of spikes, and that is the exact difference between a good export and a broken one.
        //
        // Alongside it, two things that answer the question min/max cannot: WHERE the extreme pixels are.
        // Values pinned at 0 or 65535 have two completely different causes - a course genuinely sculpted
        // against the limits of its Z range (real geography: a sea plane, a clamped surrounding plateau),
        // or a decode that is reading the wrong texels. A grid aligned to the landscape's own components
        // separates them, because a decode fault repeats per component while geography does not, and a
        // downsampled preview lets the terrain simply be looked at.
        var quads = Math.Max(landscape.ComponentSizeQuads, 1);
        int pixelWidth = 0, pixelHeight = 0;
        string? heightmapError = null;
        var histogram = new long[65536];
        long pixels = 0;
        long[,]? cellClipped = null, cellTotal = null;
        int[,]? cellMin = null, cellMax = null;
        ushort[,]? preview = null;
        var previewStep = 1;
        try
        {
            using var image = SixLabors.ImageSharp.Image.Load<SixLabors.ImageSharp.PixelFormats.L16>(heightmapPath);
            pixelWidth = image.Width;
            pixelHeight = image.Height;
            pixels = (long)pixelWidth * pixelHeight;

            // Quads, not vertices: a 17-component landscape is 17*255 quads plus one closing vertex, so
            // dividing the vertex count would invent an 18th cell one pixel wide and report it as
            // entirely flat - noise that reads exactly like a real fault.
            var cellsX = Math.Max(1, (pixelWidth - 1 + quads - 1) / quads);
            var cellsY = Math.Max(1, (pixelHeight - 1 + quads - 1) / quads);
            cellClipped = new long[cellsY, cellsX];
            cellTotal = new long[cellsY, cellsX];
            cellMin = new int[cellsY, cellsX];
            cellMax = new int[cellsY, cellsX];
            for (var cy = 0; cy < cellsY; cy++)
                for (var cx = 0; cx < cellsX; cx++) { cellMin[cy, cx] = int.MaxValue; cellMax[cy, cx] = int.MinValue; }

            previewStep = Math.Max(1, (Math.Max(pixelWidth, pixelHeight) + 511) / 512);
            var previewW = (pixelWidth + previewStep - 1) / previewStep;
            var previewH = (pixelHeight + previewStep - 1) / previewStep;
            preview = new ushort[previewH, previewW];

            image.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    var cy = Math.Min(y / quads, cellsY - 1);
                    var takeRow = y % previewStep == 0;
                    var py = y / previewStep;
                    for (var x = 0; x < row.Length; x++)
                    {
                        var value = row[x].PackedValue;
                        histogram[value]++;
                        var cx = Math.Min(x / quads, cellsX - 1);
                        cellTotal[cy, cx]++;
                        if (value == 0 || value == 65535) cellClipped[cy, cx]++;
                        if (value < cellMin[cy, cx]) cellMin[cy, cx] = value;
                        if (value > cellMax[cy, cx]) cellMax[cy, cx] = value;
                        if (takeRow && x % previewStep == 0) preview[py, x / previewStep] = value;
                    }
                }
            });
        }
        catch (Exception e)
        {
            heightmapError = Describe(e);
        }

        int Percentile(double fraction)
        {
            if (pixels == 0) return -1;
            var target = (long)(pixels * fraction);
            long seen = 0;
            for (var value = 0; value < histogram.Length; value++)
            {
                seen += histogram[value];
                if (seen >= target) return value;
            }
            return histogram.Length - 1;
        }

        var pixelMin = Percentile(0.0);
        var pixelMax = Percentile(1.0);
        var p01 = Percentile(0.001);
        var p50 = Percentile(0.5);
        var p999 = Percentile(0.999);
        // Unreal decodes a heightmap pixel as (pixel - 32768) / 128 local units, scaled by the actor's Z
        // scale - so this is the world elevation the file will actually produce, in metres, which is the
        // one number a human can sanity-check against a golf course.
        double Metres(int pixel) => (pixel - 32768.0) / 128.0 * scaleZ / 100.0;

        // The stretch bounds for the preview exclude the pinned ends, so the terrain's own relief fills
        // the grey range instead of being squashed by two spikes.
        int interiorLow = 1, interiorHigh = 65534;
        while (interiorLow < 65534 && histogram[interiorLow] == 0) interiorLow++;
        while (interiorHigh > interiorLow && histogram[interiorHigh] == 0) interiorHigh--;

        string? previewFile = null;
        if (preview != null && heightmapError == null)
        {
            try
            {
                var previewPath = Path.Combine(Path.GetDirectoryName(heightmapPath) ?? ".", "heightmap_preview.png");
                WritePreview(previewPath, preview, interiorLow, interiorHigh);
                previewFile = Path.GetFileName(previewPath);
            }
            catch (Exception e)
            {
                report($"       preview: {Describe(e)}");
            }
        }

        var grassTypes = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var component in components)
            foreach (var (name, reference) in component.NamedGrassTypes)
            {
                var resolved = reference?.ResolvedObject?.GetPathName();
                if (!string.IsNullOrEmpty(resolved)) grassTypes[name.Text] = resolved;
            }

        report($"       extent: {width} x {height} vertices, {components.Count} component(s), "
             + $"section {landscape.SubsectionSizeQuads} quads x {landscape.NumSubsections} per component");
        report($"       scale : X {scale?.X ?? 100.0:F2} Y {scale?.Y ?? 100.0:F2} Z {scaleZ:F2} uu per quad/unit");
        if (heightmapError != null)
            report($"       heightmap unreadable after writing: {heightmapError}");
        else
        {
            report($"       heightmap: {pixelWidth} x {pixelHeight}, 16-bit, raw UE encoding "
                 + $"(32768 = zero, 1/128 uu per unit)");
            report($"       values: min {pixelMin}, p0.1 {p01}, median {p50}, p99.9 {p999}, max {pixelMax}");
            // The span excluding the pinned ends, which is the terrain proper. Reported separately
            // because a large flat floor swallows the percentiles: with 10% of pixels at 0, even p0.1
            // reads 0 and the interesting range disappears behind it.
            report($"       => elevation {Metres(pixelMin):F1} .. {Metres(pixelMax):F1} m overall; "
                 + $"excluding the pinned ends {Metres(interiorLow):F1} .. {Metres(interiorHigh):F1} m");
            // Pixels pinned at the ends of the range are worth a second look, but not a verdict: a course
            // sculpted against the limits of a small Z scale reaches them legitimately. The map below is
            // what decides it, so the message points there instead of guessing.
            var railed = histogram[0] + histogram[65535];
            if (pixels > 0 && railed > pixels / 100)
            {
                report($"       note  : {railed * 100.0 / pixels:F1}% of pixels sit exactly at 0 ({histogram[0]:N0}) "
                     + $"or 65535 ({histogram[65535]:N0}) - the limits of the encoding. Read the map below: "
                     + "coherent shapes are real terrain clamped by a small Z scale, a pattern that repeats "
                     + "per component is a decode fault");
                foreach (var line in ClippedMap(cellClipped, cellTotal, cellMin, cellMax)) report("       " + line);
            }
        }
        if (componentZMax - componentZMin > 0.01)
            report($"       WARNING: components sit at different Z ({componentZMin:F1} .. {componentZMax:F1} cm) - "
                 + "one heightmap cannot express that, so part of the course would import at the wrong height.");
        if (grassTypes.Count > 0)
            report($"       grass: the original landscape names {grassTypes.Count} grass type(s) - see landscape_info.json");

        return new
        {
            Landscape = landscape.Name,
            Class = landscape.ExportType,
            Package = landscape.Owner?.Name,
            Guid = landscape.LandscapeGuid.ToString(),
            Components = components.Count,
            landscape.ComponentSizeQuads,
            landscape.SubsectionSizeQuads,
            landscape.NumSubsections,
            SectionOffset = new { X = landscape.LandscapeSectionOffset.X, Y = landscape.LandscapeSectionOffset.Y },
            QuadExtent = new { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Width = width, Height = height },
            Transform = transform == null ? null : new
            {
                Location = new { transform.Value.Translation.X, transform.Value.Translation.Y, transform.Value.Translation.Z },
                Scale = new { scale!.Value.X, scale.Value.Y, scale.Value.Z },
            },
            Heightmap = new
            {
                File = Path.GetFileName(heightmapPath),
                Width = pixelWidth,
                Height = pixelHeight,
                BitDepth = 16,
                Error = heightmapError,
                Encoding = "raw Unreal landscape height: 32768 = zero, 1/128 uu per unit, before Z scale. "
                         + "This is exactly the format Unreal's own heightmap import expects, so importing "
                         + "it with the Scale below reproduces the original terrain.",
                PixelMin = pixelMin,
                PixelMax = pixelMax,
                PixelP001 = p01,
                PixelMedian = p50,
                PixelP999 = p999,
                ElevationMinM = pixels == 0 ? 0 : Metres(pixelMin),
                ElevationMaxM = pixels == 0 ? 0 : Metres(pixelMax),
                ClippedPixels = pixels == 0 ? 0 : histogram[0] + histogram[65535],
                PixelsAtZero = pixels == 0 ? 0 : histogram[0],
                PixelsAtMax = pixels == 0 ? 0 : histogram[65535],
                TotalPixels = pixels,
                InteriorMin = interiorLow,
                InteriorMax = interiorHigh,
                Preview = previewFile,
                PreviewDownsample = previewStep,
                // Percent of each landscape component pinned at the range limits, one row per component
                // row. See ClippedMap: this is what distinguishes clamped terrain from a decode fault.
                ClippedPercentPerComponent = ClippedGrid(cellClipped, cellTotal),
            },
            ComponentRelativeZ = new { Min = componentZMin, Max = componentZMax },
            Weightmaps = weightmaps,
            NamedGrassTypes = grassTypes,
            // Spelled out as numbers, not prose, so the Unreal-side script can apply them directly. With
            // the heightmap in Unreal's own encoding there is nothing to compensate for: the original
            // transform IS the recipe.
            ImportRecipe = new
            {
                ScaleX = scale?.X ?? 100.0,
                ScaleY = scale?.Y ?? 100.0,
                ScaleZ = scaleZ,
                LocationX = transform?.Translation.X ?? 0.0,
                LocationY = transform?.Translation.Y ?? 0.0,
                LocationZ = transform?.Translation.Z ?? 0.0,
                SectionSize = landscape.SubsectionSizeQuads,
                SectionsPerComponent = landscape.NumSubsections * landscape.NumSubsections,
                ComponentCountX = width <= 1 ? 0 : (width - 1) / Math.Max(landscape.ComponentSizeQuads, 1),
                ComponentCountY = height <= 1 ? 0 : (height - 1) / Math.Max(landscape.ComponentSizeQuads, 1),
                Note = "Import heightmap.png at this resolution, section size and scale, then import each "
                     + "weightmap as its layer (file name before .png is the layer name).",
            },
        };
    }

    private sealed class Worker : IDisposable
    {
        public required Process Process { get; init; }
        public required StreamWriter Stdin { get; init; }
        public required StreamReader Stdout { get; init; }

        public void Dispose()
        {
            try { Stdin.Dispose(); } catch { }
            try { Stdout.Dispose(); } catch { }
            try { Process.Dispose(); } catch { }
        }
    }

    // Flags stripped from the orchestrator's own argv when building a worker's argv: anything
    // orchestrator-only (resume/limit bookkeeping, a mapping the orchestrator hasn't resolved yet at
    // the time it built its own args) or meaningless to a worker (--filter/--exclude, since the
    // orchestrator has already filtered candidates before ever dispatching a path).
    private static readonly HashSet<string> WorkerDropValueFlags = new(StringComparer.Ordinal)
    {
        "--mappings", "--mappings-dir", "--save-mappings", "--limit", "--export-timeout",
        // --umap belongs with --filter/--exclude: the orchestrator has already reduced candidates to the
        // closure before dispatching anything, so passing it on would make every worker redundantly
        // re-walk the whole dependency graph at startup - once per worker, per stage.
        "--filter", "--exclude", "--workers", "--umap",
    };
    private static readonly HashSet<string> WorkerDropBoolFlags = new(StringComparer.Ordinal) { "--resume" };

    private static List<string> BuildWorkerArgs(string[] originalArgs, string resolvedMappings)
    {
        var result = new List<string> { "--worker-mode", "--mappings", resolvedMappings };
        for (var i = 0; i < originalArgs.Length; i++)
        {
            var a = originalArgs[i];
            if (WorkerDropValueFlags.Contains(a)) { i++; continue; }
            if (WorkerDropBoolFlags.Contains(a)) continue;
            result.Add(a);
        }
        return result;
    }

    // Encoding.UTF8 (the static property) has a 3-byte BOM preamble, and Process writes that preamble
    // as the literal first bytes of a redirected stdin/stdout/stderr pipe the moment its StreamWriter
    // is created - found 2026-08-06 by testing: the very first path dispatched to a freshly spawned
    // worker came back "KeyNotFoundException: There is no game file with the path" because a leading
    // U+FEFF had been silently prepended to it. Since a worker is long-lived and only the *first*
    // write to its stdin carries a preamble, this hit exactly once per worker - i.e. once per pipeline
    // stage, and again every time a worker gets respawned after a timeout - while every other
    // dispatch to the same worker worked fine, making it look like sporadic bad-asset failures rather
    // than what it was.
    private static readonly System.Text.Encoding WorkerIpcEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

    private static Worker SpawnWorker(List<string> workerArgs)
    {
        var self = Environment.ProcessPath ?? "GolfzonExport.exe";
        var psi = new ProcessStartInfo(self)
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = WorkerIpcEncoding,
            StandardErrorEncoding = WorkerIpcEncoding,
            StandardInputEncoding = WorkerIpcEncoding,
        };
        foreach (var a in workerArgs) psi.ArgumentList.Add(a);
        // Same trick Pipeline.cs uses for its own re-invoked stage children: skips the log-file/
        // TeeTextWriter setup in Main, which would otherwise fight this process for a stdout stream
        // that is actually the IPC channel back to the orchestrator, not a real console.
        psi.Environment["GOLFZONEXPORT_SUPERVISED"] = "1";

        var proc = Process.Start(psi) ?? throw new InvalidOperationException("failed to start worker process");
        proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) Console.WriteLine(e.Data); };
        proc.BeginErrorReadLine();

        // Drain and discard everything up to the worker's own "##READY##" (its own mount/mapping-setup
        // preamble - see the comment in RunWorkerLoop) so the very first real dispatch only ever sees
        // genuine per-package output. Generous timeout: this is a one-time mount of however many
        // archives the paks directory has (695 on the client's retail install), not a per-package cost.
        if (!WaitForReadyAsync(proc.StandardOutput, TimeSpan.FromMinutes(5)).GetAwaiter().GetResult())
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { }
            throw new InvalidOperationException("worker process did not become ready (exited or timed out during its own startup)");
        }

        return new Worker { Process = proc, Stdin = proc.StandardInput, Stdout = proc.StandardOutput };
    }

    private static async Task<bool> WaitForReadyAsync(StreamReader stdout, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var readTask = stdout.ReadLineAsync();
            var winner = await Task.WhenAny(readTask, Task.Delay(deadline - DateTime.UtcNow));
            if (winner != readTask) return false;
            var line = await readTask;
            if (line == null) return false; // process exited before ever becoming ready
            if (line == "##READY##") return true;
            // Anything else here is startup chatter (headers, mount/mapping messages) - intentionally
            // discarded, not relayed, since it belongs to no specific dispatched package.
        }
        return false;
    }

    /// <summary>
    /// Sends one package path to the worker and collects its response lines up to the "##DONE##"
    /// sentinel, polling in short slices so a "[wait]" progress line can still be printed periodically
    /// while genuinely waiting - the same UX the old in-process watchdog gave, just driven from here
    /// instead of a background Timer, since there is now exactly one thing this call is ever waiting on.
    /// TimedOut means the hard deadline passed with no DONE seen; Crashed means the pipe hit EOF (the
    /// worker process exited) without ever sending DONE. Either way the caller kills/respawns the worker.
    /// </summary>
    private static async Task<(List<string> Lines, bool TimedOut, bool Crashed)> DispatchToWorkerAsync(
        Worker worker, string path, int timeoutMs, TimeSpan reportInterval)
    {
        await worker.Stdin.WriteLineAsync(path);
        await worker.Stdin.FlushAsync();

        var lines = new List<string>();
        var sw = Stopwatch.StartNew();
        var lastReportMs = 0L;
        Task<string?>? pending = null;
        try
        {
            while (true)
            {
                if (timeoutMs > 0 && sw.ElapsedMilliseconds >= timeoutMs) return (lines, true, false);

                pending ??= worker.Stdout.ReadLineAsync();
                var pollMs = timeoutMs > 0
                    ? (int)Math.Max(0, Math.Min(5000, timeoutMs - sw.ElapsedMilliseconds))
                    : 5000;
                var winner = await Task.WhenAny(pending, Task.Delay(pollMs));

                if (winner != pending)
                {
                    if (sw.ElapsedMilliseconds - lastReportMs >= reportInterval.TotalMilliseconds)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        Console.WriteLine($"[wait] no progress for {sw.ElapsedMilliseconds / 1000}s, stuck on: {path} (worker export)");
                    }
                    continue;
                }

                var line = await pending;
                pending = null;
                if (line == "##DONE##") return (lines, false, false);
                if (line == null) return (lines, false, true);
                lines.Add(line);
            }
        }
        finally
        {
            // On a timeout return above, `pending` can still be alive; the caller kills the whole
            // worker process right after seeing TimedOut=true, which will fault this read - observe it
            // here so it can never surface as an unobserved task exception later.
            if (pending != null)
                _ = pending.ContinueWith(t => _ = t.Exception,
                    TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        }
    }

    /// <summary>
    /// Returns the package's first export matching the enabled asset kinds, or null.
    ///
    /// Filtering on the loaded type rather than the filename matters: USkeleton and UPhysicsAsset
    /// assets share the SK_ prefix but carry no renderable geometry, and plenty of ANIM_-prefixed
    /// packages are notifies or blueprints rather than sequences.
    ///
    /// TryLoadPackage swallows every parse exception, which turns a wrong --game into a silent
    /// "nothing matched". Under <paramref name="strict"/> the throwing overload is used instead so
    /// the caller can report why a package would not load.
    ///
    /// Returns every match rather than the first: a single .umap can hold more than one landscape
    /// proxy, and stopping at the first export would silently drop the rest.
    /// </summary>
    private static List<UObject> FindExportables(IFileProvider provider, string path, Options opts, bool strict)
    {
        var found = new List<UObject>();

        IPackage? package;
        if (strict) package = provider.LoadPackage(path);
        else if (!provider.TryLoadPackage(path, out package)) return found;
        if (package == null) return found;

        // Realize only the exports whose export-map class name could possibly match. GetExports()
        // deserializes every export in the package, which on a .umap means thousands of unrelated
        // actors - 51s for one map, nearly all of it wasted. The class name comes from the export
        // table, so gating on it costs nothing, and the type test below still has the final say.
        if (package is Package legacy)
        {
            for (var i = 0; i < legacy.ExportMap.Length; i++)
            {
                if (!CouldMatch(legacy.ExportMap[i].ClassIndex.Name, opts)) continue;
                Keep(legacy.ExportsLazy[i].Value);
            }
        }
        else
        {
            foreach (var export in package.GetExports()) Keep(export);
        }

        return found;

        void Keep(UObject export)
        {
            if (opts.IncludeMeshes && export is USkeletalMesh or UStaticMesh) found.Add(export);
            else if (opts.IncludeLandscape && export is ALandscapeProxy) found.Add(export);
            else if (opts.IncludeTextures && export is UTexture) found.Add(export);
            else if (opts.IncludeFoliage && IsFoliageDefinition(export.ExportType)) found.Add(export);
        }
    }

    /// <summary>
    /// Cheap export-table gate: could an export of this class name be one of the selected types?
    /// Deliberately permissive - every UTexture subclass has "Texture" in its name - because the
    /// caller still confirms with a real type test after deserializing.
    /// </summary>
    private static bool CouldMatch(string className, Options opts)
    {
        if (opts.IncludeMeshes && className is "SkeletalMesh" or "StaticMesh") return true;
        if (opts.IncludeLandscape && className is "Landscape" or "LandscapeProxy" or "LandscapeStreamingProxy") return true;
        if (opts.IncludeTextures && className.Contains("Texture", StringComparison.OrdinalIgnoreCase)) return true;
        if (opts.IncludeFoliage && IsFoliageDefinition(className)) return true;
        return false;
    }

    /// <summary>
    /// Class names that define *what* to scatter and *how densely*, as opposed to a scattered instance.
    ///
    /// Matched by name rather than by C# type because CUE4Parse has no UFoliageType class - these
    /// deserialize as a plain UObject with a property bag, which is all that is wanted here: the mesh
    /// reference, the density, the scale range, the cull distances. That property bag is the only
    /// recoverable description of a course's grass, since the instances themselves are generated at load
    /// time from the landscape weightmaps and never cooked (verified on Aberdeen_in_02: 10
    /// GZMassiveGrassComponents, each naming one of these and the landscape, and zero instance data
    /// anywhere in the package).
    /// </summary>
    private static bool IsFoliageDefinition(string className) =>
        className.Contains("FoliageType", StringComparison.OrdinalIgnoreCase) ||
        className.Contains("GrassType", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Builds the output path from the owning package, disambiguating with the export's own object
    /// name when a package holds more than one of these (otherwise they overwrite each other).
    /// </summary>
    private static string WriteExportFile(UObject export, DirectoryInfo baseDir, string ext, byte[] data)
    {
        var name = export.Owner?.Provider?.FixPath(export.Owner.Name) ?? export.Name;
        var withoutExt = name.Contains('.') ? name[..name.LastIndexOf('.')] : name;

        var baseName = withoutExt.Contains('/') ? withoutExt[(withoutExt.LastIndexOf('/') + 1)..] : withoutExt;
        if (!export.Name.Equals(baseName, StringComparison.OrdinalIgnoreCase))
            withoutExt = $"{withoutExt}_{export.Name}";

        var dest = new FileInfo(Path.Combine(baseDir.FullName,
            $"{withoutExt.Replace('/', Path.DirectorySeparatorChar)}.{ext}"));
        dest.Directory!.Create();
        File.WriteAllBytes(dest.FullName, data);
        return dest.FullName;
    }

    /// <summary>
    /// Writes a texture directly. <see cref="Exporter"/> has no UTexture case at all - it only ever
    /// emits textures as a side effect of a material export - so bulk texture output needs its own
    /// decode/encode path.
    /// </summary>
    private static bool TryWriteTexture(UTexture texture, ExporterOptions options, DirectoryInfo baseDir, out string savedPath)
    {
        savedPath = "";
        if (texture.Decode(options.Platform) is not { } bitmap) return false;

        // A package can hold several textures - .umap files carry dozens of lightmaps - and naming
        // the file after the package alone makes them all overwrite each other, which is why
        // WriteExportFile disambiguates with the export's own object name.
        var data = bitmap.Encode(options.TextureFormat, options.ExportHdrTexturesAsHdr, out var ext);
        savedPath = WriteExportFile(texture, baseDir, ext, data);
        return true;
    }

    /// <summary>
    /// Prints the counts an export actually has to offer. "exporter wrote nothing" from
    /// <see cref="Exporter"/> only means the converted mesh had no LODs, which can be a stripped
    /// cook, an unreadable vertex buffer or a mismatched .usmap - this tells them apart.
    /// </summary>
    private static void DescribeMesh(UObject export)
    {
        Console.WriteLine($"       {export.Properties.Count} property tag(s) parsed:");
        foreach (var tag in export.Properties)
        {
            var value = tag.Tag?.GenericValue?.ToString() ?? "<null>";
            if (value.Length > 60) value = value[..60] + "...";
            Console.WriteLine($"         {tag.Name.Text,-32} {tag.TagData?.ToString() ?? "?",-28} {value}");
        }

        switch (export)
        {
            case USkeletalMesh sk:
                Console.WriteLine($"       lods={sk.LODModels?.Length ?? 0} bones={sk.ReferenceSkeleton?.FinalRefBoneInfo?.Length ?? 0} " +
                                  $"materials={sk.Materials?.Length ?? 0} sockets={sk.Sockets?.Length ?? 0}");
                if (sk.LODModels != null)
                    for (var i = 0; i < sk.LODModels.Length; i++)
                    {
                        var lod = sk.LODModels[i];
                        Console.WriteLine($"       lod[{i}] verts={lod.NumVertices} sections={lod.Sections?.Length ?? 0} " +
                                          $"indices={lod.Indices?.Length ?? 0} skipped={lod.SkipLod}");
                    }
                break;
            case UStaticMesh st:
                Console.WriteLine($"       lods={st.RenderData?.LODs?.Length ?? 0} materials={st.StaticMaterials?.Length ?? 0}");
                break;
            case ALandscapeProxy lp:
                // components=0 is the tell-tale of a mapping that does not fit: the exporter then
                // has nothing to build a heightfield from and dies with a NullReferenceException.
                Console.WriteLine($"       components={lp.LandscapeComponents.Length} nanite={lp.NaniteComponents.Length} " +
                                  $"componentSizeQuads={lp.ComponentSizeQuads} subsections={lp.NumSubsections} guid={lp.LandscapeGuid}");
                break;
        }
    }

    /// <summary>
    /// Picks a usable .usmap out of a directory by trying each one against real packages.
    ///
    /// Needed because a mismatched mapping fails *silently* - the export simply yields zero LODs and
    /// the run reports "0 exported" with exit code 0 - so the only reliable test is to deserialize
    /// something and check it produced geometry. Probe packages are chosen from export-map class
    /// names, which need no mappings at all, and CUE4Parse builds a fresh Package per load, so
    /// several mappings can be tried in one process without a cache getting in the way.
    /// </summary>
    private static string? AutoSelectMappings(DefaultFileProvider provider, string dir)
    {
        var candidates = new DirectoryInfo(dir).GetFiles("*.usmap")
            .Where(f => f.Length > 1024)          // smaller than this is an LFS pointer or error page
            .OrderBy(f => f.Name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (candidates.Length == 0)
        {
            Console.WriteLine($"warning: no .usmap files in {dir}");
            return null;
        }

        // No alphabetical-order + fixed-count cap here any more: this game has only ~180 mesh
        // packages among 36,420 total, and 19,546 of those are L10N localization packages that sort
        // before any mesh path alphabetically - a "first 4000 sorted" scan reliably found zero probes
        // every single time, silently breaking auto-select entirely. Scan the whole file list instead;
        // it stops the moment it has enough probes, so the common case is still fast.
        //
        // Reading a package's export map at all - even just to see class names - throws
        // MappingException on a pak cooked with unversioned properties unless MappingsContainer is
        // non-null, regardless of whether that mapping is a correct fit. So any one candidate unblocks
        // this header-level scan; only the later per-candidate scoring below cares which one is right.
        provider.MappingsContainer = new FileUsmapTypeMappingsProvider(candidates[0].FullName);

        // Prefer SkeletalMesh probes over StaticMesh: a StaticMesh's property schema is small enough
        // that a wrong mapping can still round-trip a plausible-looking non-zero LOD count from
        // misaligned reads, so an all-StaticMesh probe set gives false confidence - it happened here,
        // scoring a known-wrong candidate 5/5 while it actually gave lods=0 bones=0 on SK_Mannequin.
        // SkeletalMesh has more failure-sensitive fields (SkelMirrorTable etc.), matching the bones=68
        // regression check this project already trusts, so only fall back to StaticMesh if this game
        // has none at all.
        //
        // Texture2D probes are collected separately and always included alongside the mesh probes:
        // a real run (a different game, 2026-08-02) picked a candidate that scored 5/5 on mesh probes
        // yet failed 4,413 of 4,428 real Texture2D exports ("exporter wrote nothing") - only
        // TextureCube/VolumeTexture, a different class with a different layout, happened to still
        // work. Mesh geometry alone doesn't exercise Texture2D's PlatformData/Mips schema at all, so a
        // mapping's mesh score says nothing about whether it can actually decode a texture.
        var skeletalProbes = new List<string>();
        var staticProbes = new List<string>();
        var textureProbes = new List<string>();
        foreach (var path in provider.Files.Keys.Where(IsPackage))
        {
            if (skeletalProbes.Count >= 5 && textureProbes.Count >= 3) break;
            try
            {
                if (!provider.TryGetGameFile(path, out var gf)) continue;
                if (provider.LoadPackage(gf) is not Package legacy) continue;
                if (legacy.ExportMap.Any(e => e.ClassIndex.Name is "SkeletalMesh"))
                    skeletalProbes.Add(path);
                else if (staticProbes.Count < 5 && legacy.ExportMap.Any(e => e.ClassIndex.Name is "StaticMesh"))
                    staticProbes.Add(path);
                if (textureProbes.Count < 3 && legacy.ExportMap.Any(e => e.ClassIndex.Name is "Texture2D"))
                    textureProbes.Add(path);
            }
            catch { /* header would not parse; not a usable probe */ }
        }
        var meshProbes = skeletalProbes.Count > 0 ? skeletalProbes : staticProbes;
        var probes = meshProbes.Concat(textureProbes).ToList();

        if (probes.Count == 0)
        {
            Console.WriteLine("warning: found no mesh/texture packages to probe with; cannot auto-select mappings");
            return null;
        }

        Console.WriteLine($"auto-selecting mappings from {dir} ({candidates.Length} candidate(s), " +
                          $"{probes.Count} probe package(s))");

        string? best = null;
        var bestScore = 0;
        foreach (var cand in candidates)
        {
            // A candidate .usmap can itself be corrupt/truncated (found 2026-08-02: a bad download
            // left one file at 49,152 of its real 880,335 bytes), and UsmapParser throws while just
            // constructing the mappings provider for it - before ProbeYieldsGeometry's own try/catch
            // ever gets a chance to run. Unhandled, that crashed the whole tool mid-sweep instead of
            // simply scoring 0 for that one candidate and moving on.
            try
            {
                provider.MappingsContainer = new FileUsmapTypeMappingsProvider(cand.FullName);
            }
            catch (Exception e)
            {
                Console.WriteLine($"   skipping {cand.Name}: {Describe(e)}");
                continue;
            }
            var score = probes.Count(p => ProbeYieldsGeometry(provider, p));
            if (score > 0) Console.WriteLine($"   found candidate: {cand.Name} ({score}/{probes.Count})");
            if (score > bestScore)
            {
                best = cand.FullName;
                bestScore = score;
                if (score == probes.Count) break;      // nothing left to beat
            }
        }

        if (best == null)
        {
            Console.WriteLine($"error: none of the {candidates.Length} mapping(s) in {dir} could " +
                              "deserialize this game's meshes/textures");
            return null;
        }

        Console.WriteLine($"selected {Path.GetFileName(best)} ({bestScore}/{probes.Count} probes passed)");
        return best;
    }

    /// <summary>
    /// True when the package's probed export actually deserializes to real content: mesh geometry for
    /// a mesh probe, or a decodable bitmap for a Texture2D probe.
    /// </summary>
    private static bool ProbeYieldsGeometry(IFileProvider provider, string path)
    {
        try
        {
            if (!provider.TryLoadPackage(path, out var package)) return false;

            // Realize only the one export this probe was chosen for, not every export in the package -
            // GetExports() deserializes everything (documented elsewhere in this file: ~51s on one
            // heavy .umap), and this function runs once per probe *per candidate*, up to 8 x 206 = 1,648
            // times for a full sweep. One heavy probe package multiplies that cost catastrophically:
            // found 2026-08-03 on the client's real retail install (695 archives) - the sweep sat with
            // zero progress output for ~19 minutes before the user cancelled it, almost certainly this.
            if (package is Package legacy)
            {
                for (var i = 0; i < legacy.ExportMap.Length; i++)
                {
                    if (legacy.ExportMap[i].ClassIndex.Name is not ("SkeletalMesh" or "StaticMesh" or "Texture2D"))
                        continue;
                    return Check(legacy.ExportsLazy[i].Value);
                }
                return false;
            }

            foreach (var export in package.GetExports())
                if (export is USkeletalMesh or UStaticMesh or UTexture2D)
                    return Check(export);
        }
        catch { /* treated as a failed probe */ }
        return false;

        // Bones must be checked too: a wrong schema can still parse a plausible non-zero LOD count
        // from misaligned bytes while the skeleton (SkelMirrorTable and neighbors) comes out empty,
        // which is exactly the failure mode this project's own bones=68 check exists to catch. Same
        // silent-failure shape for textures: a wrong PlatformData/Mips schema still loads the export
        // without throwing, it just decodes to nothing.
        static bool Check(UObject export) => export switch
        {
            USkeletalMesh sk => sk.LODModels is { Length: > 0 } && sk.ReferenceSkeleton?.FinalRefBoneInfo is { Length: > 0 },
            UStaticMesh st => st.RenderData?.LODs is { Length: > 0 },
            UTexture2D tex => tex.Decode() is { Width: > 0, Height: > 0 },
            _ => false,
        };
    }

    private static bool IsPackage(string path) =>
        path.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase) ||
        path.EndsWith(".umap", StringComparison.OrdinalIgnoreCase);

    // ~4s of extra headroom per MB of package data, on top of the configured floor. Calibrated
    // 2026-08-06 against exactly one real data point - SM_BlackAlder_Field_03 (a merged foliage-field
    // StaticMesh, 47.9 MB across .uasset/.uexp/.ubulk, measured 281.7s to convert) - so this is a
    // coarse heuristic, not a fitted curve; it exists to stop a flat per-run timeout from being wrong
    // in both directions at once; a small package still lands close to baseTimeoutMs (a genuine hang
    // there dies promptly), a big legitimate one gets real headroom instead of a guaranteed kill.
    private const double ExtraMsPerMb = 4000.0;

    private static int ComputePackageTimeoutMs(IFileProvider provider, string path, int baseTimeoutMs)
    {
        var sizeMb = GetPackageSizeBytes(provider, path) / (1024.0 * 1024.0);
        var scaledMs = baseTimeoutMs + sizeMb * ExtraMsPerMb;
        return scaledMs > int.MaxValue ? int.MaxValue : (int)scaledMs;
    }

    /// <summary>Sums the on-disk size of a package's .uasset plus its .uexp/.ubulk sidecars (the
    /// legacy PakFile layout every Golfzon-family game uses) - the .uasset alone is just headers and
    /// property tags, while the actual mesh/texture payload driving conversion cost lives in the
    /// sidecars.</summary>
    private static long GetPackageSizeBytes(IFileProvider provider, string path)
    {
        var noExt = path.Contains('.') ? path[..path.LastIndexOf('.')] : path;
        long total = 0;
        foreach (var ext in new[] { "uasset", "uexp", "ubulk" })
            if (provider.TryGetGameFile($"{noExt}.{ext}", out var gameFile)) total += gameFile.Size;
        return total;
    }

    /// <summary>
    /// The file extension the mesh exporters actually write for a given format. Mirrors the switch in
    /// LandscapeExporter.SetMeshData; the level manifest needs it to predict where a referenced mesh's
    /// exported file will land, since it records that path for the Unreal-side importer to resolve.
    /// </summary>
    private static string MeshExtension(EMeshFormat format) => format switch
    {
        EMeshFormat.ActorX => "pskx",
        EMeshFormat.Gltf2 => "glb",
        EMeshFormat.OBJ => "obj",
        EMeshFormat.UEFormat => "uemodel",
        _ => "glb",
    };

    /// <summary>
    /// Component classes that name a material the level uses but no exported mesh does.
    /// </summary>
    private static readonly HashSet<string> LevelOnlyMaterialOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "GZDeferredRoad", "DecalComponent",
    };

    /// <summary>
    /// Writes a .json sidecar and textures for every material a level component references directly.
    /// </summary>
    /// <remarks>
    /// A material's sidecar is normally written as a side effect of exporting a mesh that uses it, so a
    /// material used by no mesh is never written at all. Golfzon's fairway, bunker and cart-path edges are
    /// exactly that: the game hands MI_Edge_* to a GZDeferredRoad component, which generates its geometry
    /// from a spline at load time, so there is no mesh and no sidecar - and the importer, having nothing
    /// to bind, drew all nine of them in Unreal's default grey. The textures were already on disk (the
    /// texture stage exports what the level references, mesh or not); only the mapping was missing.
    ///
    /// Written into the level stage's own output rather than the mesh stage's, because that is the stage
    /// that found them and the stages must stay independently runnable.
    /// </remarks>
    private static void ExportLevelOnlyMaterials(Package legacy, ExporterOptions exportOptions,
        DirectoryInfo outputDirectory, Action<string> report)
    {
        var written = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < legacy.ExportMap.Length; i++)
        {
            if (!LevelOnlyMaterialOwners.Contains(legacy.ExportMap[i].ClassIndex.Name)) continue;

            UUnrealMaterial? material;
            try
            {
                var export = legacy.ExportsLazy[i].Value;
                material = export.GetOrDefault<FPackageIndex?>("DecalMaterial")?.Load<UUnrealMaterial>();
            }
            catch (Exception e)
            {
                report($"       level materials: {Describe(e)}");
                continue;
            }

            // Deduplicated by package path, not by component: Aberdeen_in_02 has 934 ribbon components
            // sharing nine materials, and exporting each material 934 times would dominate the stage.
            if (material == null || !written.Add(material.GetPathName())) continue;

            try
            {
                if (new MaterialExporter2(material, exportOptions)
                        .TryWriteToDir(outputDirectory, out _, out var savedPath))
                    report($"[ ok ] Material         {Relative(outputDirectory, savedPath)}");
            }
            catch (Exception e)
            {
                report($"[fail] {material.Name} (Material)");
                report($"       material: {Describe(e)}");
            }
        }
    }

    private static string Relative(DirectoryInfo root, string full) =>
        full.StartsWith(root.FullName, StringComparison.OrdinalIgnoreCase)
            ? full[root.FullName.Length..].TrimStart('\\', '/')
            : full;

    private static string Describe(Exception e)
    {
        var inner = e;
        while (inner.InnerException != null) inner = inner.InnerException;
        return inner == e ? $"{e.GetType().Name}: {e.Message}" : $"{e.GetType().Name}: {e.Message} -> {inner.GetType().Name}: {inner.Message}";
    }

    private sealed class Options
    {
        public string PaksDirectory = "";
        public string OutputDirectory = "";
        // This game is UE 5.3.2 (string in U1Project-Win64-Shipping.exe). Defaulting to UE4_27 - the
        // generic CUE4Parse default - made --pipeline silently export nothing while still exiting 0.
        public EGame Game = EGame.GAME_UE5_3;
        public EMeshFormat MeshFormat = EMeshFormat.Gltf2;
        public bool IncludeMeshes = true;
        public bool IncludeLandscape;
        public bool IncludeTextures;
        // FoliageType / LandscapeGrassType definitions -> .json. Not geometry: the parameters that decide
        // what gets scattered where, which is the only form this game's grass survives cooking in.
        public bool IncludeFoliage;
        // Writes a .level.json scene description per .umap (see LevelManifest) rather than converting
        // geometry - the placement data every other type discards.
        public bool IncludeLevel;
        public ETextureFormat TextureFormat = ETextureFormat.Png;
        public ELodFormat LodFormat = ELodFormat.FirstLod;
        public bool ExportMaterials = true;
        public bool ExportMorphTargets = true;
        public bool HdrAsHdr;
        public bool ListOnly;
        public bool ListFiles;
        // Prints every .umap mount path, one per line, and exits. Works off the mount index alone (no
        // mappings, no deserialization), which is what lets the GUI populate its map dropdown cheaply
        // right after a paks folder is picked.
        public bool ListUmaps;
        // Restricts this run to one level and everything it references (see ResolveUmapClosure). Null
        // keeps the pre-existing behaviour of considering every package in the paks.
        public string? Umap;
        public bool Raw;
        // A package considered this run is appended to <out>/.progress once handled, but only if it had
        // no failures - a clean export or a legitimate "nothing of the selected types" skip count as
        // done; anything with a [fail] line is left out so a later --resume run retries it. --resume
        // itself decides whether that file is read and honoured, and a plain re-run without it truncates
        // the file and starts over, same as always.
        public bool Resume;
        public string? MappingsFile;
        public string? MappingsDir;
        public string? SaveMappings;
        public string? DumpSchema;
        public bool RunPipeline;
        public string? PipelineKey;
        public HashSet<string>? Steps;
        /// <summary>blender.exe for the --steps materialize / materializelandscape stages. Null
        /// auto-detects; see Pipeline.ResolveBlender.</summary>
        public string? Blender;
        public bool Census;
        public string? CensusClass;
        public bool Verbose;
        public bool ShowHelp;
        public int Limit;
        // Generous by design: the slowest legitimate mesh observed on the client's retail install was
        // ~83s (SM_BldgSM_B_01 in Work02/SF_Buildings), while genuinely stuck assets never return.
        // 120s leaves headroom for heavy assets while still bounding a hang to a fixed, known cost.
        // Raise it per-run with --export-timeout for content that legitimately needs longer than that -
        // e.g. a 1024-component Landscape actor converting to glTF, which is real, valuable geometry
        // rather than a stuck asset, just a slow one. The default stays conservative because raising it
        // globally also means a genuinely-broken asset (SM_carall3.uasset, 2026-08-03) now wastes the
        // bigger number instead of the smaller one before this worker gets killed and replaced.
        public int ExportTimeoutMs = 120_000;
        // 0 = auto: one worker process per logical core, capped by how many packages there actually
        // are to hand out (spawning more workers than candidates just wastes mount time). Each worker
        // is a full re-mount of the paks, so this trades a larger one-time startup cost (mounts run
        // concurrently, not serially, so N workers costs roughly one mount's wall time, not N of them)
        // for dividing the actual conversion work - the part that dominates a multi-hour run - across
        // every core instead of one.
        public int Workers;
        // A Landscape actor's export merges every component it's given into one mesh - fine for the
        // handful of components a small demo map has, but ScreenGolf's real course (Practice_park1,
        // found 2026-08-06) has 1024, and merging all of them into one ~65M-vertex mesh ran for 16
        // minutes before OutOfMemoryException on a 16GB machine. 64 keeps each chunk's peak memory to
        // roughly 1/16th of that - large enough that a typical course's component count still produces
        // a handful of chunks rather than hundreds of tiny ones, small enough to fit comfortably.
        public int LandscapeChunkSize = 64;
        // Export the Landscape's heightmap and weightmaps at full extent and skip the mesh entirely.
        // The chunking above exists because merging every component into one mesh runs out of memory -
        // but the *images* are what a rebuilt Unreal Landscape actually needs, and they cost almost
        // nothing: MeshConverter.TryConvert allocates the multi-gigabyte vertex/index buffers only when
        // ELandscapeExportFlags.Mesh is set, so without it a 4336x4336 course costs one L16 heightmap
        // (~37 MB) plus one Gray8 bitmap per layer. Chunking is also actively harmful here - each chunk
        // writes its own heightmap.png covering only its own components, with no record of where that
        // rectangle sits, so the pieces cannot be reassembled afterwards. One un-chunked maps-only pass
        // gives one whole-course heightmap instead, which is the thing landscape grass needs to exist.
        public bool LandscapeMapsOnly;
        // --worker-mode is internal: the orchestrator (this same exe, run without it) spawns itself
        // with this flag to get a persistent process that does the actual conversion and can be killed
        // outright on a timeout - see RunWorkerLoop. Not documented in --help; end users never pass it.
        public bool WorkerMode;
        public readonly List<string> Filters = [];
        public readonly List<string> Excludes = [];
        public readonly Dictionary<FGuid, FAesKey> Keys = [];

        private readonly List<Regex> _patterns = [];
        private readonly List<Regex> _excludePatterns = [];

        public bool Matches(string path)
        {
            // Excludes win over includes, so --no-engine still bites when a --filter would have
            // matched the same path.
            foreach (var x in _excludePatterns)
                if (x.IsMatch(path)) return false;
            if (_patterns.Count == 0) return true;
            foreach (var p in _patterns)
                if (p.IsMatch(path)) return true;
            return false;
        }

        public static Options Parse(string[] args)
        {
            var o = new Options();

            for (var i = 0; i < args.Length; i++)
            {
                var a = args[i];
                string Next(string name) => i + 1 < args.Length
                    ? args[++i]
                    : throw new ArgumentException($"{name} requires a value");

                switch (a)
                {
                    case "-h" or "--help":
                        o.ShowHelp = true;
                        return o;
                    case "--paks":
                        o.PaksDirectory = Next(a);
                        break;
                    case "--out":
                        o.OutputDirectory = Next(a);
                        break;
                    case "--aes":
                    {
                        var v = Next(a);
                        o.PipelineKey = v;      // kept verbatim for --pipeline to hand to child stages
                        AddKey(o, v);
                        break;
                    }
                    case "--pipeline":
                        o.RunPipeline = true;
                        break;
                    case "--blender":
                        o.Blender = Next(a);
                        break;
                    case "--steps":
                        o.Steps = [.. Next(a).ToLowerInvariant()
                            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
                        break;
                    case "--game":
                    {
                        var v = Next(a);
                        if (!Enum.TryParse<EGame>(v, true, out var game))
                            throw new ArgumentException($"unknown --game '{v}' (e.g. GAME_UE4_27, GAME_UE5_4)");
                        o.Game = game;
                        break;
                    }
                    case "--format":
                    {
                        var v = Next(a);
                        o.MeshFormat = v.ToLowerInvariant() switch
                        {
                            "glb" or "gltf" or "gltf2" => EMeshFormat.Gltf2,
                            "psk" or "pskx" or "actorx" => EMeshFormat.ActorX,
                            "uemodel" or "ueformat" => EMeshFormat.UEFormat,
                            _ => throw new ArgumentException($"unknown --format '{v}' (glb, psk, uemodel)")
                        };
                        break;
                    }
                    case "--types":
                    {
                        var v = Next(a).ToLowerInvariant();
                        o.IncludeMeshes = o.IncludeLandscape = o.IncludeTextures = o.IncludeLevel =
                            o.IncludeFoliage = false;
                        foreach (var token in v.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        {
                            switch (token)
                            {
                                case "mesh": o.IncludeMeshes = true; break;
                                case "landscape": o.IncludeLandscape = true; break;
                                case "texture": o.IncludeTextures = true; break;
                                case "level": o.IncludeLevel = true; break;
                                case "foliage": o.IncludeFoliage = true; break;
                                case "all":
                                    o.IncludeMeshes = o.IncludeLandscape = o.IncludeTextures =
                                        o.IncludeLevel = o.IncludeFoliage = true;
                                    break;
                                default:
                                    throw new ArgumentException(
                                        $"unknown --types '{token}' (mesh, landscape, texture, level, foliage, all; "
                                        + "comma-separated)");
                            }
                        }

                        if (!o.IncludeMeshes && !o.IncludeLandscape && !o.IncludeTextures && !o.IncludeLevel &&
                            !o.IncludeFoliage)
                            throw new ArgumentException("--types selected nothing");
                        break;
                    }
                    case "--textures":
                    {
                        var v = Next(a);
                        if (!Enum.TryParse<ETextureFormat>(v, true, out var tex))
                            throw new ArgumentException($"unknown --textures '{v}' (png, jpeg, tga)");
                        o.TextureFormat = tex;
                        break;
                    }
                    case "--lods":
                    {
                        var v = Next(a);
                        o.LodFormat = v.ToLowerInvariant() switch
                        {
                            "first" => ELodFormat.FirstLod,
                            "all" => ELodFormat.AllLods,
                            _ => throw new ArgumentException($"unknown --lods '{v}' (first, all)")
                        };
                        break;
                    }
                    case "--filter":
                        o.Filters.Add(Next(a));
                        break;
                    case "--exclude":
                        o.Excludes.Add(Next(a));
                        break;
                    case "--no-engine":
                        // Everything Epic ships under the Engine mount: Engine/Content (BasicShapes,
                        // EditorMeshes, VREditor gizmos, EngineSky...) and Engine/Plugins (ControlRig's
                        // ~60 control shapes, Niagara defaults, MediaPlate...). On this dev copy that is
                        // 3,787 of 15,678 packages - 24% - and none of it is game content.
                        //
                        // Deliberately does NOT cover Epic content mounted under the *game*, i.e.
                        // StarterContent, MapTemplates or Mannequin: the stock UE mannequin is the only
                        // humanoid in these paks, so silently dropping it would remove the one character
                        // asset there is. Use --exclude for those if you want them gone.
                        o.Excludes.Add("Engine/**");
                        break;
                    case "--export-timeout":
                    {
                        var v = Next(a);
                        if (!int.TryParse(v, out var secs) || secs < 0)
                            throw new ArgumentException($"--export-timeout expects seconds as a non-negative integer, got '{v}'");
                        o.ExportTimeoutMs = secs * 1000;
                        break;
                    }
                    case "--workers":
                    {
                        var v = Next(a);
                        if (!int.TryParse(v, out var n) || n < 1)
                            throw new ArgumentException($"--workers expects a positive integer, got '{v}'");
                        o.Workers = n;
                        break;
                    }
                    case "--landscape-chunk":
                    {
                        var v = Next(a);
                        if (!int.TryParse(v, out var n) || n < 1)
                            throw new ArgumentException($"--landscape-chunk expects a positive integer, got '{v}'");
                        o.LandscapeChunkSize = n;
                        break;
                    }
                    case "--landscape-maps":
                        o.LandscapeMapsOnly = true;
                        break;
                    case "--resume":
                        o.Resume = true;
                        break;
                    case "--worker-mode":
                        o.WorkerMode = true;
                        break;
                    case "--limit":
                    {
                        var v = Next(a);
                        if (!int.TryParse(v, out var n) || n < 0)
                            throw new ArgumentException($"--limit expects a non-negative integer, got '{v}'");
                        o.Limit = n;
                        break;
                    }
                    case "--hdr":
                        o.HdrAsHdr = true;
                        break;
                    case "--no-materials":
                        o.ExportMaterials = false;
                        break;
                    case "--no-morphs":
                        o.ExportMorphTargets = false;
                        break;
                    case "--list":
                        o.ListOnly = true;
                        break;
                    case "--list-files":
                        o.ListFiles = true;
                        break;
                    case "--list-umaps":
                        o.ListUmaps = true;
                        break;
                    case "--umap":
                        o.Umap = Next(a);
                        break;
                    case "--dump-schema":
                        o.DumpSchema = Next(a);
                        break;
                    case "--census":
                        o.Census = true;
                        break;
                    case "--census-class":
                        o.Census = true;
                        o.CensusClass = Next(a);
                        break;
                    case "--raw":
                        o.Raw = true;
                        break;
                    case "--mappings":
                    {
                        // A missing file is not fatal: that is precisely when --mappings-dir should
                        // take over, so run.ps1 can pass both unconditionally.
                        var v = Next(a);
                        if (File.Exists(v)) o.MappingsFile = Path.GetFullPath(v);
                        else Console.WriteLine($"note: --mappings not found ({v}), will try --mappings-dir");
                        break;
                    }
                    case "--mappings-dir":
                    {
                        var v = Next(a);
                        if (Directory.Exists(v)) o.MappingsDir = Path.GetFullPath(v);
                        else Console.WriteLine($"note: --mappings-dir not found ({v})");
                        break;
                    }
                    case "--save-mappings":
                        o.SaveMappings = Path.GetFullPath(Next(a));
                        break;
                    case "--verbose":
                        o.Verbose = true;
                        break;
                    default:
                        throw new ArgumentException($"unknown argument '{a}'");
                }
            }

            if (string.IsNullOrWhiteSpace(o.PaksDirectory))
                throw new ArgumentException("--paks is required");
            if (!Directory.Exists(o.PaksDirectory))
                throw new ArgumentException($"--paks directory does not exist: {o.PaksDirectory}");
            if (!o.ListOnly && !o.ListFiles && !o.ListUmaps && !o.Census && !o.RunPipeline && o.DumpSchema == null &&
                string.IsNullOrWhiteSpace(o.OutputDirectory))
                throw new ArgumentException("--out is required unless --list, --list-files or --list-umaps is used");

            foreach (var f in o.Filters)
                o._patterns.Add(GlobToRegex(f));
            foreach (var x in o.Excludes)
                o._excludePatterns.Add(GlobToRegex(x));

            return o;
        }

        /// <summary>
        /// Accepts "0x&lt;hex&gt;" for the default (all-zero) key GUID, or "&lt;guid&gt;:0x&lt;hex&gt;" to
        /// target one specific encrypted-index archive. Every Golfzon pak uses the default GUID,
        /// so the short form is the normal case.
        /// </summary>
        private static void AddKey(Options o, string spec)
        {
            var guid = new FGuid();
            var hex = spec;

            var sep = spec.LastIndexOf(':');
            if (sep > 0)
            {
                var guidPart = spec[..sep];
                hex = spec[(sep + 1)..];
                if (!Guid.TryParse(guidPart, out var parsed))
                    throw new ArgumentException($"--aes '{spec}': '{guidPart}' is not a GUID");
                var b = parsed.ToByteArray();
                guid = new FGuid(BitConverter.ToUInt32(b, 0), BitConverter.ToUInt32(b, 4),
                                 BitConverter.ToUInt32(b, 8), BitConverter.ToUInt32(b, 12));
            }

            if (!hex.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) hex = "0x" + hex;
            if (hex.Length != 66)
                throw new ArgumentException($"--aes expects a 32-byte key (64 hex digits), got {hex.Length - 2}");

            try
            {
                o.Keys[guid] = new FAesKey(hex);
            }
            catch (Exception e)
            {
                throw new ArgumentException($"--aes '{spec}': {e.Message}");
            }
        }

        /// <summary>
        /// Translates a shell-style glob into a regex matched against the whole mount path.
        /// '*' stops at '/', '**' crosses directories, '?' is a single non-separator character.
        /// </summary>
        private static Regex GlobToRegex(string glob)
        {
            var sb = new System.Text.StringBuilder("^");
            for (var i = 0; i < glob.Length; i++)
            {
                var c = glob[i];
                switch (c)
                {
                    case '*':
                        if (i + 1 < glob.Length && glob[i + 1] == '*')
                        {
                            sb.Append(".*");
                            i++;
                        }
                        else sb.Append("[^/]*");
                        break;
                    case '?':
                        sb.Append("[^/]");
                        break;
                    case '\\':
                        sb.Append('/');
                        break;
                    default:
                        sb.Append(Regex.Escape(c.ToString()));
                        break;
                }
            }

            sb.Append('$');
            return new Regex(sb.ToString(), RegexOptions.IgnoreCase | RegexOptions.Compiled);
        }

        public static void PrintUsage()
        {
            Console.WriteLine("""
                GolfzonExport - headless batch mesh exporter for Golfzon Vision 2 NX (CUE4Parse)

                usage:
                  GolfzonExport                      launch the UI (no arguments)
                  GolfzonExport --pipeline --paks <dir> --aes <key> --out <dir> [--blender <exe>]
                                [--steps level,landscape,landscapemaps,mesh,texture,materialize,materializelandscape]
                  GolfzonExport --paks <dir> [--out <dir>] [options]     single-stage, as before

                required:
                  --paks <dir>        directory containing .pak / .utoc archives (searched recursively)
                  --out <dir>         export destination (not required with --list)

                options:
                  --mappings <file>   .usmap type mappings. REQUIRED for any conversion: these paks
                                      are cooked with unversioned properties, so without it every
                                      package load fails with MappingException. A missing file is not
                                      an error - --mappings-dir takes over.
                  --mappings-dir <d>  fallback used when --mappings is absent or missing: try each
                                      .usmap in <d> against real mesh packages and keep the first that
                                      actually deserializes geometry. A wrong mapping fails silently
                                      (zero LODs, exit 0), so probing is the only reliable test.
                  --save-mappings <f> copy the auto-selected .usmap to <f> so later runs skip the search
                  --aes [<guid>:]<key>  AES-256 index key as 64 hex digits, optionally 0x-prefixed.
                                        Repeatable. Without a GUID the default all-zero GUID is used,
                                        which is what every Golfzon pak carries.
                  --game <EGame>      engine version enum, default GAME_UE5_3 (this game's version)
                  --types <kinds>     comma-separated, default 'mesh':
                                        mesh      UStaticMesh / USkeletalMesh
                                        anim      UAnimSequence / Montage / Composite
                                        texture   every UTexture, not just material-referenced ones
                                        audio     USoundWave / USoundNodeWave
                                        data      UDataTable / UCurveTable / UStringTable -> .json
                                        landscape ALandscapeProxy in .umap (mesh+height+weightmap)
                                        foliage   FoliageType / LandscapeGrassType -> .json. Which mesh
                                                  to scatter and how densely - this game's grass exists
                                                  only as these parameters plus a landscape weightmap,
                                                  never as cooked instances
                                        all       everything above
                                      Quote the list in PowerShell: --types "mesh,texture".
                  --format <fmt>      glb (default) | psk | uemodel
                  --anim-format <fmt> psa (default) | ueanim
                  --textures <fmt>    png (default) | jpeg | tga
                  --hdr               keep float/HDR textures as .hdr instead of converting them to
                                      --textures format. Off by default: CUE4Parse defaults it on,
                                      which quietly turns most of this game's textures into .hdr.
                  --lods first|all    LOD selection, default first
                  --filter <glob>     mount-path glob, repeatable, OR-ed together
                                      e.g. --filter "U1Project/Content/Character/**/SK_*.uasset"
                  --exclude <glob>    mount-path glob to skip, repeatable. Beats --filter, so it also
                                      works to drop a known-bad asset, e.g.
                                      --exclude "**/CarConfigurator/**"
                  --no-engine         skip Epic's stock content under the Engine mount - Engine/Content
                                      (BasicShapes, EditorMeshes, VREditor gizmos...) and Engine/Plugins
                                      (ControlRig shapes, Niagara, MediaPlate). 24% of packages here and
                                      none of it game content. Leaves game-mounted Epic content
                                      (StarterContent, Mannequin, MapTemplates) alone - use --exclude.
                  --limit <n>         stop after n successful exports
                  --export-timeout <s>  give up on a single asset's conversion after s seconds
                                      (default 120). The actual conversion runs in a separate worker
                                      process; on timeout that process is killed outright (its memory
                                      is fully reclaimed by the OS, not merely abandoned) and a fresh
                                      one takes over for the rest of the run. Some assets hang inside
                                      CUE4Parse's converter; without this one of them aborts the whole
                                      run. 0 waits forever (no worker process, converts inline). Raise
                                      this for content that's legitimately slow rather than stuck - e.g.
                                      a full-resolution Landscape actor can take several minutes to
                                      convert and is worth the wait.
                  --workers <n>       convert with n worker processes in parallel instead of one
                                      (default: one per logical core, capped to the number of packages
                                      actually being processed). Each worker mounts the paks itself, so
                                      workers start up concurrently - roughly one mount's worth of time,
                                      not n of them - then divide the actual conversion work, which is
                                      what dominates a long run.
                  --landscape-chunk <n>  export a Landscape actor's components in batches of n (default
                                      64) instead of merging all of them into one mesh. A large real
                                      course can have 1000+ components; merging them all into one mesh
                                      can run for many minutes before OutOfMemoryException. Produces
                                      n-sized chunk meshes instead of one welded one.
                  --landscape-maps    export a Landscape's heightmap and weightmaps at full course
                                      extent and skip the mesh. This is what rebuilding a real Unreal
                                      Landscape needs - and landscape grass only generates on a real
                                      Landscape, never on imported chunk meshes. Ignores
                                      --landscape-chunk: chunking is what makes the images useless
                                      here (each chunk's heightmap covers only its own components and
                                      records nothing about where they sat), and is unnecessary without
                                      the mesh, whose vertex buffers are the only thing that ran out of
                                      memory. Also writes landscape_info.json with the extent, section
                                      layout, draw scale and height encoding needed to import them.
                  --resume            skip packages already recorded as successful in <out>/.progress
                                      from an earlier run against this same --out - use after a crash,
                                      cancel, or power loss on a run that can take hours, so it continues
                                      instead of starting over. Packages that failed last time (including
                                      a worker timeout) are deliberately left out of .progress, so a
                                      --resume run always retries them. Without this flag .progress is
                                      always truncated and rewritten from scratch, even though it's
                                      always written.
                  --no-materials      skip material and texture export
                  --no-morphs         skip morph targets
                  --list              list matching meshes without exporting (parses packages)
                  --list-files        list matching mount paths straight from the index, no parsing
                                      and no mappings needed
                  --list-umaps        list every .umap as "[umap] <path>|<bytes>|<archive>|<size>" and
                                      exit, where the size is the package plus its payload siblings,
                                      given both exactly and human-readably. Needs
                                      no mappings and skips the auto-select sweep entirely, so it is
                                      cheap enough to run just to populate a level picker.
                  --umap <path>       restrict the run to this level and every package it references
                                      transitively (import tables, walked recursively) rather than
                                      every package in the paks - the way to extract one course
                                      instead of the whole install. A folder filter is not equivalent:
                                      a course's layer textures routinely live in unrelated content
                                      trees. Hard references only; assets a level resolves at runtime
                                      through soft paths are not visible and will be missing.
                  --census            tally export class names from package export maps. Needs no
                                      mappings and no deserialization, so it reports what a pak
                                      really holds even where --list silently finds nothing.
                  --census-class <C>  as --census, plus every path holding an export of class C
                  --raw               write matched packages' raw bytes (.uasset/.uexp/.ubulk)
                                      instead of converting them; useful when a package will not
                                      parse and the header needs inspecting by hand
                  --verbose           also report skipped packages
                  -h, --help          show this help

                notes:
                  Packages are kept by the type of their exports, not by filename, so USkeleton and
                  UPhysicsAsset assets sharing the SK_ prefix are filtered out automatically. Every
                  matching export in a package is written, not just the first.

                  No FBX / OBJ / USD / EXR / PSD writer exists in CUE4Parse: meshes come out as glb,
                  psk or uemodel, and animation cannot be written to glTF or FBX at all (psa/ueanim
                  only). glb does carry armature and skin weights.
                """);
        }
    }
}
