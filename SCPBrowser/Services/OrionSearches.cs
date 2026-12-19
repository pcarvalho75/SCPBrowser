using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>
    /// A project may hold several Orion results. Each keeps its own Orion version and q limit, and Orion fits protein
    /// values within one result only, so values from two of its searches were never normalised together. A result
    /// searched at another q limit than the project's other Orion results is imported with a warning that names both.
    /// </summary>
    public static class OrionSearches
    {
        /// <summary>What a project with two or more Orion results says wherever protein values are compared.</summary>
        public const string SeparateSearchesNote = "protein values from separate Orion searches are not normalised together";

        /// <summary>
        /// The warning for <paramref name="fileName"/>, searched at <paramref name="fileQ"/>, in a project whose Orion
        /// results (file and q limit) are <paramref name="projectResults"/>; null when no other limit is recorded.
        /// </summary>
        public static string? DifferentLimitWarning(string fileName, double? fileQ, IEnumerable<(string File, double? Q)> projectResults)
        {
            if (fileQ is not double q)
                return null;
            var others = projectResults.Where(r => r.Q is double other && Math.Abs(other - q) > 1e-12).ToList();
            if (others.Count == 0)
                return null;
            var limits = others.GroupBy(r => r.Q!.Value).OrderBy(g => g.Key)
                .Select(g => $"{Percent(g.Key)} ({string.Join(", ", g.Select(r => r.File))})");
            return $"{fileName} was searched with a q limit of {Percent(q)}, and this project's other Orion results with " +
                   $"{string.Join(" and ", limits)}.\n\n" +
                   "Identifications from searches with different limits are not equally strict, and " + SeparateSearchesNote +
                   ". The import goes on.";
        }

        private static string Percent(double q) => q.ToString("0.##%", CultureInfo.InvariantCulture);
    }
}
