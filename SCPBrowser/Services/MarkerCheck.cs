using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>A key marker in one class of the reference: its level (median expression) and detection (share of cells, 0 to 1).</summary>
    public sealed record MarkerClassLevel(string Class, double Level, double Detection);

    /// <summary>What the loaded reference says about a key marker declared for a class.</summary>
    public enum MarkerCheckOutcome
    {
        /// <summary>The declared class is above every other class (below, for a marker expected low).</summary>
        Elevated,
        /// <summary>Another class is as high or higher (as low or lower, for a marker expected low).</summary>
        NotElevated,
        /// <summary>No class of the reference expresses the gene.</summary>
        AbsentFromReference
    }

    /// <summary>
    /// A key marker held against the loaded reference: its level and detection in every class, in order from the class
    /// where the marker is strongest (highest level; lowest for a marker expected low); the declared class's place in that
    /// order (1 = first); and whether the reference agrees with the declaration.
    /// </summary>
    public sealed record MarkerCheckResult(string Gene, string DeclaredClass, MarkerDirection Direction,
        IReadOnlyList<MarkerClassLevel> Classes, int Rank, MarkerCheckOutcome Outcome)
    {
        /// <summary>True when the marker needs the user's attention: not elevated in its class, or absent.</summary>
        public bool IsFlagged => Outcome != MarkerCheckOutcome.Elevated;

        /// <summary>The verdict in a few words: "highest of 5", "3rd highest of 5, highest in Hela", "not in the reference".</summary>
        public string Summary
        {
            get
            {
                if (Outcome == MarkerCheckOutcome.AbsentFromReference) return "not in the reference";
                string word = Direction == MarkerDirection.Low ? "lowest" : "highest";
                int n = Classes.Count;
                if (Outcome == MarkerCheckOutcome.Elevated) return $"{word} of {n}";
                var first = Classes.Where(c => !string.Equals(c.Class, DeclaredClass, StringComparison.OrdinalIgnoreCase))
                                   .Select(c => c.Class).First();
                return Rank == 1
                    ? $"{word} of {n}, tied with {first}"
                    : $"{Ordinal(Rank)} {word} of {n}, {word} in {Classes[0].Class}";
            }
        }

        private static string Ordinal(int k)
        {
            string suffix = (k % 100) is 11 or 12 or 13 ? "th" : (k % 10) switch { 1 => "st", 2 => "nd", 3 => "rd", _ => "th" };
            return k.ToString(CultureInfo.InvariantCulture) + suffix;
        }
    }

    /// <summary>Holds a declared key marker against the loaded reference.</summary>
    public static class MarkerCheck
    {
        /// <summary>
        /// The marker's level and detection in every class of <paramref name="reference"/> and the declared class's place.
        /// A class whose profile lacks the gene has level 0 and detection 0. The declared class is elevated when its level
        /// is above every other class's (below, for a marker expected low); a tie is not elevated, because then the
        /// reference does not tell the classes apart by this gene.
        /// </summary>
        public static MarkerCheckResult Check(TranscriptomicDatabase reference, string declaredClass, string gene,
            MarkerDirection direction = MarkerDirection.High)
        {
            var profiles = reference?.CellTypeProfiles ?? new Dictionary<string, CellTypeProfile>();
            double detectionScale = reference != null && reference.ResolvedDetectionScale == DetectionScale.Percent ? 100.0 : 1.0;
            var levels = profiles.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p =>
            {
                double level = p.Value.MedianExpression != null && p.Value.MedianExpression.TryGetValue(gene, out var m) && m > 0 ? m : 0.0;
                double detection = p.Value.PercentExpressing != null && p.Value.PercentExpressing.TryGetValue(gene, out var d) ? d / detectionScale : 0.0;
                return new MarkerClassLevel(p.Key, level, level > 0 ? detection : 0.0);
            }).ToList();

            bool high = direction == MarkerDirection.High;
            var ordered = (high ? levels.OrderByDescending(l => l.Level) : levels.OrderBy(l => l.Level))
                          .ThenBy(l => l.Class, StringComparer.Ordinal).ToList();
            if (levels.All(l => l.Level <= 0))
                return new MarkerCheckResult(gene, declaredClass, direction, ordered, 0, MarkerCheckOutcome.AbsentFromReference);

            var declared = levels.FirstOrDefault(l => string.Equals(l.Class, declaredClass, StringComparison.OrdinalIgnoreCase));
            if (declared == null)
                return new MarkerCheckResult(gene, declaredClass, direction, ordered, 0, MarkerCheckOutcome.NotElevated);

            var others = levels.Where(l => !ReferenceEquals(l, declared)).Select(l => l.Level).ToList();
            int ahead = others.Count(v => high ? v > declared.Level : v < declared.Level);
            bool elevated = others.All(v => high ? v < declared.Level : v > declared.Level);
            // The declared class first among classes of equal level, so a tie reads as a tie at its place.
            ordered = (high ? levels.OrderByDescending(l => l.Level) : levels.OrderBy(l => l.Level))
                      .ThenBy(l => ReferenceEquals(l, declared) ? 0 : 1).ThenBy(l => l.Class, StringComparer.Ordinal).ToList();
            return new MarkerCheckResult(gene, declaredClass, direction, ordered, ahead + 1,
                elevated ? MarkerCheckOutcome.Elevated : MarkerCheckOutcome.NotElevated);
        }
    }
}
