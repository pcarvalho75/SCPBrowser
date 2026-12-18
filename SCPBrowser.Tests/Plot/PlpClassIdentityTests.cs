using System.Collections;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// A PLP class is the pair of labels its runs carry. Two pairs whose labels join to the same text must stay two
    /// classes in the file PatternLab reads, each class name must stand for one pair, and a name the file cannot keep
    /// apart is refused rather than written.
    /// </summary>
    public sealed class PlpClassIdentityTests : IDisposable
    {
        private readonly string _folder = Path.Combine(Path.GetTempPath(), "PlpClassIdentity_" + Guid.NewGuid().ToString("N"));

        public PlpClassIdentityTests() => Directory.CreateDirectory(_folder);

        public void Dispose()
        {
            try { Directory.Delete(_folder, recursive: true); } catch (IOException) { }
        }

        private static readonly PLPExportOptions ConditionThenPlate = new()
        {
            PrimaryLabelMode = PLPLabelMode.BioCondition,
            SecondaryLabelMode = PLPLabelMode.Plate,
        };

        /// <summary>Runs with the given (condition, plate) pairs, one protein each, plate ids in order of first use.</summary>
        private static (List<string> Runs, ProteomicsData Data, Dictionary<string, int> RunPlate, Dictionary<int, string> PlateName)
            Project(params (string Run, string Condition, string Plate)[] runs)
        {
            var data = new ProteomicsData();
            var quant = new Dictionary<string, double>();
            var runPlate = new Dictionary<string, int>();
            var plateName = new Dictionary<int, string>();
            foreach (var (run, condition, plate) in runs)
            {
                quant[run] = 10 + quant.Count;
                data.BiologicalConditionPerFile[run] = condition;
                int plateId = plateName.FirstOrDefault(p => p.Value == plate).Key;
                if (plateId == 0)
                {
                    plateId = plateName.Count + 1;
                    plateName[plateId] = plate;
                }
                runPlate[run] = plateId;
            }
            data.ProteinQuantMatrix["P1"] = quant;
            return (runs.Select(r => r.Run).ToList(), data, runPlate, plateName);
        }

        /// <summary>
        /// Writes the PLP file through the export and reads it back with PatternLab's own reader: the class names it
        /// holds and the class each run is in. The test project has no reference to PatternTools, so this goes by
        /// reflection.
        /// </summary>
        private (Dictionary<int, string> Names, Dictionary<string, int> ClassOfRun) ExportAndRead(
            (List<string> Runs, ProteomicsData Data, Dictionary<string, int> RunPlate, Dictionary<int, string> PlateName) project)
        {
            string path = Path.Combine(_folder, Guid.NewGuid().ToString("N") + ".plp");
            var export = typeof(PLPExportService).GetMethod(nameof(PLPExportService.Export))!;
            export.Invoke(null, new object?[]
            {
                project.Runs, project.Data, ConditionThenPlate, null, project.RunPlate, project.PlateName, null, path, null
            });

            var plpType = export.ReturnType;
            object plp = Activator.CreateInstance(plpType, new FileInfo(path))!;
            object matrix = plpType.GetProperty("MySparseMatrix")!.GetValue(plp)!;
            var names = new Dictionary<int, string>((Dictionary<int, string>)matrix.GetType().GetProperty("ClassDescriptionDictionary")!.GetValue(matrix)!);
            var classOfRun = new Dictionary<string, int>();
            foreach (object row in (IEnumerable)matrix.GetType().GetProperty("theMatrixInRows")!.GetValue(matrix)!)
                classOfRun[(string)row.GetType().GetProperty("FileName")!.GetValue(row)!] = (int)row.GetType().GetProperty("Lable")!.GetValue(row)!;
            return (names, classOfRun);
        }

        private static PLPExportSummary Summary(
            (List<string> Runs, ProteomicsData Data, Dictionary<string, int> RunPlate, Dictionary<int, string> PlateName) project) =>
            PLPExportService.GetExportSummary(project.Runs, project.Data, ConditionThenPlate, null, project.RunPlate, project.PlateName);

        [Fact]
        public void LabelPairsThatJoinToOneText_ExportAsTwoClasses()
        {
            var project = Project(("r1", "A_B", "C"), ("r2", "A", "B_C"), ("r3", "A_B", "C"));

            var (names, classOfRun) = ExportAndRead(project);

            Assert.Equal(2, names.Count);
            Assert.Equal(2, names.Values.Distinct().Count());
            Assert.Equal(classOfRun["r1"], classOfRun["r3"]);
            Assert.NotEqual(classOfRun["r1"], classOfRun["r2"]);

            var summary = Summary(project);
            Assert.Equal(2, summary.ClassBreakdown.Count);
            Assert.Equal(new[] { 1, 2 }, summary.ClassBreakdown.Values.OrderBy(n => n));
            Assert.Equal(3, summary.TotalRuns);
        }

        [Fact]
        public void ClassNames_ThatDoNotClash_KeepTheUnderscoreNames()
        {
            var project = Project(("r1", "Treated", "Plate_1"), ("r2", "Control", "Plate_1"), ("r3", "Treated", "Plate_2"));

            var (names, classOfRun) = ExportAndRead(project);

            Assert.Equal(new[] { "Control_Plate_1", "Treated_Plate_1", "Treated_Plate_2" }, names.OrderBy(n => n.Key).Select(n => n.Value));
            Assert.Equal("Treated_Plate_1", names[classOfRun["r1"]]);
            Assert.Equal("Control_Plate_1", names[classOfRun["r2"]]);
            Assert.Equal("Treated_Plate_2", names[classOfRun["r3"]]);
        }

        [Fact]
        public void ClassNames_ThatClash_AreNamedApartAndReadBackToTheirPair()
        {
            var project = Project(("r1", "A_B", "C"), ("r2", "A", "B_C"), ("r3", "X", "Y"));

            var (names, classOfRun) = ExportAndRead(project);

            // One separator for every class of the export, so the names read alike.
            Assert.Equal("A_B / C", names[classOfRun["r1"]]);
            Assert.Equal("A / B_C", names[classOfRun["r2"]]);
            Assert.Equal("X / Y", names[classOfRun["r3"]]);

            var summary = Summary(project);
            Assert.Null(summary.ClassNameConflict);
            Assert.Equal(new PLPClassKey("A_B", "C"), summary.ClassLabels["A_B / C"]);
            Assert.Equal(new PLPClassKey("A", "B_C"), summary.ClassLabels["A / B_C"]);
            Assert.Equal(new PLPClassKey("X", "Y"), summary.ClassLabels["X / Y"]);
            Assert.Equal(1, summary.ClassBreakdown["A_B / C"]);
        }

        [Fact]
        public void ClassNames_ThatClashUnderEverySeparator_AreRefused()
        {
            // (A_B, C) and (A, B_C) clash when joined with "_"; (D / E, F) and (D, E / F) clash when joined with " / ".
            var project = Project(("r1", "A_B", "C"), ("r2", "A", "B_C"), ("r3", "D / E", "F"), ("r4", "D", "E / F"));

            var summary = Summary(project);
            Assert.NotNull(summary.ClassNameConflict);
            Assert.Contains("(A_B, C)", summary.ClassNameConflict);
            Assert.Contains("(A, B_C)", summary.ClassNameConflict);
            Assert.Empty(summary.ClassBreakdown);

            var refused = Assert.Throws<InvalidOperationException>(() => ThrowingBuild(project));
            Assert.Equal(summary.ClassNameConflict, refused.Message);
            Assert.Empty(Directory.GetFiles(_folder));
        }

        /// <summary>
        /// The PLP file keeps one tab-separated line per class name, and PatternLab's reader fails on a "|" in a name:
        /// such a label would give a file that does not read back, so it is refused before anything is written.
        /// </summary>
        [Theory]
        [InlineData("A\tB")]
        [InlineData("A\nB")]
        [InlineData("A\rB")]
        [InlineData("A|B")]
        public void ALabelAClassNameCannotHold_IsRefused(string label)
        {
            var project = Project(("r1", label, "C"), ("r2", "D", "E"));

            var summary = Summary(project);
            Assert.NotNull(summary.ClassNameConflict);
            Assert.Contains("which a PLP class name cannot hold", summary.ClassNameConflict);
            Assert.Empty(summary.ClassBreakdown);

            var refused = Assert.Throws<InvalidOperationException>(() => ThrowingBuild(project));
            Assert.Equal(summary.ClassNameConflict, refused.Message);
            Assert.Empty(Directory.GetFiles(_folder));
        }

        /// <summary>Runs the export and unwraps the exception reflection wraps around a refusal.</summary>
        private object? ThrowingBuild(
            (List<string> Runs, ProteomicsData Data, Dictionary<string, int> RunPlate, Dictionary<int, string> PlateName) project)
        {
            try
            {
                return ExportAndRead(project);
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException != null)
            {
                throw ex.InnerException;
            }
        }
    }
}
