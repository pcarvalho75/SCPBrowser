namespace SCPBrowser.Services
{
    /// <summary>Small statistics the services share.</summary>
    public static class Stats
    {
        /// <summary>
        /// The middle value, or the mean of the two middle values; <paramref name="ofNone"/> when there is no value.
        /// </summary>
        public static double Median(IEnumerable<double> values, double ofNone = double.NaN)
        {
            var sorted = values.ToArray();
            Array.Sort(sorted);
            int middle = sorted.Length / 2;
            return sorted.Length == 0 ? ofNone
                : sorted.Length % 2 == 1 ? sorted[middle]
                : (sorted[middle - 1] + sorted[middle]) / 2;
        }
    }
}
