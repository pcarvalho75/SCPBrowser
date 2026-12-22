using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser.Services
{
    /// <summary>The median, the median absolute deviation and the standard deviation of a sample, by one rule for the whole program.</summary>
    public static class RobustStats
    {
        /// <summary>What a median absolute deviation is multiplied by to estimate a standard deviation of normal data.</summary>
        public const double NormalScale = 1.4826;

        /// <summary>
        /// The middle value, or the mean of the two middle values; <paramref name="ofNone"/> when there is no value. The
        /// input is not changed.
        /// </summary>
        public static double Median(IEnumerable<double> values, double ofNone = double.NaN)
        {
            double[] sorted = values.ToArray();
            if (sorted.Length == 0)
                return ofNone;
            Array.Sort(sorted);
            int middle = sorted.Length / 2;
            return sorted.Length % 2 == 1 ? sorted[middle] : (sorted[middle - 1] + sorted[middle]) / 2.0;
        }

        /// <summary>The median distance of the values from their median, not scaled; <paramref name="ofNone"/> when there is no value.</summary>
        public static double MedianAbsoluteDeviation(IReadOnlyCollection<double> values, double ofNone = double.NaN)
        {
            double median = Median(values, ofNone);
            return Median(values.Select(v => Math.Abs(v - median)), ofNone);
        }

        /// <summary>The standard deviation of a sample (n - 1); 0 for one value.</summary>
        public static double SampleDeviation(IReadOnlyCollection<double> values)
        {
            double mean = values.Average();
            return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / Math.Max(1, values.Count - 1));
        }
    }
}
