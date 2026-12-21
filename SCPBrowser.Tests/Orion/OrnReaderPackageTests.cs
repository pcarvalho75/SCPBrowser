using System.Diagnostics;
using OrionMS.OrnReading;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Orion's .orn files are read only through Orion's own package, OrionMS.OrnReader. Its major version follows the
/// result format (3.x reads orionms.result/3), and it pins Parquet.Net 6.1.0, the version the DIA-NN reader was checked
/// against; a different version of either is a deliberate upgrade with its own checks, not a side effect of a restore.
/// </summary>
public class OrnReaderPackageTests
{
    [Fact]
    public void ProgramReadsOrionFilesThroughVersionThreeOfThePackage()
    {
        Assert.Equal("OrionMS.OrnReading", typeof(OrnFile).Assembly.GetName().Name);
        Assert.Equal("3.3.0", PackageVersion(typeof(OrnFile)));   // Orion's matrix rules (OrnMatrix, since 3.1.0), the Orion 1.0.0.13 column catalog and the evidence_fragments rule (3.3.0)
        Assert.Equal("6.1.0", PackageVersion(typeof(Parquet.ParquetReader)));
    }

    [Fact]
    public void PackageAssemblySitsBesideTheProgram()
    {
        var program = Path.GetDirectoryName(typeof(SCPBrowser.App).Assembly.Location)!;
        Assert.True(File.Exists(Path.Combine(program, "OrionMS.OrnReading.dll")), $"OrionMS.OrnReading.dll is not in {program}");
    }

    // The assembly version of Parquet.Net stays at 6.0.0.0 across its 6.x releases; the product version is the package's.
    private static string? PackageVersion(Type type) =>
        FileVersionInfo.GetVersionInfo(type.Assembly.Location).ProductVersion?.Split('+')[0];
}
