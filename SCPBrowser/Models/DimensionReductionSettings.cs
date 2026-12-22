using System;
using System.Threading.Tasks;
using SCPBrowser.Services;

namespace SCPBrowser.Models
{
    /// <summary>Per-cell normalisation applied before batch correction and z-scoring.</summary>
    public enum CellNormalization
    {
        /// <summary>No per-cell normalisation (the behaviour before this option existed).</summary>
        None = 0,
        /// <summary>Subtract each cell's median log2 abundance over its observed proteins.</summary>
        MedianCentre = 1,
        /// <summary>Scale each cell to a common total intensity before the log transform.</summary>
        TotalIntensity = 2
    }

    /// <summary>How proteins not quantified in a cell are filled in for dimensionality reduction.</summary>
    public enum MissingValueMode
    {
        /// <summary>Write 0 (the historical behaviour; treats "not measured" as a measured zero).</summary>
        Zero = 0,
        /// <summary>Use the protein's mean across the cells where it was observed.</summary>
        ProteinMean = 1
    }

    /// <summary>Which UMAP implementation produces the layout.</summary>
    public enum UmapEngineKind
    {
        /// <summary>
        /// uwot (umappp, the C++ core behind R's uwot) via UMAPuwotSharp. Exposes min_dist and spread, and uses
        /// exact nearest neighbours for the cohort sizes SCPBrowser handles. Default.
        /// </summary>
        Uwot = 0,
        /// <summary>
        /// The managed UMAP package used before uwot was available. It hardcodes min_dist and spread and can split
        /// one continuous population into separate-looking lobes that correspond to nothing, so it is kept only to
        /// reproduce earlier figures and as the automatic fallback when the native uwot library cannot load.
        /// </summary>
        Legacy = 1
    }

    /// <summary>
    /// Settings for the dimensionality reduction pipeline (PCA/UMAP).
    /// Persisted per-project via ProjectDatabaseService key-value store.
    /// </summary>
    public class DimensionReductionSettings
    {
        private const string KeyPrefix = "dimred.";

        // Preprocessing
        public bool ZScoreScale { get; set; } = true;
        public double ClipMaxValue { get; set; } = 10.0;

        /// <summary>
        /// Z-score each protein with the mean and standard deviation of the cells where it was measured, and leave the
        /// cells where it was not at 0, the protein's centre. Off is the rule of projects made before this option:
        /// both are taken over every cell after missing values are filled, so a protein measured in 5% of the cells
        /// gets z-scores about 4.5 times too large there and the sparsest proteins dominate the embedding. Off for a
        /// project saved without this key; new projects start with it on (<see cref="NewProjectDefaults"/>).
        /// </summary>
        public bool ScaleOnObservedValues { get; set; } = false;

        /// <summary>
        /// Estimate and apply batch correction (ComBat) on the measured values only, and fill the missing ones
        /// afterwards from the corrected values. Off is the rule of projects made before this option: missing values
        /// are filled first, which pulls every plate's mean toward the global mean, so at 60% missing only about 40% of
        /// a plate offset is removed. Off for a project saved without this key; new projects start with it on
        /// (<see cref="NewProjectDefaults"/>).
        /// </summary>
        public bool CombatOnObservedValues { get; set; } = false;

        /// <summary>
        /// Let every other step of the preprocessing work on the measured values too:
        /// <list type="bullet">
        /// <item>per-cell normalisation takes a cell's total or median over all its measured proteins, not only over those
        /// picked for the embedding;</item>
        /// <item>depth regression fits and corrects each protein on the cells where it was measured, before missing values
        /// are filled;</item>
        /// <item>batch correction on measured values picks the reference condition of a protein among those that have it,
        /// so a protein that one condition lacks is corrected too;</item>
        /// <item>after kNN smoothing a value that came from measured neighbours counts as measured in the z-scores.</item>
        /// </list>
        /// Off is the rule of projects made before this option, whose embeddings stay as they were. Off for a project saved
        /// without this key; new projects start with it on (<see cref="NewProjectDefaults"/>).
        /// </summary>
        public bool AllStepsOnMeasuredValues { get; set; } = false;

