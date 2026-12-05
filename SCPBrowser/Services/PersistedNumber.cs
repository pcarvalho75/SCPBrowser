using System;
using System.Globalization;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Text for numbers a project or a setting keeps, and for numbers a user types where either decimal separator may
    /// be used. A project travels between computers in different cultures, so a number is always written in the
    /// invariant culture ("0.05"), and read so that the text an older version wrote in the user's culture ("0,05" under
    /// pt-BR or de-DE) gives the same value. Written numbers never carry a thousands separator, so a lone comma is a
    /// decimal separator, and "0.05" never reads as 5.
    /// </summary>
    public static class PersistedNumber
    {
        /// <summary>The invariant text of <paramref name="value"/>, exact enough to read back the same double.</summary>
        public static string Write(double value) => value.ToString("R", CultureInfo.InvariantCulture);

        /// <summary>The invariant text of <paramref name="value"/>.</summary>
        public static string Write(int value) => value.ToString(CultureInfo.InvariantCulture);

        /// <summary>
        /// Reads a number written by <see cref="Write(double)"/>, by an older version in any culture, or typed with a
        /// point or a comma as the decimal separator. Text with both separators, or with more than one comma, is not a
        /// number this program writes and is refused rather than guessed.
        /// </summary>
        public static bool TryRead(string text, out double value)
        {
            value = 0;
            if (string.IsNullOrWhiteSpace(text))
                return false;
            string t = text.Trim();
            int commas = t.Split(',').Length - 1;
            if (commas > 1 || (commas == 1 && t.Contains('.')))
                return false;
            if (commas == 1)
                t = t.Replace(',', '.');
            return double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
        }

        /// <summary>Reads a whole number written by <see cref="Write(int)"/> or by an older version in any culture.</summary>
        public static bool TryRead(string text, out int value)
        {
            value = 0;
            return !string.IsNullOrWhiteSpace(text)
                && int.TryParse(text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
    }
}
