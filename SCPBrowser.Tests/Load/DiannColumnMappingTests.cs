using System.Text.Json;
using SCPBrowser.Services;

namespace SCPBrowser.Tests.Load;

/// <summary>
/// The import, its preview, the project load and the parquet reference read a DIA-NN report through one column
/// mapping, equal field for field to the one each of them built before, and stored the same way with an import.
/// </summary>
public sealed class DiannColumnMappingTests
{
    /// <summary>The mapping the import, its preview, the load, the reference dialog and the report writer each built.</summary>
    private static ColumnMapping FormerMapping() => new()
    {
        RawFileColumn = "Run",
        ProteinGroupColumn = "Protein.Group",
        PeptideColumn = "Stripped.Sequence",
        TotalIonCurrentColumn = "Precursor.Quantity",
    };

    [Fact]
    public void TheDefaultIsTheMappingEveryReaderBuiltAndIsStoredTheSameWay()
    {
        var mapping = ColumnMapping.CreateDiannDefault();

        Assert.Equal("Run", mapping.RawFileColumn);
        Assert.Equal("Protein.Group", mapping.ProteinGroupColumn);
        Assert.Equal(ColumnMapping.DefaultPeptideColumn, mapping.PeptideColumn);
        Assert.Equal(ColumnMapping.DefaultQuantityColumn, mapping.TotalIonCurrentColumn);
        // The import records the mapping as JSON: the text is the one stored before.
        Assert.Equal(JsonSerializer.Serialize(FormerMapping()), JsonSerializer.Serialize(mapping));
    }

    [Fact]
    public void EachCallGivesItsOwnMapping()
    {
        var first = ColumnMapping.CreateDiannDefault();
        first.PeptideColumn = "Modified.Sequence";

        Assert.Equal(ColumnMapping.DefaultPeptideColumn, ColumnMapping.CreateDiannDefault().PeptideColumn);
    }
}