        /// <summary>
        /// Read only classified labels where the embedding reads cell-type labels, the guided embedding's class columns
        /// and the label purity: a cell called Undetermined (below the confidence threshold) or Unassigned (no class
        /// claims it) is left unlabelled there, not taken as a class of its own that pulls those cells together. Off
        /// for a project saved without this key; new projects start with it on (<see cref="NewProjectDefaults"/>).
        /// </summary>
        public bool ClassifiedLabelsOnly { get; set; } = false;

        /// <summary>
        /// Compute the PCA from one eigen-decomposition of the smaller-side Gram matrix instead of NIPALS iterations: the
        /// same components to rounding (about 1e-8 of a score where NIPALS converges), in a fraction of the time (100
        /// times faster on 3,000 cells), but UMAP, which starts from these scores, can arrange a layout a little
        /// differently from the one computed before. Off for a project saved without this key, so its figures stay
        /// exactly as they were; new projects start with it on (<see cref="NewProjectDefaults"/>), and a user can turn
        /// it on in a stored project.
        /// </summary>
        public bool FastPca { get; set; } = false;

        /// <summary>
        /// Per-cell normalisation applied to the log2 matrix BEFORE batch correction and z-scoring.
        ///
        /// Single-cell proteomes differ in input amount, cell size and depth, so without this two cells that differ
        /// only in how much material they contained separate in PCA/UMAP as if they were biologically different -
        /// PC1 easily becomes a depth axis that then gets named as a population. "MedianCentre" subtracts each
        /// cell's median log2 abundance (a robust, standard SCP choice); "TotalIntensity" divides by the cell's
        /// summed intensity before the log. "None" is the historical behaviour, kept so earlier analyses can be
        /// reproduced exactly.
        /// </summary>
        public CellNormalization Normalization { get; set; } = CellNormalization.MedianCentre;

        /// <summary>
        /// How proteins not quantified in a given cell are treated.
        ///
        /// The historical behaviour wrote 0, which in log2 space is a REAL abundance, not "unknown" - with 40-70%
        /// missingness that drags means down and inflates variance, and the HVP service's own documentation says
        /// explicitly that missing must not be treated as zero. "ProteinMean" substitutes the protein's mean over
        /// the cells where it WAS observed, which leaves the protein's centre unchanged instead of pulling it
        /// toward zero.
        /// </summary>
        public MissingValueMode MissingValues { get; set; } = MissingValueMode.ProteinMean;

        /// <summary>
        /// Minimum fraction of cells in which a protein must be quantified for it to enter the embedding.
        /// 0 = no floor (the historical behaviour).
        ///
        /// This is the single strongest lever against a "detection map": a protein seen in a small minority of
        /// cells contributes mostly imputed values, so its column encodes WHICH cells detected it - that is,
        /// their depth - rather than how much protein they contained. On a 74%-missing dataset the binary
        /// detection pattern alone can reproduce nearly all of the apparent population structure. Raising this
        /// floor removes those columns, at the cost of a smaller feature set.
        /// </summary>
        public double MinDetectionRate { get; set; } = 0.0;

        /// <summary>
        /// Regress the per-cell number of quantified proteins (sequencing depth) out of every protein before
        /// batch correction. Depth is the dominant nuisance axis in single-cell proteomics and routinely
        /// becomes a leading principal component; removing it linearly is the standard, conservative fix.
        /// </summary>
        public bool RegressDepth { get; set; } = false;

        /// <summary>
        /// k for optional kNN-graph smoothing (0 = off). Each cell is replaced by a distance-weighted average
        /// of itself and its k nearest neighbours, which suppresses per-cell sampling noise. Standard practice
        /// in single-cell analysis, but it makes clusters look more discrete than the data supports and MUST be
        /// disclosed in any figure legend that uses it.
        /// </summary>
        public int SmoothingNeighbors { get; set; } = 0;

        /// <summary>Number of diffusion steps for kNN smoothing (ignored when SmoothingNeighbors is 0).</summary>
        public int SmoothingSteps { get; set; } = 1;

        // PCA
        public int NumPcaComponents { get; set; } = 30;
        public int NumPcsForUmap { get; set; } = 20;

