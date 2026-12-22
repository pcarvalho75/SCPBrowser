using System.Globalization;

namespace SCPBrowser.Services
{
    /// <summary>A count with its noun in the right number: "1 run", "2 runs", "1,234 runs".</summary>
    internal static class CountText
    {
        /// <summary>The noun for <paramref name="count"/>; the plural is the noun with an s unless given.</summary>
        public static string Noun(long count, string one, string? many = null) => count == 1 ? one : many ?? one + "s";

        /// <summary>The count, in the format of Windows, and its noun.</summary>
        public static string Of(long count, string one, string? many = null) =>
            count.ToString("N0", CultureInfo.CurrentCulture) + " " + Noun(count, one, many);
    }
}
