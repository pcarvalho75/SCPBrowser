using System;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Reads a number a user types into a box (a prior weight, for example). Typed text is not stored text: users type
    /// in their own culture, and someone used to the other convention types the other separator. The rule:
    /// <list type="bullet">
    /// <item>No separator: the digits as they are.</item>
    /// <item>One separator, point or comma: the decimal separator, in any culture ("0,5" and "0.5" are both 0.5),
    /// unless it is followed by exactly three digits after a whole part other than 0 ("1,000", "1.000"): that could be
    /// a thousand or one, so it is refused with a message asking for the number without a thousands separator.
    /// The decimal it offers is a text this rule accepts ("12.125" is offered as "12.1250"; "1.000" is offered as "1").</item>
    /// <item>Several separators: read in the user's culture, thousands groups and then one decimal separator
    /// ("1,000.5" under en-US, "1.000,5" under pt-BR); anything else is refused with a message.</item>
    /// </list>
    /// </summary>
    public static class TypedNumber
    {
        /// <summary>
        /// Reads <paramref name="text"/> by the rule above. Returns false with <paramref name="problem"/> set when the
        /// text has separators but cannot be read one way only, and false with a null problem when it is not a number.
        /// </summary>
        public static bool TryRead(string text, CultureInfo culture, out double value, out string problem)
        {
            value = 0;
            problem = null;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string t = text.Trim();
            int points = t.Count(ch => ch == '.');
            int commas = t.Count(ch => ch == ',');

            if (points + commas == 0)
                return TryInvariant(t, out value);

            if (points + commas == 1)
            {
                int at = t.IndexOfAny(new[] { '.', ',' });
                string whole = t.Substring(0, at).TrimStart('-', '+');
                string after = t.Substring(at + 1);
                bool mayBeThousands = after.Length == 3 && after.All(char.IsDigit) && whole.Length is >= 1 and <= 3
                                      && whole.All(char.IsDigit) && whole.TrimStart('0').Length > 0;
                if (mayBeThousands)
                {
                    string asThousands = (t.Substring(0, at) + after);
                    string asDecimal = t.Substring(0, at) + "." + after;
                    problem = $"\"{t}\" could be read as {Show(asThousands)} or as {Show(asDecimal)}. "
                            + $"Type it without a thousands separator: {Show(asThousands)} or {DecimalToType(asDecimal)}.";
                    return false;
                }
                return TryInvariant(t.Replace(',', '.'), out value);
            }

            // Several separators: only the user's own convention, groups of three then one decimal separator.
            string group = culture.NumberFormat.NumberGroupSeparator;
            string dec = culture.NumberFormat.NumberDecimalSeparator;
            var pattern = new Regex("^[-+]?\\d{1,3}(" + Regex.Escape(group) + "\\d{3})+(" + Regex.Escape(dec) + "\\d+)?$");
            if (pattern.IsMatch(t))
                return TryInvariant(t.Replace(group, string.Empty).Replace(dec, "."), out value);

            problem = $"\"{t}\" is not a number written as {culture.Name} writes them (for example {1234.5.ToString("N1", culture)}). "
                    + "Type it with one decimal separator and no thousands separator.";
            return false;
        }

        private static bool TryInvariant(string text, out double value) =>
            double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);

        private static string Show(string invariantText) =>
            double.TryParse(invariantText, NumberStyles.Float, CultureInfo.InvariantCulture, out double v)
                ? v.ToString("R", CultureInfo.InvariantCulture)
                : invariantText;

        /// <summary>
        /// The decimal reading as text this rule accepts. "12.125" has three digits after the point, so it is written
        /// "12.1250". A reading such as "1" (from "1.000") is already accepted and is left as it is.
        /// </summary>
        private static string DecimalToType(string invariantText)
        {
            string shown = Show(invariantText);
            int point = shown.LastIndexOf('.');
            if (point > 0 && shown.Length == point + 4 && shown.Substring(point + 1).All(char.IsDigit))
                shown += "0";
            return shown;
        }
    }
}