        // UMAP
        public int UmapNeighbors { get; set; } = 15;
        public int UmapSeed { get; set; } = 42;

        /// <summary>UMAP implementation. uwot by default; Legacy reproduces figures made before it existed.</summary>
        public UmapEngineKind UmapEngine { get; set; } = UmapEngineKind.Uwot;

        /// <summary>
        /// uwot min_dist: how tightly points may pack. Low values pull cells into tight clumps and filaments; high
        /// values spread them into a continuum. Must stay below spread. 0.1 is the umap-learn default.
        /// Ignored by the legacy engine, which has no such control.
        /// </summary>
        public double UmapMinDist { get; set; } = 0.1;

        /// <summary>uwot spread: overall scale of the embedded points. Ignored by the legacy engine.</summary>
        public double UmapSpread { get; set; } = 1.0;

        // Guided Embedding (optional, NOT default)
        public bool UseGuidedEmbedding { get; set; } = false;
        public double GuidedWeight { get; set; } = 0.3;

        // ShowPcaView is display-only. The HVP filter and batch correction DO change the embedding: the HVP
        // fields are compared in DiffersFrom, and batch correction is tracked by ScatterPlotControl from the
        // options it is handed.
        public bool ShowPcaView { get; set; } = false;
        public bool UseHvpFilter { get; set; } = false;
        public int HvpCount { get; set; } = 500;
        public bool ApplyBatchCorrection { get; set; } = false;

        /// <summary>
        /// Creates a new instance with factory defaults.
        /// </summary>
        public static DimensionReductionSettings CreateDefaults() => new DimensionReductionSettings();

        /// <summary>
        /// The settings a new project is created with: the factory defaults, with every correction on
        /// measured values, a detection floor of 20% and only classified labels read by the embedding. Saved into the
        /// project when it is created, so a project made before them, which has none of these keys, keeps the factory
        /// defaults.
        /// </summary>
        public static DimensionReductionSettings NewProjectDefaults()
        {
            var s = CreateDefaults();
            s.ScaleOnObservedValues = true;
            s.CombatOnObservedValues = true;
            s.AllStepsOnMeasuredValues = true;
            s.ClassifiedLabelsOnly = true;
            s.FastPca = true;
            s.MinDetectionRate = 0.2;
            return s;
        }

        /// <summary>
        /// Loads settings from the project database. Missing keys get defaults.
        /// </summary>
        public static async Task<DimensionReductionSettings> LoadAsync(ProjectDatabaseService db)
        {
            var s = new DimensionReductionSettings();
            if (db == null) return s;

            s.ZScoreScale = await ReadBoolAsync(db, "ZScoreScale", s.ZScoreScale);
            s.ClipMaxValue = await ReadDoubleAsync(db, "ClipMaxValue", s.ClipMaxValue);
            s.ScaleOnObservedValues = await ReadBoolAsync(db, "ScaleOnObservedValues", s.ScaleOnObservedValues);
            s.CombatOnObservedValues = await ReadBoolAsync(db, "CombatOnObservedValues", s.CombatOnObservedValues);
            s.AllStepsOnMeasuredValues = await ReadBoolAsync(db, "AllStepsOnMeasuredValues", s.AllStepsOnMeasuredValues);
            s.ClassifiedLabelsOnly = await ReadBoolAsync(db, "ClassifiedLabelsOnly", s.ClassifiedLabelsOnly);
            s.FastPca = await ReadBoolAsync(db, "FastPca", s.FastPca);
            s.NumPcaComponents = await ReadIntAsync(db, "NumPcaComponents", s.NumPcaComponents);
            s.NumPcsForUmap = await ReadIntAsync(db, "NumPcsForUmap", s.NumPcsForUmap);
            s.UmapNeighbors = await ReadIntAsync(db, "UmapNeighbors", s.UmapNeighbors);
            s.UmapSeed = await ReadIntAsync(db, "UmapSeed", s.UmapSeed);
            s.UseGuidedEmbedding = await ReadBoolAsync(db, "UseGuidedEmbedding", s.UseGuidedEmbedding);
            s.GuidedWeight = await ReadDoubleAsync(db, "GuidedWeight", s.GuidedWeight);
            s.ShowPcaView = await ReadBoolAsync(db, "ShowPcaView", s.ShowPcaView);
            s.UseHvpFilter = await ReadBoolAsync(db, "UseHvpFilter", s.UseHvpFilter);
            s.HvpCount = await ReadIntAsync(db, "HvpCount", s.HvpCount);
            s.ApplyBatchCorrection = await ReadBoolAsync(db, "ApplyBatchCorrection", s.ApplyBatchCorrection);
            s.Normalization = (CellNormalization)await ReadIntAsync(db, "Normalization", (int)s.Normalization);
            s.MissingValues = (MissingValueMode)await ReadIntAsync(db, "MissingValues", (int)s.MissingValues);
            s.MinDetectionRate = await ReadDoubleAsync(db, "MinDetectionRate", s.MinDetectionRate);
            s.RegressDepth = await ReadBoolAsync(db, "RegressDepth", s.RegressDepth);
            s.SmoothingNeighbors = await ReadIntAsync(db, "SmoothingNeighbors", s.SmoothingNeighbors);
            s.SmoothingSteps = await ReadIntAsync(db, "SmoothingSteps", s.SmoothingSteps);
            s.UmapEngine = (UmapEngineKind)await ReadIntAsync(db, "UmapEngine", (int)s.UmapEngine);
            s.UmapMinDist = await ReadDoubleAsync(db, "UmapMinDist", s.UmapMinDist);
            s.UmapSpread = await ReadDoubleAsync(db, "UmapSpread", s.UmapSpread);

            return s;
        }

