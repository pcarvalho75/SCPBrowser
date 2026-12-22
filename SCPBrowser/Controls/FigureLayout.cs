using System;
using System.Collections.Generic;
using System.Linq;

namespace SCPBrowser
{
    /// <summary>Layout rules the identification plots share, so a box plot and a bar chart of one panel follow the same ones.</summary>
    internal static class FigureLayout
    {
        /// <summary>
        /// The steps an axis of counts can take near <paramref name="rough"/>: 1, 2, 2.5, 5 and 10 times the power of ten
        /// below it, in ascending order, without those that are no whole number. The axis writes whole numbers, so a step
        /// of 2.5 would label its lines 3, 5, 8, 10. Always at least one step, 1.
        /// </summary>
        public static IReadOnlyList<double> WholeSteps(double rough)
        {
            if (!(rough > 0) || double.IsInfinity(rough))
                return [1];
            double magnitude = Math.Pow(10, Math.Floor(Math.Log10(rough)));
            // From 10 up every one of them is whole; below, the products are exact and compare as such.
            var steps = new[] { 1.0, 2.0, 2.5, 5.0, 10.0 }.Select(nice => nice * magnitude)
                .Where(step => step >= 1 && (step >= 10 || step == Math.Floor(step))).ToList();
            return steps.Count > 0 ? steps : [1];
        }

        /// <summary>
        /// The centre of a figure's title in the row it shares with the legend: over the plot, or as far left as the legend
        /// (which starts at <paramref name="legendLeft"/>; null without one) makes it go.
        /// </summary>
        public static double TitleCentre(double plotLeft, double plotWidth, double titleWidth, double? legendLeft)
        {
            double centre = plotLeft + plotWidth / 2;
            if (legendLeft is not double left || centre + titleWidth / 2 <= left - TitleGap)
                return centre;
            return Math.Max(plotLeft + titleWidth / 2, (plotLeft + left - TitleGap) / 2);
        }

        /// <summary>The space kept between the title and the legend.</summary>
        public const double TitleGap = 12;
    }
}
