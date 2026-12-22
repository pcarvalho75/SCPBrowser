using System.Globalization;
using System.IO;
using System.Reflection;
using System.Windows.Threading;
using Microsoft.Data.Sqlite;
using SCPBrowser;
using SCPBrowser.Models;
using SCPBrowser.Services;

namespace HeadlessEmbed;

/// <summary>
/// Writes the Explorer's PCA/UMAP embedding of a project to a CSV file, computed by the application itself, with no
/// visible window.
///
/// The project is opened by the application's own main window, created hidden, through the same actions a scripted run
/// uses (open the project, show the Explorer, UMAP view): the import routing, negative controls, filter stages, legend
/// state, confidence threshold, HVP selection, plate names and embedding settings are all the application's, so nothing
/// here can drift from what the Explorer shows. The coordinates written are the ones the Explorer stored. The window opens
/// a private copy of project.db (its imports linked, not copied), so the project is never modified, also not by the
/// per-run overrides below, which are written into that copy before it is opened.
///
/// Usage:
///   HeadlessEmbed &lt;projectDir&gt; [out.csv] [options]
///
///   The CSV's cell_type is the label the Explorer shows: at the project's confidence thresholds, with Undetermined for a
///   cell below them. An option that does not exist, or a value that cannot be read, ends the run before anything is done.
///
///   --no-batch-correction        turn ComBat off (otherwise the project setting is used)
///   --engine uwot|legacy         UMAP engine          --min-dist X   --spread X   --nn N
///   --pca N   --pcs N            PCA components / PCs fed to UMAP
///   --min-detect P               detection floor in percent of cells
///   --smooth K   --smooth-steps S   --depth on|off   --guided on|off
///   --keep-markers               recompute the Explorer's embedding from its own inputs with the key-marker proteins
///                                protected from the detection floor
///   --new-project-defaults       open the copy with the embedding settings a new project starts with, in place of the
///                                project's own (the options above still apply on top)
///   --pca-out FILE               also write the stored PCA scores: one row per cell, every component, in the CSV's order
///   --settings-out FILE          also write every embedding setting the run used, as JSON, with the UMAP engine that ran
///   --sweep                      fit a grid of UMAP settings from the Explorer's PCA; out.csv's folder receives one file
///                                each, named by the engine asked for (and the one that ran, when it fell back), and
///                                sweep_manifest.json, which records every fit; a fit that fails makes the exit code 3
///                                repeat runs keep earlier layouts and write the new CSVs in a separate subfolder
///   The search engine of each import (Orion or DIA-NN, with its version, from the project's import records) is printed,
///   and recorded in the --settings-out file and the sweep manifest.
///   --ui-roundtrip               self-test of the dimensionality-reduction dialog wiring (no project needed)
/// </summary>
internal static class Program
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            var paths = CheckArguments(args);
            if (args.Contains("--ui-roundtrip")) return UiRoundTrip();

            if (paths.Count == 0)
                throw new ArgumentException("Give the project folder as the first argument.");
            string projectDir = paths[0];
            string outCsv = paths.Count > 1 ? paths[1] : Path.Combine(projectDir, "embedding.csv");
            string dbPath = Path.Combine(projectDir, "project.db");
            if (!File.Exists(dbPath)) throw new FileNotFoundException("project.db not found", dbPath);

            // The application's resources, and every message it raises recorded instead of shown.
            var app = new App();
            app.InitializeComponent();
            AppMessageBox.Unattended = true;
            AppMessageBox.Recorded += m => Console.WriteLine($"message        : {m.Caption}: {m.Text.Replace('\n', ' ').Replace('\r', ' ')}");

            int code = 1;
            var frame = new DispatcherFrame();
            Dispatcher.CurrentDispatcher.InvokeAsync(async () =>
            {
                try { code = await RunAsync(args, projectDir, outCsv, dbPath); }
                catch (Exception ex) { Console.Error.WriteLine("FAILED: " + ex); code = 1; }
                finally { frame.Continue = false; }
            });
            Dispatcher.PushFrame(frame);
            return code;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("FAILED: " + ex);
            return 1;
        }
    }

    private static readonly string[] Switches =
        ["--no-batch-correction", "--keep-markers", "--new-project-defaults", "--sweep", "--ui-roundtrip"];

    /// <summary>The options that take a value: what the value must be, and whether a text is one.</summary>
    private static readonly Dictionary<string, (string Expected, Func<string, bool> Reads)> ValueOptions = new(StringComparer.Ordinal)
    {
        ["--engine"] = ("uwot or legacy", v => Is(v, "uwot", "legacy")),
        ["--depth"] = ("on or off", v => Is(v, "on", "off")),
        ["--guided"] = ("on or off", v => Is(v, "on", "off")),
        ["--min-dist"] = ("a number, with a decimal point", IsNumber),
        ["--spread"] = ("a number, with a decimal point", IsNumber),
        ["--min-detect"] = ("a percentage from 0 to 100", v => IsNumber(v) && double.Parse(v, NumberStyles.Float, Inv) is >= 0 and <= 100),
        ["--nn"] = ("a whole number above 0", v => IsCount(v, 1)),
        ["--pca"] = ("a whole number above 0", v => IsCount(v, 1)),
        ["--pcs"] = ("a whole number above 0", v => IsCount(v, 1)),
        ["--smooth"] = ("a whole number, 0 for none", v => IsCount(v, 0)),
        ["--smooth-steps"] = ("a whole number, 0 for none", v => IsCount(v, 0)),
        ["--pca-out"] = ("a file", v => v.Length > 0),
        ["--settings-out"] = ("a file", v => v.Length > 0),
    };

    private static bool Is(string value, params string[] words) => words.Contains(value, StringComparer.OrdinalIgnoreCase);
    private static bool IsNumber(string value) => double.TryParse(value, NumberStyles.Float, Inv, out double v) && double.IsFinite(v);
    private static bool IsCount(string value, int least) => int.TryParse(value, NumberStyles.Integer, Inv, out int v) && v >= least;

    /// <summary>
    /// The project folder and the CSV among <paramref name="args"/>. Throws for an option that does not exist, one given
    /// twice, one without its value, a value that cannot be read, and a third path: a figure must never be made with other
    /// settings than the command says.
    /// </summary>
    internal static List<string> CheckArguments(string[] args)
    {
        var paths = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (!arg.StartsWith("--", StringComparison.Ordinal))
            {
                paths.Add(arg);
                if (paths.Count > 2)
                    throw new ArgumentException($"\"{arg}\" is one path too many: give the project folder and the CSV to write.");
                continue;
            }
            bool takesValue = ValueOptions.TryGetValue(arg, out var option);
            if (!takesValue && !Switches.Contains(arg))
                throw new ArgumentException($"There is no option {arg}. The options are {string.Join(", ", Switches.Concat(ValueOptions.Keys))}.");
            if (!seen.Add(arg))
                throw new ArgumentException($"{arg} is given twice.");
            if (!takesValue)
                continue;
            if (i + 1 == args.Length || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{arg} needs a value: {option.Expected}.");
            if (!option.Reads(args[++i]))
                throw new ArgumentException($"{arg} {args[i]}: the value must be {option.Expected}.");
        }
        return paths;
    }

    private static async Task<int> RunAsync(string[] args, string projectDir, string outCsv, string dbPath)
    {
        string work = Path.Combine(Path.GetTempPath(), "HeadlessEmbed", Guid.NewGuid().ToString("N"));
        MainWindow window = null;
        try
        {
            // Inside the cleanup scope, so a copy that fails part way leaves no folder behind.
            string copy = PrivateCopy(projectDir, work);
            var imports = (await new ParquetDataService(copy).GetImportRecordsAsync())
                .Select(record => new ImportedResult(record.FileName, record.Engine, record.EngineVersion)).ToList();
            SqliteConnection.ClearAllPools();
            // ---- settings, exactly as the application persists them, then per-run overrides into the copy ----------
            var settings = args.Contains("--new-project-defaults")
                ? DimensionReductionSettings.NewProjectDefaults()
                : await DimensionReductionSettings.LoadAsync(new ProjectDatabaseService(copy));
            if (args.Contains("--no-batch-correction")) settings.ApplyBatchCorrection = false;
            string engine = OptStr(args, "--engine", null);
            if (engine != null)
                settings.UmapEngine = engine.Equals("legacy", StringComparison.OrdinalIgnoreCase)
                    ? UmapEngineKind.Legacy : UmapEngineKind.Uwot;
            settings.UmapMinDist = OptDouble(args, "--min-dist", settings.UmapMinDist);
            settings.UmapSpread = OptDouble(args, "--spread", settings.UmapSpread);
            settings.UmapNeighbors = OptInt(args, "--nn", settings.UmapNeighbors);
            settings.NumPcaComponents = OptInt(args, "--pca", settings.NumPcaComponents);
            settings.NumPcsForUmap = Math.Min(OptInt(args, "--pcs", settings.NumPcsForUmap), settings.NumPcaComponents);
            settings.MinDetectionRate = OptDouble(args, "--min-detect", settings.MinDetectionRate * 100) / 100.0;
            settings.SmoothingNeighbors = OptInt(args, "--smooth", settings.SmoothingNeighbors);
            settings.SmoothingSteps = OptInt(args, "--smooth-steps", settings.SmoothingSteps);
            string guided = OptStr(args, "--guided", null);
            if (guided != null) settings.UseGuidedEmbedding = guided.Equals("on", StringComparison.OrdinalIgnoreCase);
            string depth = OptStr(args, "--depth", null);
            if (depth != null) settings.RegressDepth = depth.Equals("on", StringComparison.OrdinalIgnoreCase);
            await settings.SaveAsync(new ProjectDatabaseService(copy));
            SqliteConnection.ClearAllPools();

            Console.WriteLine($"project        : {projectDir}");
            foreach (var import in imports)
                Console.WriteLine($"search engine  : {import.Engine}{(import.EngineVersion is string v ? " " + v : "")} ({import.File})");
            Console.WriteLine($"settings       : engine={settings.UmapEngine} minDist={settings.UmapMinDist.ToString(Inv)} " +
                              $"spread={settings.UmapSpread.ToString(Inv)} nn={settings.UmapNeighbors} seed={settings.UmapSeed} " +
                              $"pca={settings.NumPcaComponents}/{settings.NumPcsForUmap} floor={settings.MinDetectionRate.ToString("P0", Inv)} " +
                              $"norm={settings.Normalization} missing={settings.MissingValues} depth={settings.RegressDepth} " +
                              $"smooth={settings.SmoothingNeighbors}x{settings.SmoothingSteps} combat={settings.ApplyBatchCorrection} " +
                              $"hvp={settings.UseHvpFilter} observedScaling={settings.ScaleOnObservedValues} observedCombat={settings.CombatOnObservedValues} measuredSteps={settings.AllStepsOnMeasuredValues}");
            // ---- the application: open, show the Explorer, UMAP view, as a user (or a script) does -----------------
            window = MainWindow.CreateHidden();
            var host = (IScriptHost)window;
            host.BeginScript();
            await host.RunActionAsync(new ScriptAction { Do = "open", Project = copy });
            await host.RunActionAsync(new ScriptAction { Do = "showTab", Tab = "Explorer" });
            await host.RunActionAsync(new ScriptAction { Do = "setView", Mode = "UMAP" });

            var (stored, data) = StoredEmbedding(window);
            var meta = LoadRunMetadata(copy, ShownCellTypes(window));
            if (args.Contains("--keep-markers"))
            {
                // The Explorer's own inputs, with the key-marker proteins protected from the detection floor.
                var options = stored.Options;
                options.AlwaysKeepProteins = await EmbeddingEngine.KeyMarkerGenesAsync(new SCPBrowser.Services.ProjectDatabaseService(copy));
                var kept = new EmbeddingEngine(options, stored.HvpProteinIds, stored.HideUnselected);
                kept.ComputePca(data);
                kept.ComputeUmap(data);
                stored = kept;
            }

            // The settings the run used, written once the embedding has said which UMAP engine actually ran.
            if (OptStr(args, "--settings-out", null) is string settingsOut)
            {
                var written = System.Text.Json.JsonSerializer.SerializeToNode(settings, JsonOptions)!.AsObject();
                written["UmapEngineUsed"] = stored.UmapEngineUsed;
                written["UmapEngineWarning"] = stored.UmapEngineWarning;
                written["Imports"] = System.Text.Json.JsonSerializer.SerializeToNode(imports, JsonOptions);
                File.WriteAllText(settingsOut, written.ToJsonString(JsonOptions));
            }

            if (args.Contains("--sweep"))
            {
                var sweepRuns = stored.DimRedRawFiles;
                var options = stored.Options;
                var common = options.DimRedSettings ?? settings;
                return Sweep(Path.GetDirectoryName(Path.GetFullPath(outCsv)), common,
                    (engine, md, sp, nn) =>
                    {
                        // The engine copies its settings when it is made, so each fit gets its own engine over the shared PCA.
                        var fs = common.Clone();
                        fs.UmapEngine = engine; fs.UmapMinDist = md; fs.UmapSpread = sp; fs.UmapNeighbors = nn;
                        options.DimRedSettings = fs;
                        var fit = EmbeddingEngine.ContinueFrom(stored, options);
                        fit.ComputeUmap(data);
                        return (fit.UmapResult, fit.UmapEngineUsed, fit.UmapEngineWarning,
                            fit.UmapResult == null ? fit.EmbeddingFailure(true) ?? "UMAP gave no layout" : null);
                    },
                    (path, e) => WriteCsv(path, sweepRuns, e, data, meta),
                    sweepRuns?.Count, stored.PcaResult?.Scores.GetLength(1), imports);
            }

            var umap = stored.UmapResult
                       ?? throw new InvalidOperationException("UMAP returned null: " + (stored.EmbeddingFailure(true) ?? "cohort too small or PCA failed") + ".");
            var used = stored.DimRedRawFiles;

            Console.WriteLine();
            Console.WriteLine("--- diagnostics reported by the application itself ---");
            Console.WriteLine($"cells in embedding    : {stored.EmbeddingCohortSize}");
            Console.WriteLine($"proteins in embedding : {stored.EmbeddingProteinCount}");
            Console.WriteLine($"HVPs ranked on cells  : {stored.HvpRankedOnCells}");
            Console.WriteLine($"dropped below floor   : {stored.CoverageFloorDropped}");
            Console.WriteLine($"markers rescued       : {stored.MarkersRescued}");
            Console.WriteLine($"missing rate          : {stored.LastMissingRate.ToString("P1", Inv)}");
            Console.WriteLine($"depth regressed       : {stored.DepthRegressed}");
            Console.WriteLine($"kNN smoothing k       : {stored.SmoothingApplied}");
            Console.WriteLine($"PC vs depth |rho|     : {stored.DepthPcCorrelation.ToString("F3", Inv)}");
            Console.WriteLine($"UMAP engine used      : {stored.UmapEngineUsed}");
            Console.WriteLine($"guided embedding      : {settings.UseGuidedEmbedding} (weight {settings.GuidedWeight.ToString(Inv)})");
            Console.WriteLine($"label purity (PCA)    : {stored.LabelPurity?.ToString("F3", Inv) ?? "n/a"}");
            foreach (var (w, msg) in new[] { ("CoverageFloorWarning", stored.CoverageFloorWarning),
                                             ("BatchCorrectionWarning", stored.BatchCorrectionWarning),
                                             ("UmapEngineWarning", stored.UmapEngineWarning) })
            {
                if (!string.IsNullOrEmpty(msg)) Console.WriteLine($"{w,-22}: {msg}");
            }

            WriteCsv(outCsv, used, umap, data, meta);
            Console.WriteLine($"\nwrote {used.Count} rows to {outCsv}");
            if (OptStr(args, "--pca-out", null) is string pcaOut)
            {
                WritePcaCsv(pcaOut, used, stored.PcaResult);
                Console.WriteLine($"wrote the PCA scores of {used.Count} cells to {pcaOut}");
            }
            return 0;
        }
        finally
        {
            ((IScriptHost)window)?.Close();
            SqliteConnection.ClearAllPools();
            try { Directory.Delete(work, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>
    /// The embedding the Explorer stored and the data it was computed from, read from the window's Explorer: what a user
    /// sees, not a second computation.
    /// </summary>
    public static (EmbeddingEngine Embedding, ProteomicsData Data) StoredEmbedding(MainWindow window)
    {
        var explorer = (PeptideTicControl)GetField(window, "PeptideTicTab");
        var plot = (ScatterPlotControl)GetField(explorer, "ScatterPlot");
        var embedding = (EmbeddingEngine)GetField(plot, "_embedding")
                        ?? throw new InvalidOperationException("The Explorer holds no embedding.");
        var data = (ProteomicsData)GetField(explorer, "_currentData")
                   ?? throw new InvalidOperationException("The Explorer holds no data.");
        return (embedding, data);
    }

    /// <summary>
    /// The cell type the Explorer shows for each run: the stored labels at the project's confidence thresholds, marked or
    /// Undetermined as on screen. Empty when it shows none.
    /// </summary>
    public static IReadOnlyDictionary<string, string> ShownCellTypes(MainWindow window) =>
        (((PeptideTicControl)GetField(window, "PeptideTicTab")).GetCellTypePredictions() ?? new Dictionary<string, CellTypePredictionResult>())
        .Where(p => !string.IsNullOrEmpty(p.Value?.TopCellType))
        .ToDictionary(p => p.Key, p => p.Value.TopCellType, StringComparer.Ordinal);

    /// <summary>
    /// project.db copied into <paramref name="work"/> with SQLite's online backup, which takes a consistent snapshot also
    /// while the application writes to the project (a plain file copy can miss what its journal holds), the project
    /// opened read-only; with an imports folder whose files are hard links to the project's (copies when a link cannot
    /// be made), so the application opens it as it opens the project itself.
    /// </summary>
    private static string PrivateCopy(string projectDir, string work)
    {
        Directory.CreateDirectory(work);
        string copy = Path.Combine(work, "project.db");
        ProjectBackupService.BackupSqliteDatabase(Path.Combine(projectDir, "project.db"), copy, readOnlySource: true);
        string imports = Path.Combine(projectDir, "imports");
        if (Directory.Exists(imports))
        {
            string linked = Path.Combine(work, "imports");
            Directory.CreateDirectory(linked);
            foreach (string file in Directory.GetFiles(imports))
            {
                string target = Path.Combine(linked, Path.GetFileName(file));
                if (!CreateHardLink(target, file, IntPtr.Zero))
                    File.Copy(file, target);
            }
        }
        return copy;
    }

    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLink(string newFileName, string existingFileName, IntPtr securityAttributes);

    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    /// <summary>An import of the project: its file and the search engine that made it, with the engine's version when recorded.</summary>
    internal sealed record ImportedResult(string File, string Engine, string EngineVersion);

    /// <summary>One fit of a sweep: what was asked, the engine that ran, the file it gave (null when it failed) and why not.</summary>
    internal sealed record SweepFit(string RequestedEngine, string EngineUsed, bool FellBack, double MinDist, double Spread,
        int Neighbors, int? EffectiveNeighbors, double? EffectiveMinDist, double? EffectiveSpread,
        string File, string Warning, string Failure);

    /// <summary>
    /// Fits a grid of UMAP settings, each through <paramref name="fit"/> (the application's ComputeUmap over the
    /// Explorer's PCA), so the only thing that varies between output files is the UMAP layout itself. A file is named by
    /// the engine asked for and, when uwot could not run and the legacy engine ran instead, by that too. Every fit, its
    /// effective parameters, the engine that ran, its warning or its failure, goes into sweep_manifest.json, written also
    /// when fits fail, with the project's imports and the search engine of each (<paramref name="imports"/>). Returns 0 when
    /// every fit gave its file, 3 when any did not.
    /// </summary>
    private static int Sweep(string dir, DimensionReductionSettings common,
        Func<UmapEngineKind, double, double, int, (float[][] Layout, string EngineUsed, string Warning, string Failure)> fit,
        Action<string, float[][]> write, int? cohortCells, int? availablePcaComponents, IReadOnlyList<ImportedResult> imports)
    {
        Directory.CreateDirectory(dir);
        // A second sweep must not replace this run's files or manifest while it writes.
        using var outputLock = new FileStream(Path.Combine(dir, ".sweep-write.lock"), FileMode.CreateNew,
            FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        var requests = SweepRequests().ToList();
        string manifestPath = Path.Combine(dir, SweepManifestName);

        // The manifest identifies the current run. Keep previous layouts available at their original paths.
        bool hasPreviousRun = File.Exists(manifestPath) || requests.Any(request =>
            File.Exists(Path.Combine(dir, SweepFileName(request.Engine, null, request.MinDist, request.Spread, request.Neighbors))) ||
            (request.Engine == UmapEngineKind.Uwot &&
             File.Exists(Path.Combine(dir, SweepFileName(request.Engine, "legacy", request.MinDist, request.Spread, request.Neighbors)))));
        string outputDir = hasPreviousRun ? Path.Combine(dir, "sweep-" + Guid.NewGuid().ToString("N")) : dir;
        Directory.CreateDirectory(outputDir);
        var fits = new List<SweepFit>();
        void Fit(UmapEngineKind engine, double md, double sp, int nn)
        {
            float[][] layout = null;
            string used = null, warning = null, failure = null, file = null;
            int? effectiveNeighbors = null;
            double? effectiveMinDist = null, effectiveSpread = null;
            try
            {
                (layout, used, warning, failure) = fit(engine, md, sp, nn);
                bool ranUwot = used?.StartsWith("uwot", StringComparison.OrdinalIgnoreCase) == true;
                bool ranLegacy = used?.StartsWith("legacy", StringComparison.OrdinalIgnoreCase) == true;
                if (layout == null || layout.Length == 0)
                    failure ??= "UMAP gave no layout";
                else if ((!ranUwot && !ranLegacy) || (engine == UmapEngineKind.Legacy && !ranLegacy))
                    failure ??= "UMAP did not identify the engine that made the layout";
                else if ((cohortCells.HasValue && layout.Length != cohortCells.Value) ||
                         layout.Any(row => row == null || row.Length != 2 || !float.IsFinite(row[0]) || !float.IsFinite(row[1])))
                    failure ??= "UMAP gave invalid coordinates or a different number of rows than the cohort";
                else if (failure == null)
                {
                    // ComputeUmap limits k to the number of other cells. The sweep's min_dist and spread
                    // are within uwot's supported bounds, and the legacy engine does not use them.
                    effectiveNeighbors = Math.Min(nn, layout.Length - 1);
                    if (ranUwot)
                    {
                        effectiveMinDist = md;
                        effectiveSpread = sp;
                    }
                    string path = Path.Combine(outputDir, SweepFileName(engine, used, md, sp, nn));
                    WriteAtomically(path, temp => write(temp, layout));
                    file = Path.GetRelativePath(dir, path).Replace(Path.DirectorySeparatorChar, '/');
                }
            }
            catch (Exception ex)
            {
                failure = ex.GetBaseException().Message;
                file = null;
            }
            if (failure != null)
                Console.WriteLine($"sweep failed   : {SweepFileName(engine, engine.ToString(), md, sp, nn)}: {failure}");
            fits.Add(new SweepFit(engine.ToString(), used, FellBack(engine, used), md, sp, nn,
                effectiveNeighbors, effectiveMinDist, effectiveSpread, file, warning, failure));
        }
        foreach (var (engine, minDist, spread, neighbors) in requests)
            Fit(engine, minDist, spread, neighbors);

        int written = fits.Count(f => f.File != null);
        int fellBack = fits.Count(f => f.FellBack);
        WriteAtomically(manifestPath, temp => File.WriteAllText(temp, System.Text.Json.JsonSerializer.Serialize(new
        {
            requested = fits.Count,
            written,
            failed = fits.Count - written,
            fellBack,
            imports,
            seed = common.UmapSeed,
            pcsForUmap = common.NumPcsForUmap,
            pcaComponents = common.NumPcaComponents,
            cohortCells,
            availablePcaComponents,
            effectivePcsForUmap = availablePcaComponents is int available
                ? Math.Min(common.NumPcsForUmap, available)
                : (int?)null,
            fits,
        }, JsonOptions)));
        Console.WriteLine($"sweep          : wrote {written} of {fits.Count} embeddings to {outputDir}" +
                          (fellBack > 0 ? $"; {fellBack} fell back to the legacy engine" : "") + $"; manifest {manifestPath}");
        return written == fits.Count ? 0 : 3;
    }

    private static IEnumerable<(UmapEngineKind Engine, double MinDist, double Spread, int Neighbors)> SweepRequests()
    {
        foreach (int neighbors in new[] { 10, 15, 30, 50 })
        {
            yield return (UmapEngineKind.Legacy, 0, 1, neighbors);
            foreach (double minDist in new[] { 0.1, 0.25, 0.4, 0.6, 0.8 })
                foreach (double spread in new[] { 1.0, 1.5, 2.5 })
                    if (minDist < spread)
                        yield return (UmapEngineKind.Uwot, minDist, spread, neighbors);
        }
    }

    private static void WriteAtomically(string path, Action<string> write)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            write(temp);
            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>The manifest of the latest completed sweep, with paths relative to its directory.</summary>
    internal const string SweepManifestName = "sweep_manifest.json";

    /// <summary>True when uwot was asked for and the legacy engine ran.</summary>
    private static bool FellBack(UmapEngineKind requested, string engineUsed) =>
        requested == UmapEngineKind.Uwot && engineUsed != null && engineUsed.StartsWith("legacy", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The file of one fit: the engine asked for and its parameters, and "_ran_legacy" when uwot was asked for and the
    /// legacy engine ran, so a file never claims a layout another engine made.
    /// </summary>
    internal static string SweepFileName(UmapEngineKind requested, string engineUsed, double md, double sp, int nn)
    {
        string name = requested == UmapEngineKind.Legacy
            ? string.Format(Inv, "legacy_nn{0}", nn)
            : string.Format(Inv, "uwot_md{0}_sp{1}_nn{2}", md, sp, nn);
        return name + (FellBack(requested, engineUsed) ? "_ran_legacy" : "") + ".csv";
    }

    /// <summary>
    /// Builds the Explorer control off-screen and checks that every dimensionality-reduction setting survives the
    /// trip settings -> dialog -> settings. A field that is not written to the dialog, or not read back from it, is
    /// silently reset on the next Apply; that bug shipped once for the detection floor and the smoothing fields.
    /// </summary>
    private static int UiRoundTrip()
    {
        var app = new App();
        app.InitializeComponent();                         // application resources the control's XAML refers to
        var ctl = new PeptideTicControl();

        var want = new DimensionReductionSettings
        {
            ZScoreScale = false, ClipMaxValue = 7.5, Normalization = CellNormalization.TotalIntensity,
            MissingValues = MissingValueMode.Zero, MinDetectionRate = 0.85, RegressDepth = true,
            SmoothingNeighbors = 12, SmoothingSteps = 3, NumPcaComponents = 17, NumPcsForUmap = 13,
            UmapNeighbors = 33, UmapSeed = 7, UmapEngine = UmapEngineKind.Uwot, UmapMinDist = 0.6, UmapSpread = 2.0,
            UseGuidedEmbedding = true, GuidedWeight = 0.2, ShowPcaView = true, UseHvpFilter = true, HvpCount = 750,
            ApplyBatchCorrection = true, ScaleOnObservedValues = true, CombatOnObservedValues = true,
            ClassifiedLabelsOnly = true, FastPca = true
        };
        int fails = 0;
        void Check(string what, bool ok) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) fails++; }

        // A setting left at its default passes whether or not the dialog carries it, so each must differ from it here (the
        // engine is tried with both of its values below: the legacy one switches two boxes off).
        Console.WriteLine("every setting under test differs from its default:");
        var defaults = DimensionReductionSettings.CreateDefaults();
        foreach (var prop in typeof(DimensionReductionSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
                     .Where(p => p.CanWrite && p.Name != nameof(DimensionReductionSettings.UmapEngine)))
            Check(prop.Name, !Equals(prop.GetValue(want), prop.GetValue(defaults)));

        // Round trip, with the control's current settings set to defaults so nothing can leak in from a clone. The one
        // setting without a box of its own is kept as it is in force.
        Invoke(ctl, "ApplySettingsToUI", want);
        var inForce = DimensionReductionSettings.CreateDefaults();
        inForce.ClassifiedLabelsOnly = want.ClassifiedLabelsOnly;
        SetField(ctl, "_dimRedSettings", inForce);
        var got = (DimensionReductionSettings)ctl.GetType().GetMethod("ReadSettingsFromUI", Any).Invoke(ctl, null);
        Console.WriteLine("settings -> dialog -> settings:");
        foreach (var prop in typeof(DimensionReductionSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            object a = prop.GetValue(want), b = prop.GetValue(got);
            bool same = a is double da && b is double db ? Math.Abs(da - db) < 1e-9 : Equals(a, b);
            Check($"{prop.Name,-22} {a} -> {b}", same);
        }

        // A blank field must keep the value in force, not revert to the factory default.
        SetField(ctl, "_dimRedSettings", want.Clone());
        SetText(ctl, "MinDetectionTextBox", "");
        SetText(ctl, "SmoothingKTextBox", "");
        var kept = (DimensionReductionSettings)ctl.GetType().GetMethod("ReadSettingsFromUI", Any).Invoke(ctl, null);
        Console.WriteLine("blank fields keep the value in force:");
        Check($"MinDetectionRate stays {want.MinDetectionRate}", Math.Abs(kept.MinDetectionRate - want.MinDetectionRate) < 1e-9);
        Check($"SmoothingNeighbors stays {want.SmoothingNeighbors}", kept.SmoothingNeighbors == want.SmoothingNeighbors);

        // min_dist must be clamped below spread.
        Invoke(ctl, "ApplySettingsToUI", want);
        SetText(ctl, "UmapMinDistTextBox", "5");
        SetText(ctl, "UmapSpreadTextBox", "1");
        var clamped = (DimensionReductionSettings)ctl.GetType().GetMethod("ReadSettingsFromUI", Any).Invoke(ctl, null);
        Console.WriteLine("min_dist clamp:");
        Check($"min_dist 5 with spread 1 -> {clamped.UmapMinDist}", clamped.UmapSpread == 1 && clamped.UmapMinDist < 1);

        // min_dist and spread are greyed out for the legacy engine.
        var legacy = want.Clone(); legacy.UmapEngine = UmapEngineKind.Legacy;
        Invoke(ctl, "ApplySettingsToUI", legacy);
        bool minOff = !((System.Windows.Controls.TextBox)GetField(ctl, "UmapMinDistTextBox")).IsEnabled;
        var readLegacy = (DimensionReductionSettings)ctl.GetType().GetMethod("ReadSettingsFromUI", Any).Invoke(ctl, null);
        Invoke(ctl, "ApplySettingsToUI", want);
        bool minOn = ((System.Windows.Controls.TextBox)GetField(ctl, "UmapMinDistTextBox")).IsEnabled;
        Console.WriteLine("engine toggle:");
        Check("min_dist disabled for Legacy, enabled for uwot", minOff && minOn);
        Check($"UmapEngine Legacy -> {readLegacy.UmapEngine}", readLegacy.UmapEngine == UmapEngineKind.Legacy);

        Console.WriteLine(fails == 0 ? "\nALL PASS" : $"\n{fails} FAILURE(S)");
        return fails == 0 ? 0 : 2;
    }

    private static void SetText(object ctl, string field, string text) =>
        ((System.Windows.Controls.TextBox)GetField(ctl, field)).Text = text;

    private static void WriteCsv(string path, List<string> runs, float[][] e, ProteomicsData data,
                                 Dictionary<string, RunMeta> meta)
    {
        // Protein and peptide counts are the parquet-derived ones the Explorer filters on and displays.
        using var w = new StreamWriter(path);
        w.WriteLine("run,condition,plate,cell_type,protein_count,peptide_count,umap1,umap2");
        for (int i = 0; i < runs.Count; i++)
        {
            var rf = runs[i];
            var m = meta[rf];
            w.WriteLine(string.Join(",",
                TextEscape.CsvField(rf), TextEscape.CsvField(m.Condition), TextEscape.CsvField(m.Plate), TextEscape.CsvField(m.CellType),
                (data.ProteinCountPerFile.TryGetValue(rf, out int pc) ? pc : 0).ToString(Inv),
                (data.PeptideCountPerFile.TryGetValue(rf, out int pe) ? pe : 0).ToString(Inv),
                e[i][0].ToString("R", Inv), e[i][1].ToString("R", Inv)));
        }
    }

    // The PCA scores in the order of the embedding's runs, every component, with each component's share of the variance.
    private static void WritePcaCsv(string path, List<string> runs, PCANipals.PcaResult pca)
    {
        if (pca == null)
            throw new InvalidOperationException("The Explorer holds no PCA.");
        int components = pca.Scores.GetLength(1);
        using var w = new StreamWriter(path);
        w.WriteLine("run," + string.Join(",", Enumerable.Range(1, components).Select(c => $"pc{c}")));
        w.WriteLine("variance_explained," + string.Join(",", Enumerable.Range(0, components).Select(c => pca.VarianceExplained[c].ToString("R", Inv))));
        for (int i = 0; i < runs.Count; i++)
            w.WriteLine(TextEscape.CsvField(runs[i]) + "," + string.Join(",", Enumerable.Range(0, components).Select(c => pca.Scores[i, c].ToString("R", Inv))));
    }

    // ---------------- project reads ----------------

    private sealed record RunMeta(string Condition, string Plate, int PlateId, string CellType);

    private static Dictionary<string, RunMeta> LoadRunMetadata(string dbPath, IReadOnlyDictionary<string, string> cellTypes)
    {
        var d = new Dictionary<string, RunMeta>(StringComparer.Ordinal);
        using var c = new SqliteConnection(SCPBrowser.Services.DatabaseServiceBase.ConnectionStringFor(dbPath, SqliteOpenMode.ReadOnly));
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText =
            "SELECT rf.raw_file_name, rf.biological_condition, p.plate_name, COALESCE(rf.plate_id,0) " +
            "FROM raw_files rf " +
            "LEFT JOIN plates p ON p.plate_id = rf.plate_id";
        using var r = cmd.ExecuteReader();
        while (r.Read())
            d[r.GetString(0)] = new RunMeta(r.IsDBNull(1) ? "" : r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2),
                                            r.GetInt32(3), cellTypes.GetValueOrDefault(r.GetString(0), ""));
        return d;
    }

    // ---------------- small helpers ----------------

    private const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static void SetField(object o, string name, object v) =>
        (o.GetType().GetField(name, Any) ?? throw new MissingFieldException(name)).SetValue(o, v);

    private static object GetField(object o, string name) =>
        (o.GetType().GetField(name, Any) ?? throw new MissingFieldException(name)).GetValue(o);

    private static void Invoke(object o, string name, params object[] a) =>
        (o.GetType().GetMethod(name, Any) ?? throw new MissingMethodException(name)).Invoke(o, a);

    private static string OptStr(string[] args, string flag, string fallback)
    {
        int i = Array.IndexOf(args, flag);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
    }

    private static int OptInt(string[] args, string flag, int fallback) =>
        int.TryParse(OptStr(args, flag, null), NumberStyles.Integer, Inv, out int v) ? v : fallback;

    private static double OptDouble(string[] args, string flag, double fallback) =>
        double.TryParse(OptStr(args, flag, null), NumberStyles.Float, Inv, out double v) ? v : fallback;
}