        /// <summary>
        /// Saves all settings to the project database.
        /// </summary>
        public async Task SaveAsync(ProjectDatabaseService db)
        {
            if (db == null) return;

            // One connection and one transaction for all of them: the saved settings are always one whole set.
            var settings = new List<KeyValuePair<string, string>>();
            void Set(string name, string text) => settings.Add(new KeyValuePair<string, string>(KeyPrefix + name, text));

            Set("ZScoreScale", ZScoreScale.ToString());
            // ReadDoubleAsync parses with InvariantCulture, so the writer must use it too. Writing with the
            // current culture stores "3,5" on a comma-decimal machine, which then fails to parse on reload and
            // silently reverts the setting to its default - the saved figure stops being reproducible.
            Set("ClipMaxValue", ClipMaxValue.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            Set("ScaleOnObservedValues", ScaleOnObservedValues.ToString());
            Set("CombatOnObservedValues", CombatOnObservedValues.ToString());
            Set("AllStepsOnMeasuredValues", AllStepsOnMeasuredValues.ToString());
            Set("ClassifiedLabelsOnly", ClassifiedLabelsOnly.ToString());
            Set("FastPca", FastPca.ToString());
            Set("NumPcaComponents", NumPcaComponents.ToString());
            Set("NumPcsForUmap", NumPcsForUmap.ToString());
            Set("UmapNeighbors", UmapNeighbors.ToString());
            Set("UmapSeed", UmapSeed.ToString());
            Set("UseGuidedEmbedding", UseGuidedEmbedding.ToString());
            Set("GuidedWeight", GuidedWeight.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            Set("ShowPcaView", ShowPcaView.ToString());
            Set("UseHvpFilter", UseHvpFilter.ToString());
            Set("HvpCount", HvpCount.ToString());
            Set("ApplyBatchCorrection", ApplyBatchCorrection.ToString());
            Set("Normalization", ((int)Normalization).ToString());
            Set("MissingValues", ((int)MissingValues).ToString());
            Set("MinDetectionRate", MinDetectionRate.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            Set("RegressDepth", RegressDepth.ToString());
            Set("SmoothingNeighbors", SmoothingNeighbors.ToString());
            Set("SmoothingSteps", SmoothingSteps.ToString());
            Set("UmapEngine", ((int)UmapEngine).ToString());
            Set("UmapMinDist", UmapMinDist.ToString("R", System.Globalization.CultureInfo.InvariantCulture));
            Set("UmapSpread", UmapSpread.ToString("R", System.Globalization.CultureInfo.InvariantCulture));

            await db.SetSettingsAsync(settings);
        }

        /// <summary>
        /// Returns true if any setting differs from another instance.
        /// Used to detect when recomputation is needed.
        /// </summary>
        public bool DiffersFrom(DimensionReductionSettings other)
        {
            if (other == null) return true;
            return ZScoreScale != other.ZScoreScale
                || Math.Abs(ClipMaxValue - other.ClipMaxValue) > 1e-9
                || ScaleOnObservedValues != other.ScaleOnObservedValues
                || CombatOnObservedValues != other.CombatOnObservedValues
                || AllStepsOnMeasuredValues != other.AllStepsOnMeasuredValues
                || ClassifiedLabelsOnly != other.ClassifiedLabelsOnly
                || FastPca != other.FastPca
                || NumPcaComponents != other.NumPcaComponents
                || NumPcsForUmap != other.NumPcsForUmap
                || UmapNeighbors != other.UmapNeighbors
                || UmapSeed != other.UmapSeed
                || UseGuidedEmbedding != other.UseGuidedEmbedding
                || Math.Abs(GuidedWeight - other.GuidedWeight) > 1e-9
                || UseHvpFilter != other.UseHvpFilter
                || HvpCount != other.HvpCount
                // Both change the matrix that PCA/UMAP consumes, so the embedding must be recomputed.
                || Normalization != other.Normalization
                || MissingValues != other.MissingValues
                || Math.Abs(MinDetectionRate - other.MinDetectionRate) > 1e-9
                || RegressDepth != other.RegressDepth
                || SmoothingNeighbors != other.SmoothingNeighbors
                || SmoothingSteps != other.SmoothingSteps
                || UmapEngine != other.UmapEngine
                || Math.Abs(UmapMinDist - other.UmapMinDist) > 1e-9
                || Math.Abs(UmapSpread - other.UmapSpread) > 1e-9;
        }

        /// <summary>
        /// Creates a deep copy of these settings.
        /// </summary>
        public DimensionReductionSettings Clone()
        {
            return new DimensionReductionSettings
            {
                ZScoreScale = ZScoreScale,
                ClipMaxValue = ClipMaxValue,
                ScaleOnObservedValues = ScaleOnObservedValues,
                CombatOnObservedValues = CombatOnObservedValues,
                AllStepsOnMeasuredValues = AllStepsOnMeasuredValues,
                ClassifiedLabelsOnly = ClassifiedLabelsOnly,
                FastPca = FastPca,
                NumPcaComponents = NumPcaComponents,
                NumPcsForUmap = NumPcsForUmap,
                UmapNeighbors = UmapNeighbors,
                UmapSeed = UmapSeed,
                UseGuidedEmbedding = UseGuidedEmbedding,
                GuidedWeight = GuidedWeight,
                ShowPcaView = ShowPcaView,
                UseHvpFilter = UseHvpFilter,
                HvpCount = HvpCount,
                ApplyBatchCorrection = ApplyBatchCorrection,
                Normalization = Normalization,
                MissingValues = MissingValues,
                MinDetectionRate = MinDetectionRate,
                RegressDepth = RegressDepth,
                SmoothingNeighbors = SmoothingNeighbors,
                SmoothingSteps = SmoothingSteps,
                UmapEngine = UmapEngine,
                UmapMinDist = UmapMinDist,
                UmapSpread = UmapSpread
            };
        }

        // --- Private helpers ---

        private static async Task<bool> ReadBoolAsync(ProjectDatabaseService db, string name, bool defaultValue)
        {
            var val = await db.GetSettingAsync(KeyPrefix + name);
            return val != null ? bool.TryParse(val, out var b) ? b : defaultValue : defaultValue;
        }

        private static async Task<int> ReadIntAsync(ProjectDatabaseService db, string name, int defaultValue)
        {
            var val = await db.GetSettingAsync(KeyPrefix + name);
            return val != null ? int.TryParse(val, out var i) ? i : defaultValue : defaultValue;
        }

        private static async Task<double> ReadDoubleAsync(ProjectDatabaseService db, string name, double defaultValue)
        {
            var val = await db.GetSettingAsync(KeyPrefix + name);
            return val != null ? double.TryParse(val, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : defaultValue : defaultValue;
        }
    }
}
