using System.Collections.Generic;

namespace SCPBrowser.Services
{
    /// <summary>The name a plate is shown with, the same in the Explorer, the histograms, their legends and the exports.</summary>
    public static class PlateNames
    {
        /// <summary>The registered name of the plate, or "Plate {id}" when the id has none.</summary>
        public static string Of(int plateId, IReadOnlyDictionary<int, string>? names) =>
            names != null && names.TryGetValue(plateId, out var name) ? name : $"Plate {plateId}";
    }
}
