using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The two confidence thresholds the cell-type labels are shown under.
    /// <para><see cref="Share"/> acts on the methods whose confidence is a share across the classes (QScore, Standard and
    /// the marker panels). It is saved for the user and for the project under <see cref="ShareKey"/>, as before.</para>
    /// <para><see cref="Percentile"/> acts on a Profile result read on its reference's own scale, whose confidence is the
    /// margin percentile of its call. It is saved with the project under <see cref="PercentileKey"/> and is 0 (off) until
    /// set. On that scale a threshold t marks a share t of the cells that resemble the reference cells of their call as
    /// Undetermined by construction, so the share threshold of the other methods never acts on it. A Profile result that
    /// keeps its raw decision margin takes neither.</para>
    /// </summary>
    public readonly record struct ConfidenceThresholds(double Share, double Percentile)
    {
        /// <summary>The setting of the share threshold (user and project).</summary>
        public const string ShareKey = "ClassificationConfidenceThreshold";

        /// <summary>The project setting of the margin-percentile threshold.</summary>
        public const string PercentileKey = "ProfilePercentileThreshold";

        /// <summary>The margin-percentile threshold of a project that has saved none: off.</summary>
        public const double DefaultPercentile = 0.0;

        /// <summary>The share threshold given, with the margin-percentile threshold at its default (off).</summary>
        public static ConfidenceThresholds WithShare(double share) => new(share, DefaultPercentile);

        /// <summary>
        /// The threshold that acts on <paramref name="result"/> when it takes one: <see cref="Percentile"/> for a Profile
        /// result, <see cref="Share"/> for every other method. Whether it takes one at all is
        /// <see cref="ClassifierMethods.ConfidenceThresholdAppliesTo"/> (a Profile result with its raw margin takes none).
        /// </summary>
        public double For(CellTypePredictionResult result) =>
            ClassifierMethods.ConfidenceThresholdApplies(result.ScorerMethod) ? Share : Percentile;

        /// <summary>
        /// True when <paramref name="results"/> are read on a reference's scale: Profile results carrying a margin
        /// percentile. The slider then shows and saves <see cref="Percentile"/>; otherwise <see cref="Share"/>.
        /// </summary>
        public static bool OnPercentileScale(IEnumerable<CellTypePredictionResult>? results) =>
            results != null && results.Any(r => r != null
                && !ClassifierMethods.ConfidenceThresholdApplies(r.ScorerMethod) && !double.IsNaN(r.MarginPercentile));

        /// <summary>The slider's caption, naming the scale it acts on.</summary>
        public static string Caption(bool percentile) => percentile ? "Min margin percentile:" : "Min Confidence:";

        /// <summary>A threshold as the slider shows it: a margin percentile with two decimals, a share as a percentage.</summary>
        public static string Format(double value, bool percentile) =>
            percentile ? value.ToString("0.00", CultureInfo.InvariantCulture) : value.ToString("P0", CultureInfo.CurrentCulture);

        /// <summary>The project's margin-percentile threshold; the default when it has none saved or it cannot be read.</summary>
        public static async Task<double> ReadPercentileAsync(ProjectDatabaseService db)
        {
            string? text = db == null ? null : await db.GetSettingAsync(PercentileKey);
            return text != null && PersistedNumber.TryRead(text, out double value) ? value : DefaultPercentile;
        }
    }
}
