using System.ComponentModel;
using Microsoft.Win32;

namespace GolfzonExport;

/// <summary>
/// Single-window front end: point it at the paks, paste the AES key, pick an output folder, Run.
/// Everything is laid out in code rather than a designer file so the whole UI is reviewable in one
/// place and needs no .resx.
/// </summary>
public sealed class MainForm : Form
{
    private readonly TextBox _paks = new() { Width = 430 };
    private readonly TextBox _key = new() { Width = 430 };
    private readonly TextBox _out = new() { Width = 430 };
    private readonly TextBox _mappings = new() { Width = 430 };
    private readonly ComboBox _game = new() { Width = 160, DropDownStyle = ComboBoxStyle.DropDownList };
    // 0 = convert inline, no worker process, wait forever - matches the CLI's own --export-timeout 0.
    // Max 36000 (10h) is generous headroom, not a real expectation; the point is the box accepts
    // whatever a legitimately slow asset (a chunked Landscape, a big merged foliage StaticMesh) needs
    // rather than the 120s default silently killing and respawning the worker on it.
    private readonly NumericUpDown _exportTimeout = new() { Width = 100, Minimum = 0, Maximum = 36000, Value = 120 };
    // Pool size of worker processes for the export stages. Default (Environment.ProcessorCount) matches
    // leaving --workers off entirely on the CLI.
    private readonly ComboBox _workers = new() { Width = 100, DropDownStyle = ComboBoxStyle.DropDownList };

    // Which level to extract, repopulated whenever the paks folder changes. DropDownList (not editable)
    // because the value has to be an exact mount path for --umap to resolve it - a typo would silently
    // become "resolved to nothing" rather than anything useful. Items are UmapGroupHeader (one per pak)
    // each followed by its indented UmapEntry rows; the control stays 430 wide to line up with the other
    // inputs, but the open list is wider so that trailing detail is actually readable.
    private readonly ComboBox _umap = new()
    {
        Width = 430, DropDownWidth = 760, DropDownStyle = ComboBoxStyle.DropDownList,
    };
    private static readonly string AllLevelsItem = "(everything - no level filter)";
    private CancellationTokenSource? _umapScan;

    /// <summary>
    /// A pak-file divider in the level list. Not selectable - see <see cref="SkipUmapGroupHeaders"/> -
    /// so it can never end up as the run's <c>--umap</c> value.
    /// </summary>
    private sealed class UmapGroupHeader(string archive, int count)
    {
        public override string ToString() =>
            $"-- {(archive.Length > 0 ? archive : "loose files")}  ({count} level(s)) --";
    }

    // A level mount path restored from the registry that no scan has had the chance to apply yet. The
    // dropdown is populated asynchronously from whatever is in the paks folder, so a saved choice cannot
    // simply be assigned at startup - it has to wait for the scan that puts that level in the list, and
    // then be matched by path the same way a rescan preserves a live selection. Cleared once a scan has
    // completed, after which the control itself is the only source of truth.
    private string? _pendingUmap;

    // Last index the user actually landed on, so header-skipping can tell which way they were moving:
    // bumping forward unconditionally would make a header a wall that Up-arrow could never cross.
    private int _umapLastIndex;

