using System.Globalization;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Filters;

public sealed class ProteinFilterTextTests
{
    [Theory]
    [InlineData(0.01, 2, 3, "Global.PG.Q.Value", true, false, SearchEngines.DiaNn,
        "Protein groups filtered at Global.PG.Q.Value <= 0.01 with at least 2 peptides. " +
        "The co-eluting fragment filter does not apply to DIA-NN files.")]
    [InlineData(-1, 1, 0, "group_q", true, true, SearchEngines.Orion,
        "Not filtered by protein q-value (filtering disabled).")]
    [InlineData(-1, 1, 0, null, true, false, SearchEngines.Orion,
        "Not filtered by protein q-value (no protein q-values in this input).")]
    [InlineData(0.01, 2, 0, null, false, false, SearchEngines.Orion,
        "Not filtered by protein q-value (no protein q-values in this input). " +
        "Minimum peptides could not be applied (no peptide lists in this input).")]
    [InlineData(-1, 2, 0, "group_q", true, true, SearchEngines.Orion,
        "Protein groups filtered to those with at least 2 peptides. Not filtered by protein q-value (filtering disabled).")]
    [InlineData(0.01, 1, 3, "group_q", true, false, SearchEngines.Orion,
        "Protein groups filtered at group_q <= 0.01. Co-eluting fragment counts are unavailable in this input.")]
    [InlineData(0.01, 1, 3, "group_q", true, true, SearchEngines.Orion,
        "Protein groups filtered at group_q <= 0.01. " +
        "After Orion's identification q-value cut, identifications with fewer than 3 measured co-eluting fragments (evidence_fragments) were removed. " +
        "Unmeasured identifications were retained. The original q-values were retained, so the FDR is a nominal bound on the kept list. " +
        "Protein groups with no identifications left in any run were removed. A protein group that keeps an identification in one run is counted, with its quantity, in every run where Orion lists it, also where none of its identifications has the minimum. Protein quantities are reported as Orion computed them.")]
    public void MethodsDescribeOnlyTheAvailableFilters(double q, int peptides, int fragments, string? qColumn,
        bool hasPeptideLists, bool hasFragmentCounts, string engine, string expected)
    {
        var values = new ProteinFilterValues(q, peptides, fragments);
        Assert.Equal(expected, ProteinFilterText.Build(values, qColumn, hasPeptideLists, hasFragmentCounts, engine));
    }

    [Fact]
    public void MethodsKeepTheCutoffInInvariantNotation()
    {
        var original = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("pt-BR");
            Assert.Equal("Protein groups filtered at group_q <= 0.001 with at least 4 peptides.",
                ProteinFilterText.Build(new ProteinFilterValues(0.001, 4, 0), "group_q", true, true, SearchEngines.Orion));
        }
        finally
        {
            CultureInfo.CurrentCulture = original;
        }
    }
}
