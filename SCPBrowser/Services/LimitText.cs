using System;
using System.Globalization;

namespace SCPBrowser.Services
{
    /// <summary>
    /// How a limit (a q-value, a share of the blanks) is written wherever the program states it, so that one limit reads the
    /// same in a message, a report and a file: 0.01 as "0.01" and as "1%". With a decimal point unless a culture is given.
    /// </summary>
    public static class LimitText
    {
        /// <summary>The limit itself, with at most four decimals.</summary>
        public static string Number(double limit) => limit.ToString("0.####", CultureInfo.InvariantCulture);

        /// <summary>The limit as a percentage, with at most two decimals.</summary>
        public static string Percent(double limit, IFormatProvider? culture = null) =>
            (limit * 100).ToString("0.##", culture ?? CultureInfo.InvariantCulture) + "%";
    }
}