    private readonly CheckBox _cLevel = new()
    {
        Text = "Level manifest (.level.json - actor placement + lighting, for the Unreal rebuild)",
        Checked = true, AutoSize = true,
    };
    private readonly CheckBox _cLandscape = new() { Text = "Landscapes (chunked mesh)", Checked = true, AutoSize = true };
    // Separate from the chunked mesh above, and on by default: these images are the only route to
    // landscape grass, since grass generates from a real Unreal Landscape's weightmaps and never from
    // imported chunk meshes. Costs seconds-to-minutes and no appreciable memory - no mesh is built.
    private readonly CheckBox _cLandscapeMaps = new()
    {
        Text = "Landscape maps (full-extent heightmap + weightmaps - needed for a real Landscape and grass)",
        Checked = true, AutoSize = true,
    };
    private readonly CheckBox _cMesh = new() { Text = "Meshes (glb + material sidecars + their textures)", Checked = true, AutoSize = true };
    private readonly CheckBox _cTex = new() { Text = "Textures (png)", Checked = true, AutoSize = true };
    // On by default and cheap: this game cooks no grass instances, so these parameters are the only
    // record of what the grass is, and the Unreal importer cannot build grass without them.
    private readonly CheckBox _cFoliage = new()
    {
        Text = "Foliage (FoliageType/GrassType .json - required for grass in Unreal)",
        Checked = true, AutoSize = true,
    };

    // Off by default, and deliberately last in the list: both need Blender installed and both re-process
    // everything the stages above them wrote.
    private readonly CheckBox _cMaterialize = new()
    {
        Text = "Materialize meshes with Blender (textured .glb copies in meshes_textured/)",
        AutoSize = true,
    };

    // Worth ticking even for the Unreal path, unlike the meshes above: a landscape chunk .glb carries a
    // material name and no textures at all, so the alternative is the importer reconstructing a terrain
    // material out of weightmaps. Doing it here instead means the terrain arrives already coloured by the
    // game's own course-wide baked texture.
    private readonly CheckBox _cMaterializeLandscape = new()
    {
        Text = "Materialize landscape with Blender (terrain-textured chunks in landscape_textured/)",
        AutoSize = true,
    };

    // Blank means auto-detect (PATH, then Program Files\Blender Foundation); see Pipeline.ResolveBlender.
    private readonly TextBox _blender = new() { Width = 420 };

    // Off by default since 2026-08-13, having been on: skipping Engine/** is mostly noise reduction
    // (editor meshes, VREditor gizmos, ControlRig shapes, Niagara and MediaPlate defaults - 24% of
    // packages on the dev copy), but courses do reference a few Engine assets for real, and a level
    // import that silently loses them is worse than a slower export. Measured on the U1Project
    // TestCourse_diamond run: Engine/Content/BasicShapes/Plane was one of 8 distinct meshes the level
    // needed and the only reason 3 of them came back "not found under --mesh-root". With --umap
    // narrowing the run to one level's closure anyway, the noise this used to save is largely already
    // filtered out. Tick it for a whole-install sweep, where the 24% is worth having back.
    private readonly CheckBox _cNoEngine = new()
    {
        Text = "Skip Unreal Engine default content (Engine/Content + Engine/Plugins)",
        Checked = false, AutoSize = true,
    };

    // Off by default: silently skipping packages because a stale .progress file happens to exist in the
    // chosen output folder from an unrelated earlier run would be a surprising way to lose data, so
    // resuming is something the user opts into deliberately, only once they know they're continuing a
    // specific interrupted run into that same folder.
    private readonly CheckBox _cResume = new()
    {
        Text = "Resume: skip packages already exported in a previous run to this output folder",
        AutoSize = true,
    };

    private readonly Button _run = new() { Text = "Run", Width = 110, Height = 30 };
    private readonly Button _cancel = new() { Text = "Cancel", Width = 110, Height = 30, Enabled = false };
    private readonly Button _openOut = new() { Text = "Open output", Width = 110, Height = 30 };
    private readonly TextBox _log = new()
    {
        Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
        Font = new Font(FontFamily.GenericMonospace, 8.25f), WordWrap = false,
        Dock = DockStyle.Fill, BackColor = Color.FromArgb(24, 24, 24), ForeColor = Color.Gainsboro,
    };

    private CancellationTokenSource? _cts;
    private readonly StreamWriter _logFile = new(
        Path.Combine(Pipeline.ScriptDirectory, "GolfzonExport.log"), append: false) { AutoFlush = true };

