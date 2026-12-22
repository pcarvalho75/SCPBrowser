using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What a user answered to Clear Exclusions, and the question itself, one for every button that asks it. The project
    /// keeps one list of excluded runs: those a user left out by hand and those the Cell Plate Viewer left out because
    /// their cell was discarded. Clearing takes both back into the analyses, so the question counts them by reason, and
    /// offers to restore the ones excluded by hand alone when there are others.
    /// </summary>
    public sealed class ClearExclusionsEventArgs : EventArgs
    {
        /// <summary>The reason whose runs are to be restored; null restores every excluded run.</summary>
        public string? OnlyReason { get; init; }

        /// <summary>
        /// Asks the user. Null when nothing is to be cleared. <paramref name="reasons"/> are the project's excluded runs,
        /// each with its reason (empty when none was recorded); <paramref name="count"/> is their number when the reasons
        /// are not known. <paramref name="listed"/> is how many of them the asking view lists, when it does not list all.
        /// </summary>
        public static ClearExclusionsEventArgs? Ask(IReadOnlyDictionary<string, string>? reasons, int count, int? listed = null)
        {
            var (text, buttons) = Question(reasons, count, listed);
            var answer = MessageBox.Show(text, "Clear Exclusions", buttons, MessageBoxImage.Warning,
                buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.Cancel);
            if (answer == MessageBoxResult.Yes)
                return new ClearExclusionsEventArgs();
            return answer == MessageBoxResult.No && buttons == MessageBoxButton.YesNoCancel
                ? new ClearExclusionsEventArgs { OnlyReason = DataFilterService.ExcludedByHandReason }
                : null;
        }

        /// <summary>The question's text and buttons.</summary>
        public static (string Text, MessageBoxButton Buttons) Question(IReadOnlyDictionary<string, string>? reasons, int count, int? listed = null)
        {
            var culture = CultureInfo.CurrentCulture;
            string Runs(int n) => string.Format(culture, "{0:N0} excluded {1}", n, n == 1 ? "run" : "runs");

            var groups = (reasons ?? new Dictionary<string, string>())
                .GroupBy(run => run.Value ?? string.Empty, StringComparer.Ordinal)
                .OrderByDescending(group => group.Count()).ThenBy(group => group.Key, StringComparer.Ordinal)
                .Select(group => (Reason: group.Key, Count: group.Count()))
                .ToList();
            int total = groups.Count > 0 ? groups.Sum(group => group.Count) : count;
            int byHand = groups.FirstOrDefault(group => group.Reason == DataFilterService.ExcludedByHandReason).Count;
            bool offerByHand = byHand > 0 && byHand < total;

            string text = $"Take {(total == 1 ? "the" : "all")} {Runs(total)} of this project back into the analyses?\n";
            foreach (var (reason, runs) in groups)
                text += string.Format(culture, "\n    {0:N0}  {1}", runs, reason.Length == 0 ? "no reason recorded" : reason);
            if (groups.Count > 0)
                text += "\n";
            if (listed is int shown && shown < total)
                text += string.Format(culture, "\nThe selection lists {0:N0} of them; the others are restored too.\n", shown);
            if (offerByHand)
                text += string.Format(culture, "\nYes restores all {0:N0}. No restores only the {1:N0} excluded by hand.\n", total, byHand);
            text += "\nThis cannot be undone: each run would have to be excluded again.";
            return (text, offerByHand ? MessageBoxButton.YesNoCancel : MessageBoxButton.YesNo);
        }
    }
}
