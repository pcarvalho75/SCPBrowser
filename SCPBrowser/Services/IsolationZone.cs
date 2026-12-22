using System;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The part of a cellenONE image where an object counts as an isolated cell, along the channel (the X of the image).
    /// </summary>
    public static class IsolationZone
    {
        /// <summary>
        /// True when <paramref name="x"/> is at or before the farther of the ejection and sedimentation lines, whichever that
        /// is, or before the one line the run has; without a line nothing is left out. Beyond the farther line are the nozzle
        /// and its reflections. There is no lower limit: a real cell can sit anywhere before the lines, down to the far left
        /// of the channel (the confirmed doublet 2676 is at X 35 to 87), so the zone is not the band between the two lines.
        /// </summary>
        public static bool Contains(double x, int? ejectionBound, int? sedimentationBound)
        {
            int? farther = ejectionBound.HasValue && sedimentationBound.HasValue
                ? Math.Max(ejectionBound.Value, sedimentationBound.Value)
                : ejectionBound ?? sedimentationBound;
            return farther == null || x <= farther.Value;
        }
    }
}