    public MainForm()
    {
        Text = "GolfzonExport";
        Width = 900;
        Height = 860;
        MinimumSize = new Size(760, 620);
        StartPosition = FormStartPosition.CenterScreen;

        // GAME_UE5_3 first/default: it is what the GolfzonVision2NX/U1Project paks (the ones actually
        // being extracted, with 5.3.2-0+UE5-U1Project-mine.usmap) need, and it matches the CLI's own
        // Options.Game and PipelineOptions.Game defaults, so the UI and a bare --pipeline run now agree.
        //
        // GAME_UE5_1 stays second because it is the right answer for the *other* client: ScreenGolf is
        // UE5.1, confirmed 2026-08-06 by bisecting --game against ScreenGolf.usmap, where UE5_3 misread
        // Nanite render data and texture platform data on every asset (IndexOutOfRangeException /
        // garbled FString lengths) while property tags kept parsing fine - the wrong version only
        // misaligns the *versioned* binary readers downstream of the property block, not unversioned
        // property deserialization itself, which is exactly why that looked like a usmap problem (mesh
        // probe score 5/8) rather than an engine-version one. So: extracting ScreenGolf means switching
        // this back to UE5_1, and a run whose meshes fail while property parsing looks healthy is the
        // symptom of having the wrong one selected.
        foreach (var g in new[] { "GAME_UE5_3", "GAME_UE5_1", "GAME_UE5_2", "GAME_UE5_4", "GAME_UE5_5", "GAME_UE4_27" })
            _game.Items.Add(g);
        _game.SelectedIndex = 0;

        // Default selection is the closest of {1, 2, 4} to the machine's own core count, matching what
        // leaving --workers off (Environment.ProcessorCount) would have picked anyway.
        foreach (var w in new[] { 1, 2, 4 }) _workers.Items.Add(w);
        _workers.SelectedIndex = Environment.ProcessorCount >= 4 ? 2 : Environment.ProcessorCount >= 2 ? 1 : 0;

        _key.Text = "0x6ED858B7D55A667A2A0A67DA893BFB53894E6B0426DBF77915DF81F3EE11FB72";
        _out.Text = Path.Combine(Pipeline.ScriptDirectory, "out_gui");
        // Pre-filled with the auto-pinned default (ScreenGolf.usmap when present, else whatever
        // FindMappings() falls back to) so the box shows the mapping that will actually be used;
        // clearing it or browsing to a different .usmap overrides that default for this run.
        _mappings.Text = Pipeline.FindMappings() ?? "";

        var inputs = new TableLayoutPanel
        {
            Dock = DockStyle.Top, AutoSize = true, ColumnCount = 3, Padding = new Padding(10),
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
        };
        inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        inputs.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        inputs.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

        // Folder only: --paks always resolves to a directory anyway (Pipeline.ResolvePaksDirectory
        // takes a single .pak's parent folder), and a folder of paks is by far the common case, so the
        // File... alternative that used to sit next to this was one extra button for the rare case.
        AddRow(inputs, "Pak file or folder", _paks, ("Folder...", () => BrowseFolder(_paks)));
        AddRow(inputs, "AES key", _key);
        AddRow(inputs, "Output folder", _out, ("Folder...", () => BrowseFolder(_out)));
        AddRow(inputs, "Mappings (.usmap)", _mappings,
               ("File...", () => BrowseFile(_mappings, "usmap files|*.usmap|All files|*.*")));
        AddRow(inputs, "Engine version", _game);
        AddRow(inputs, "Export timeout (s)", _exportTimeout);
        AddRow(inputs, "Worker processes", _workers);
        AddRow(inputs, "Level (.umap)", _umap, ("Refresh", () => _ = RefreshUmapsAsync()));
        AddRow(inputs, "Blender (optional)", _blender,
               ("File...", () => BrowseFile(_blender, "blender.exe|blender.exe|All files|*.*")));

        var steps = new GroupBox { Text = "Steps", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var stepFlow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        foreach (var c in new[] { _cLevel, _cLandscape, _cLandscapeMaps, _cMesh, _cTex, _cFoliage, _cMaterialize, _cMaterializeLandscape })
            stepFlow.Controls.Add(c);
        steps.Controls.Add(stepFlow);

        // Its own group rather than another line in "Steps": these change *what* gets exported or
        // re-exported, they are not stages to run, and mixing them into "Steps" reads as if they were
        // extra steps.
        var filters = new GroupBox { Text = "Options", Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10) };
        var filterFlow = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false };
        filterFlow.Controls.Add(_cNoEngine);
        filterFlow.Controls.Add(_cResume);
        filters.Controls.Add(filterFlow);

