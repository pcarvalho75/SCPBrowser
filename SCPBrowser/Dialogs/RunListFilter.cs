using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace SCPBrowser
{
    /// <summary>
    /// The filter the import dialogs (the Parquet import, the reference built from runs) apply to their run lists, the
    /// status line they show for it, and their bulk assignment. A filter holding * is a wildcard pattern over a whole
    /// value (* stands for any run of characters); any other filter matches a part of a value. Both ignore case. An empty
    /// value never matches; an empty filter shows every row.
    /// </summary>
    public sealed class RunListFilter
    {
        private readonly string _text;
        private readonly Regex? _wildcard;

        public RunListFilter(string? text)
        {
            _text = text?.Trim() ?? string.Empty;
            // Built once for the whole list, not once per row, and without backtracking: a pattern of many * is typed on
            // the screen's thread and tried on every row.
            if (_text.Contains('*'))
                _wildcard = new Regex("^" + Regex.Escape(_text).Replace("\\*", ".*") + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
        }

        public bool IsEmpty => _text.Length == 0;

        /// <summary>Whether <paramref name="value"/> matches the filter (never for an empty value).</summary>
        public bool Matches(string? value) =>
            !string.IsNullOrEmpty(value) &&
            (_wildcard?.IsMatch(value) ?? value.Contains(_text, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// The rows one of whose <paramref name="values"/> matches, in their order; every row when the filter is empty. The
        /// rows returned are the same objects, so a change made to them is made to the full list.
        /// </summary>
        public List<T> Apply<T>(IEnumerable<T> rows, params Func<T, string?>[] values) =>
            IsEmpty ? rows.ToList() : rows.Where(row => values.Any(value => Matches(value(row)))).ToList();

        /// <summary>
        /// The status line under the filter: "All 12 runs shown", or "3 of 12 runs shown". <paramref name="noun"/> is a
        /// plural in s; a list of one row says "1 run shown".
        /// </summary>
        public static string Status(int shown, int total, string noun)
        {
            if (total == 1)
                return $"{(shown == 1 ? "1" : "0 of 1")} {noun.TrimEnd('s')} shown";
            return shown == total ? $"All {total} {noun} shown" : $"{shown} of {total} {noun} shown";
        }

        /// <summary>
        /// Gives every row shown the value <paramref name="assign"/> sets. The rows shown are the full list's own objects
        /// (see <see cref="Apply{T}"/>), so each is set directly: no search of the full list per row. Returns how many.
        /// </summary>
        public static int AssignToShown<T>(IReadOnlyCollection<T> shown, Action<T> assign)
        {
            foreach (var row in shown)
                assign(row);
            return shown.Count;
        }
    }
}
