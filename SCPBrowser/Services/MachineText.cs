using System;
using System.Globalization;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Reading values that a program wrote, not a person: they read the same whatever the culture of this computer.
    /// A quantity a report stores as text is read with the invariant culture (a dot decimal, no thousands separator, so
    /// "1,5" is refused rather than read as 15); a date the program stored is read in its round-trip form. What a person
    /// types stays with the local culture and does not come here.
    /// </summary>
    public static class MachineText
    {
        /// <summary>
        /// A quantity from a report column. Text is read invariantly; any other value (a number column) is read back
        /// from its own text in the current culture, which formats and parses it the same way, so its value is kept to
        /// the bit as before. False for null or text that is not a number.
        /// </summary>
        public static bool TryParseQuantity(object? value, out double quantity)
        {
            quantity = 0;
            return value switch
            {
                null => false,
                string text => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out quantity)
                    && double.IsFinite(quantity),
                _ => double.TryParse(value.ToString(), out quantity)
            };
        }

        /// <summary>
        /// A date the program stored in its round-trip form ("o"), read invariantly. Text an older version stored in the
        /// culture of its computer is read in the current culture, as it was before.
        /// </summary>
        public static DateTime ParseStoredDate(string text) =>
            TryParseRoundTripDate(text, out var date) ? date : DateTime.Parse(text, CultureInfo.CurrentCulture);

        // The forms the program writes: the round-trip form, and ISO 8601 dates with or without a time.
        private static readonly string[] RoundTripForms = { "o", "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss", "yyyy-MM-dd HH:mm:ss" };

        /// <summary>
        /// A date in a form the program writes (the round-trip form "o", or an ISO 8601 date), read invariantly; false
        /// for any other text, which is never guessed at in another culture's order of day and month.
        /// </summary>
        public static bool TryParseRoundTripDate(string? text, out DateTime date)
        {
            date = default;
            return !string.IsNullOrWhiteSpace(text)
                && DateTime.TryParseExact(text.Trim(), RoundTripForms, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out date);
        }
    }
}