        var buttons = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, Padding = new Padding(10, 6, 10, 6) };
        buttons.Controls.AddRange([_run, _cancel, _openOut]);

        var logBox = new GroupBox { Text = "Log", Dock = DockStyle.Fill, Padding = new Padding(8) };
        logBox.Controls.Add(_log);

        var top = new Panel { Dock = DockStyle.Top, AutoSize = true };
        top.Controls.Add(buttons);
        top.Controls.Add(filters);
        top.Controls.Add(steps);
        top.Controls.Add(inputs);
        // reverse docking order so inputs land above steps above filters above buttons
        inputs.BringToFront();
        steps.BringToFront();
        filters.BringToFront();
        buttons.BringToFront();

        Controls.Add(logBox);
        Controls.Add(top);

        // Last, so it sweeps controls that are already parented - everything above this point.
        ApplyDarkTheme(this);

        _run.Click += async (_, _) => await RunAsync();
        _cancel.Click += (_, _) => _cts?.Cancel();
        _openOut.Click += (_, _) =>
        {
            var d = _out.Text;
            if (Directory.Exists(d))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(d) { UseShellExecute = true });
            else
                MessageBox.Show(this, "Output folder does not exist yet.", "GolfzonExport");
        };

        // Registry values, when present, override the auto-detected/hardcoded defaults set above -
        // last run's actual choices beat guesses. Loaded once here, then every path box saves itself
        // back on every edit so a run started right before a crash/power-loss still remembers.
        LoadSavedPaths();
        foreach (var box in new[] { _paks, _out, _mappings, _blender })
            box.TextChanged += (_, _) => SaveSavedPaths();
        // The level and the two Blender steps save on change for the same reason the path boxes do: the
        // alternative is saving on exit, which loses everything if the process is killed mid-run. The
        // level's handler is registered further down, after the header-skipping one, so that a bounce off
        // a group divider has already resolved to a real level before anything gets written.
        foreach (var box in new[] { _cMaterialize, _cMaterializeLandscape })
            box.CheckedChanged += (_, _) => SaveSavedPaths();

        // Scanning mounts every archive in the folder, so it must not fire per keystroke while someone
        // types a path by hand - only once they stop. Browsing to a folder sets the whole text at once
        // and still lands here, so that case is covered too.
        var umapDebounce = new System.Windows.Forms.Timer { Interval = 700 };
        umapDebounce.Tick += (_, _) => { umapDebounce.Stop(); _ = RefreshUmapsAsync(); };
        _paks.TextChanged += (_, _) => { umapDebounce.Stop(); umapDebounce.Start(); };

        _umap.SelectedIndexChanged += (_, _) => SkipUmapGroupHeaders();
        _umap.SelectedIndexChanged += (_, _) => SaveSavedPaths();

        ResetUmapItems();
        // Restored paths mean a paks folder is usually already present on startup - populate for it
        // rather than making the user hit Refresh before the dropdown has anything in it.
        if (!string.IsNullOrWhiteSpace(_paks.Text)) _ = RefreshUmapsAsync();

        Log("Ready. Pick a level, then Run; feed out/level + out/meshes to unreal_import_level.py.");
    }

    /// <summary>
    /// The window's palette. <see cref="Field"/> matches the near-black the log pane already used
    /// before the rest of the UI was themed, and is a shade darker than <see cref="Window"/> so every
    /// editable surface - inputs and log alike - reads as sunken against the frame around it.
    /// </summary>
    private static class Dark
    {
        public static readonly Color Window = Color.FromArgb(32, 32, 32);
        public static readonly Color Field = Color.FromArgb(24, 24, 24);
        public static readonly Color Button = Color.FromArgb(58, 58, 60);
        public static readonly Color ButtonOff = Color.FromArgb(42, 42, 44);
        public static readonly Color Border = Color.FromArgb(82, 82, 86);
        public static readonly Color Text = Color.Gainsboro;
        public static readonly Color TextOff = Color.FromArgb(120, 120, 124);
    }

    /// <summary>
    /// Recolours the control tree in place. Needed on top of
    /// <see cref="Application.SetColorMode"/>: that darkens what Windows draws (title bar, scroll bars,
    /// drop-down lists, system colours) but leaves WinForms' own control painting alone, so without
    /// this the fields and buttons stay light grey inside a dark frame.
    ///
    /// Buttons go FlatStyle.Flat because the classic 3D button chrome is drawn from a fixed light
    /// gradient that ignores BackColor entirely - flat is the only style that actually honours it.
    /// </summary>
    private static void ApplyDarkTheme(Control root)
    {
        switch (root)
        {
            case TextBox tb:
                tb.BackColor = Dark.Field;
                tb.ForeColor = Dark.Text;
                tb.BorderStyle = BorderStyle.FixedSingle;
                break;
            case ComboBox cb:
                cb.BackColor = Dark.Field;
                cb.ForeColor = Dark.Text;
                cb.FlatStyle = FlatStyle.Flat;
                break;
            case NumericUpDown num:
                num.BackColor = Dark.Field;
                num.ForeColor = Dark.Text;
                num.BorderStyle = BorderStyle.FixedSingle;
                break;
            case Button btn:
                btn.FlatStyle = FlatStyle.Flat;
                btn.FlatAppearance.BorderColor = Dark.Border;
                btn.UseVisualStyleBackColor = false;
                // A disabled flat button blends its fill towards the system 3D colours rather than
                // just dimming BackColor, which left Cancel - disabled whenever a run isn't in flight,
                // so most of the time - as a light grey slab among dark ones. Recolouring on
                // EnabledChanged is what keeps it dark while still reading as unavailable.
                void SyncButton()
                {
                    btn.BackColor = btn.Enabled ? Dark.Button : Dark.ButtonOff;
                    btn.ForeColor = btn.Enabled ? Dark.Text : Dark.TextOff;
                }
                btn.EnabledChanged += (_, _) => SyncButton();
                SyncButton();
                break;
            default:
                // Containers, labels, checkboxes and group boxes only need the two colours; a GroupBox
                // draws its frame from its ForeColor, so setting that themes the border along with the
                // caption.
                root.BackColor = Dark.Window;
                root.ForeColor = Dark.Text;
                break;
        }

        foreach (Control child in root.Controls) ApplyDarkTheme(child);

        // Anything parented later (a future row, a control added from an event handler) is themed on
        // arrival, so the theme cannot be defeated by ordering.
        root.ControlAdded += (_, e) => { if (e.Control != null) ApplyDarkTheme(e.Control); };
    }

    private static void AddRow(TableLayoutPanel t, string label, Control input,
                               params (string Text, Action OnClick)[] browse)
    {
        var row = t.RowCount++;
        t.Controls.Add(new Label { Text = label, AutoSize = true, Anchor = AnchorStyles.Left, Margin = new Padding(3, 7, 8, 3) }, 0, row);
        input.Anchor = AnchorStyles.Left | AnchorStyles.Right;
        t.Controls.Add(input, 1, row);

        var strip = new FlowLayoutPanel { AutoSize = true, Margin = new Padding(3, 2, 3, 2), WrapContents = false };
        foreach (var (text, onClick) in browse)
        {
            var b = new Button { Text = text, Width = 80, Margin = new Padding(2, 0, 2, 0) };
            b.Click += (_, _) => onClick();
            strip.Controls.Add(b);
        }
        t.Controls.Add(strip, 2, row);
    }

    /// <summary>The mount path of the picked level, or null when "(everything)" is selected.</summary>
    private string? SelectedUmapPath() => _umap.SelectedItem is UmapEntry u ? u.Path : null;

    private void ResetUmapItems()
    {
        _umap.Items.Clear();
        _umap.Items.Add(AllLevelsItem);
        _umap.SelectedIndex = 0;
        _umapLastIndex = 0;
    }

    /// <summary>
    /// Keeps the selection off the pak-file group headers, which are dividers rather than choices.
    /// WinForms has no non-selectable item, so landing on one is bounced to the neighbour in whichever
    /// direction the user was already moving - which is what makes arrow-keying straight through a
    /// header work in both directions instead of stalling on it.
    ///
    /// Every header has an entry directly after it, and a selectable item directly before it (the
    /// previous group's last entry, or the "(everything)" row at index 0 for the first header), so
    /// neither neighbour can be another header and one bounce is always enough.
    /// </summary>
    private void SkipUmapGroupHeaders()
    {
        var i = _umap.SelectedIndex;
        if (i >= 0 && _umap.Items[i] is UmapGroupHeader)
        {
            _umap.SelectedIndex = i < _umapLastIndex ? i - 1 : i + 1;
            return; // re-enters on the new index, which records _umapLastIndex below
        }
        _umapLastIndex = i;
    }

    /// <summary>
    /// Repopulates the level dropdown from the current paks folder, preserving the current selection if
    /// that same level still exists (so a Refresh, or an unrelated edit to the paks path that resolves
    /// to the same content, doesn't silently reset a deliberate choice back to "everything" - which
    /// would extract the whole install instead of the one course the user picked).
    /// </summary>
    private async Task RefreshUmapsAsync()
    {
        // A scan already in flight is now answering a stale question - cancel it so its results can't
        // land after this newer one's and repopulate the list with the previous folder's levels.
        _umapScan?.Cancel();
        _umapScan?.Dispose();
        var cts = new CancellationTokenSource();
        _umapScan = cts;

        // The live selection wins over a restored one: by the time a second scan runs, anything the user
        // picked is a newer answer than what the registry held at startup.
        var previous = SelectedUmapPath() ?? _pendingUmap;
        _umap.Enabled = false;
        try
        {
            var levels = await Pipeline.ListUmapsAsync(Collect(), cts.Token);
            if (cts.IsCancellationRequested || IsDisposed) return;

            _umap.Items.Clear();
            _umap.Items.Add(AllLevelsItem);

            // Grouped by the pak the level came from: a retail install mounts many archives, and which
            // one a course lives in is how you tell a real course apart from an Engine/ or DLC stub of
            // a similar name. Groups are ordered by pak name and levels by path inside each, so the
            // list is stable across scans rather than reshuffling with mount order.
            var groups = levels
                .GroupBy(l => l.Archive, StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase)
                .ToList();
            foreach (var g in groups)
            {
                var inGroup = g.OrderBy(l => l.Path, StringComparer.OrdinalIgnoreCase).ToList();
                _umap.Items.Add(new UmapGroupHeader(g.Key, inGroup.Count));
                foreach (var l in inGroup) _umap.Items.Add(l);
            }

            // Match on Path, not on the item itself: the entries are fresh objects every scan (and
            // their display text carries a size that can legitimately change between builds), so
            // reference or text equality would fail to restore a still-valid selection.
            var restored = previous == null
                ? null
                : levels.FirstOrDefault(l => string.Equals(l.Path, previous, StringComparison.OrdinalIgnoreCase));
            _umap.SelectedItem = restored ?? (object)AllLevelsItem;
            if (_umap.SelectedIndex < 0) _umap.SelectedIndex = 0;
            _umapLastIndex = _umap.SelectedIndex;
            if (previous != null && restored == null && _pendingUmap != null)
                Log($"note: last run's level ({_pendingUmap}) is not in this paks folder - "
                    + "the filter is back to \"everything\"");
            // Whether or not it matched: this scan was its chance, and leaving it set would re-apply a
            // stale choice to some later folder that happens to contain the same path.
            _pendingUmap = null;

            Log(levels.Count > 0
                ? $"found {levels.Count} level(s) across {groups.Count} pak(s)"
                : "no levels (.umap) found in the paks folder - check the path, AES key and engine version");
        }
        catch (Exception e)
        {
            Log($"note: could not list levels: {e.GetType().Name}: {e.Message}");
        }
        finally
        {
            if (!IsDisposed && ReferenceEquals(_umapScan, cts)) _umap.Enabled = true;
        }
    }

    // HKCU, not HKLM: these are one user's local file picks, need no elevation to read or write, and
    // have no reason to be shared across accounts on the same machine.
    private const string RegistryKeyPath = @"Software\GolfzonExport";

    private void LoadSavedPaths()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryKeyPath);
            if (key == null) return; // first run ever - keep the auto-detected/hardcoded defaults

            void Restore(TextBox box, string name)
            {
                if (key.GetValue(name) is string s && !string.IsNullOrWhiteSpace(s)) box.Text = s;
            }
            Restore(_paks, "Paks");
            Restore(_out, "Output");
            Restore(_mappings, "Mappings");
            Restore(_blender, "Blender");

            // Not applied to the control here - see _pendingUmap for why it has to wait for a scan.
            if (key.GetValue("Umap") is string umap && !string.IsNullOrWhiteSpace(umap))
                _pendingUmap = umap;

            // Anything absent stays at the field initialiser's value, so a registry written by an older
            // build (no Materialize keys) still opens with both steps off rather than throwing.
            void RestoreCheck(CheckBox box, string name)
            {
                if (key.GetValue(name) is string s && bool.TryParse(s, out var on)) box.Checked = on;
            }
            RestoreCheck(_cMaterialize, "Materialize");
            RestoreCheck(_cMaterializeLandscape, "MaterializeLandscape");
        }
        catch (Exception e)
        {
            // Never block the UI over a preferences read - worst case it just falls back to the
            // defaults already set before this ran.
            Log($"note: could not read saved paths from the registry: {e.Message}");
        }
    }

    private void SaveSavedPaths()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryKeyPath);
            key.SetValue("Paks", _paks.Text.Trim());
            key.SetValue("Output", _out.Text.Trim());
            key.SetValue("Mappings", _mappings.Text.Trim());
            key.SetValue("Blender", _blender.Text.Trim());
            // The mount path, not the display text, and not the index: display text carries a level count
            // that changes between builds, and an index means nothing once the folder's contents change.
            // An empty string is a real answer here - it means "(everything)" was deliberately chosen.
            //
            // Written from _pendingUmap until a scan has run, so opening and closing the window before the
            // scan finishes does not wipe the saved level.
            key.SetValue("Umap", SelectedUmapPath() ?? _pendingUmap ?? "");
            key.SetValue("Materialize", _cMaterialize.Checked.ToString());
            key.SetValue("MaterializeLandscape", _cMaterializeLandscape.Checked.ToString());
        }
        catch (Exception e)
        {
            Log($"note: could not save paths to the registry: {e.Message}");
        }
    }

    private void BrowseFolder(TextBox target)
    {
        using var fbd = new FolderBrowserDialog { ShowNewFolderButton = true };
        // Seed from whatever is typed: the existing folder itself, or the parent when the box holds a
        // file path (handy right after picking a .pak).
        var current = target.Text.Trim();
        if (Directory.Exists(current)) fbd.InitialDirectory = current;
        else if (File.Exists(current)) fbd.InitialDirectory = Path.GetDirectoryName(current) ?? "";
        if (fbd.ShowDialog(this) == DialogResult.OK) target.Text = fbd.SelectedPath;
    }

    private void BrowseFile(TextBox target, string filter)
    {
        using var ofd = new OpenFileDialog { Filter = filter };
        if (File.Exists(target.Text)) ofd.FileName = target.Text;
        if (ofd.ShowDialog(this) == DialogResult.OK) target.Text = ofd.FileName;
    }

    private PipelineOptions Collect() => new()
    {
        Paks = _paks.Text.Trim(),
        AesKey = _key.Text.Trim(),
        OutputDirectory = _out.Text.Trim(),
        Game = (string)(_game.SelectedItem ?? "GAME_UE5_3"),
        // Whatever is typed/browsed wins; an empty box falls back to the auto-pinned default exactly
        // like leaving --mappings off on the CLI does.
        Mappings = string.IsNullOrWhiteSpace(_mappings.Text) ? Pipeline.FindMappings() : _mappings.Text.Trim(),
        MappingsDir = Pipeline.FindMappingsDir(),
        Excludes = _cNoEngine.Checked ? ["Engine/**"] : [],
        Resume = _cResume.Checked,
        ExportTimeoutSeconds = (int)_exportTimeout.Value,
        Workers = (int)(_workers.SelectedItem ?? 0),
        // Only the entry's Path may reach --umap: the item's display text also carries the size and
        // pak name, and the "(everything ...)" sentinel is a UI affordance rather than a mount path -
        // either would resolve to nothing and fail the run.
        Umap = SelectedUmapPath(),
        Level = _cLevel.Checked,
        Landscapes = _cLandscape.Checked,
        LandscapeMaps = _cLandscapeMaps.Checked,
        Meshes = _cMesh.Checked,
        Textures = _cTex.Checked,
        Foliage = _cFoliage.Checked,
        Materialize = _cMaterialize.Checked,
        MaterializeLandscape = _cMaterializeLandscape.Checked,
        BlenderExe = string.IsNullOrWhiteSpace(_blender.Text) ? null : _blender.Text.Trim(),
    };

    private async Task RunAsync()
    {
        var opts = Collect();
        var errors = Pipeline.Validate(opts);
        if (errors.Count > 0)
        {
            MessageBox.Show(this, string.Join(Environment.NewLine, errors), "Check the inputs",
                            MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        _log.Clear();
        _run.Enabled = false;
        _cancel.Enabled = true;
        _cts = new CancellationTokenSource();
        try
        {
            var ok = await Pipeline.RunAsync(opts, Log, _cts.Token);
            Log(ok ? "--- finished ---" : "--- stopped ---");
        }
        catch (Exception ex)
        {
            Log($"error: {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            _run.Enabled = true;
            _cancel.Enabled = false;
            _cts.Dispose();
            _cts = null;
        }
    }

    private void Log(string line)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { try { BeginInvoke(() => Log(line)); } catch (InvalidAsynchronousStateException) { } return; }
        // Mirrors TeeTextWriter's CLI-side stamping: a run can span hours and the log file can be
        // copied/emailed away from its own timestamp, so the wall clock needs to live in the text
        // itself. Blank separator lines from Pipeline.RunAsync stay bare, same as the CLI path.
        var stamped = line.Length == 0 ? line : $"[{DateTime.Now:HH:mm:ss.fff}] {line}";
        _log.AppendText(stamped + Environment.NewLine);
        _logFile.WriteLine(stamped);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) _logFile.Dispose();
        base.Dispose(disposing);
    }
}

