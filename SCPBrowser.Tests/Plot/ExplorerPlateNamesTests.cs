using System.Collections.Generic;
using System.Windows.Media;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer names a run's plate from the filter service's plate id to name map, the source the
    /// histogram uses, instead of pairing sorted plate ids with the colour map's key order.
    /// </summary>
    public class ExplorerPlateNamesTests
    {
        /// <summary>The plate name of each run, as the plot, the legend and the grid take it.</summary>
        private static Dictionary<string, string> Names(PeptideTicControl control) => (Dictionary<string, string>)typeof(PeptideTicControl)
            .GetMethod("GeneratePlatePerFile", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(control, null)!;

        [Fact]
        public void Plate8AndPlate10_EachRunKeepsItsOwnPlate()
        {
            Sta.Run(() =>
            {
                var control = new PeptideTicControl();

                // The plate bar lists plates by name, so "Plate 10" comes before "Plate 8"; ids sort the other way.
                control.SetPlateColorMap(new Dictionary<string, Color>
                {
                    ["Plate 10"] = Colors.SteelBlue,
                    ["Plate 8"] = Colors.IndianRed,
                });
                var runToPlateId = new Dictionary<string, int> { ["a"] = 8, ["b"] = 10, ["c"] = 8, ["d"] = 10 };
                var plateIdToName = new Dictionary<int, string> { [8] = "Plate 8", [10] = "Plate 10" };

                control.SetPlateMapping(runToPlateId, plateIdToName);
                var names = Names(control);

                foreach (var (run, plateId) in runToPlateId)
                    Assert.Equal(PeptideTicControl.PlateDisplayName(plateId, plateIdToName), names[run]);
                Assert.Equal("Plate 8", names["a"]);
                Assert.Equal("Plate 10", names["b"]);
            });
        }

        [Fact]
        public void PlateWithoutAName_FallsBackToItsId_AsTheHistogramDoes()
        {
            Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetPlateColorMap(new Dictionary<string, Color> { ["Alpha"] = Colors.SteelBlue });
                control.SetPlateMapping(
                    new Dictionary<string, int> { ["a"] = 3, ["b"] = 12 },
                    new Dictionary<int, string> { [3] = "Alpha" });

                var names = Names(control);
                Assert.Equal("Alpha", names["a"]);
                Assert.Equal("Plate 12", names["b"]);
            });
        }

        [Fact]
        public void NamesAreCopied_SoClearingTheSourceLeavesTheExplorerIntact()
        {
            Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var plateIdToName = new Dictionary<int, string> { [8] = "Plate 8" };
                control.SetPlateMapping(new Dictionary<string, int> { ["a"] = 8 }, plateIdToName);
                plateIdToName.Clear();

                Assert.Equal("Plate 8", Names(control)["a"]);
            });
        }
    }
}
