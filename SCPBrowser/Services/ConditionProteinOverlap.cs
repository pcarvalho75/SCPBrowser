// ConditionProteinOverlap.cs
// What deleting each biological condition would remove from the project's proteins: the distinct protein groups
// identified in the project's runs, those identified only in one condition's runs, and how many runs of the
// condition and of the rest of the project detect each protein.
// Location: SCPBrowser/Services/ConditionProteinOverlap.cs

using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>One protein with the runs of a condition and of the rest of the project that detect it.</summary>
    public readonly record struct ConditionProteinRuns(string Protein, int RunsInCondition, int RunsElsewhere);

    /// <summary>The proteins of one condition against the project total.</summary>
    public sealed class ConditionProteinStats
    {
        public string Condition { get; init; } = string.Empty;

        /// <summary>The condition's runs in the project, identified or not (a run with no identification counts).</summary>
        public int Runs { get; init; }

        /// <summary>Distinct proteins identified in the condition's runs.</summary>
        public int InCondition { get; init; }

        /// <summary>Distinct proteins identified only in the condition's runs, nowhere else in the project.</summary>
        public int Lost { get; init; }

        /// <summary>The project's distinct proteins left if the condition were deleted (Total - Lost).</summary>
        public int AfterRemoval { get; init; }

        // Protein -> the condition's runs detecting it; the dialog's rows are derived from it on demand.
        internal Dictionary<string, int> RunsPerProtein { get; init; } = new(StringComparer.Ordinal);
    }

    /// <summary>
    /// Distinct proteins of the project and of each condition, from the per-run protein sets of the data as loaded.
    /// Every run of every condition counts, negative controls and excluded runs included: the question is what deleting
    /// a condition removes from the project.
    /// </summary>
    public sealed class ConditionProteinOverlap
    {
        // Protein -> project runs detecting it. Its key count is the project total.
        private readonly Dictionary<string, int> _projectRuns;

        private ConditionProteinOverlap(Dictionary<string, int> projectRuns, Dictionary<string, ConditionProteinStats> conditions)
        {
            _projectRuns = projectRuns;
            Conditions = conditions;
        }

        /// <summary>Distinct proteins identified in the project's runs.</summary>
        public int Total => _projectRuns.Count;

        /// <summary>Each condition's numbers, keyed by condition name (ordinal).</summary>
        public IReadOnlyDictionary<string, ConditionProteinStats> Conditions { get; }

        /// <summary>
        /// Counts in one pass over <paramref name="proteinsPerFile"/>. <paramref name="runToCondition"/> holds the project's
        /// runs: a run maps to its condition, or to an empty name when it has no condition (it stays in the project
        /// whatever is deleted, so it counts as elsewhere for every condition). A run absent from the map is not part of
        /// the project and is ignored; a project run absent from <paramref name="proteinsPerFile"/> had no identification
        /// pass the filters and adds nothing. Each run's protein array is taken as distinct, as the loader builds it.
        /// </summary>
        public static ConditionProteinOverlap Compute(
            IReadOnlyDictionary<string, string[]> proteinsPerFile,
            IReadOnlyDictionary<string, string> runToCondition)
        {
            var projectRuns = new Dictionary<string, int>(StringComparer.Ordinal);
            var perCondition = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
            var runCounts = new Dictionary<string, int>(StringComparer.Ordinal);

            foreach (var condition in runToCondition.Values)
            {
                if (string.IsNullOrEmpty(condition))
                    continue;
                runCounts[condition] = runCounts.TryGetValue(condition, out var n) ? n + 1 : 1;
                if (!perCondition.ContainsKey(condition))
                    perCondition[condition] = new Dictionary<string, int>(StringComparer.Ordinal);
            }

            foreach (var (run, proteins) in proteinsPerFile)
            {
                if (proteins == null || !runToCondition.TryGetValue(run, out var condition))
                    continue;
                var inCondition = string.IsNullOrEmpty(condition) ? null : perCondition[condition];
                foreach (var protein in proteins)
                {
                    projectRuns[protein] = projectRuns.TryGetValue(protein, out var p) ? p + 1 : 1;
                    if (inCondition != null)
                        inCondition[protein] = inCondition.TryGetValue(protein, out var c) ? c + 1 : 1;
                }
            }

            var conditions = new Dictionary<string, ConditionProteinStats>(StringComparer.Ordinal);
            foreach (var (condition, counts) in perCondition)
            {
                // Lost: every project run that detects the protein belongs to this condition.
                int lost = counts.Count(kv => kv.Value == projectRuns[kv.Key]);
                conditions[condition] = new ConditionProteinStats
                {
                    Condition = condition,
                    Runs = runCounts[condition],
                    InCondition = counts.Count,
                    Lost = lost,
                    AfterRemoval = projectRuns.Count - lost,
                    RunsPerProtein = counts
                };
            }
            return new ConditionProteinOverlap(projectRuns, conditions);
        }

        /// <summary>
        /// The proteins a deletion of <paramref name="condition"/> loses (<paramref name="lost"/> true) or keeps (false),
        /// with the condition's runs and the other project runs detecting each. Most runs in the condition first.
        /// </summary>
        public List<ConditionProteinRuns> ProteinRuns(string condition, bool lost)
        {
            var rows = new List<ConditionProteinRuns>();
            if (!Conditions.TryGetValue(condition, out var stats))
                return rows;
            foreach (var (protein, projectRuns) in _projectRuns)
            {
                int here = stats.RunsPerProtein.TryGetValue(protein, out var k) ? k : 0;
                int elsewhere = projectRuns - here;
                if ((elsewhere == 0) == lost)
                    rows.Add(new ConditionProteinRuns(protein, here, elsewhere));
            }
            rows.Sort((a, b) =>
            {
                int c = b.RunsInCondition.CompareTo(a.RunsInCondition);
                if (c == 0) c = b.RunsElsewhere.CompareTo(a.RunsElsewhere);
                return c != 0 ? c : string.CompareOrdinal(a.Protein, b.Protein);
            });
            return rows;
        }
    }
}
