using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OrionMS.OrnReading;
using Parquet;
using Parquet.Schema;

namespace SCPBrowser.Tests.Infrastructure;

/// <summary>
/// Writes small synthetic Orion results (.orn) for tests. Every value is made up, so the files may live in a public
/// suite; nothing is taken from a real result. The layout is what OrionMS.OrnReader accepts: one Parquet row group per
/// run with the columns and kinds of <see cref="OrnColumnCatalog"/>, an <c>orionms.result/3</c> footer that indexes
/// the runs, the search settings (<c>identification_q_limit</c>, which Identified mode needs) in
/// <c>orionms.run_metadata</c>, and, when asked, a gzip and base64 FASTA in <c>orionms.fasta/1</c>. Tests read these
/// files only through the package (<see cref="OrnFile"/>): this class writes, it never parses.
/// <para>
/// The standard result (<see cref="Rows"/>) has 3 runs, 19 stored rows and 16 identifications at the search's 1%
/// limit (5, 7 and 4 per run). Its four protein groups each have a gene: <see cref="GroupA"/>, <see cref="GroupB"/>,
/// <see cref="GroupC"/> and <see cref="GroupK"/> (KRT1, a contaminant). Rows the package leaves out of Identified:
/// a decoy and a row at q 0.03 (run 1), a row not admitted (run 2). Rows it keeps that Orion's own rules treat apart:
/// </para>
/// <list type="bullet">
/// <item>run 1: GLNDTFAVK with group_q_cohort 0.02; TDLAGNEVYK under group B only;</item>
/// <item>run 2: VTYEGSAIR at q 0.008; QPESLWNIR with q_cohort 0.02; TDLAGNEVYK under groups B and C, the only
/// evidence of C, whose quantity state is NoIdentifiedPrecursor; PLMNEGHTK with an empty protein group (genes and
/// accessions of A and B, group q values NaN, state NoPrivateWitness, as Orion writes such rows);</item>
/// <item>run 3: group A seen only through a row added by Parallax; group B at group_q 0.02; QPESLWNIR with a NaN
/// quantity (quantity_state 0, which Orion writes exactly when the quantity is NaN); KRT1 as a first-pass-carry row
/// (identified, not added) whose group quantity is DisconnectedComponentNotPrimary.</item>
/// </list>
/// <para>
/// As in Orion's Parallax results, q_cohort is NaN except on the added row, and group_q_cohort is one value per group
/// (the failing row above is the one exception, so that one row tests the rule). Protein-group quantities are one
/// value per group and run: A 1500, 1600, 1200; B 5000, 5200, 4800; C none; KRT1 800, 900, none.
/// </para>
/// </summary>
public static class OrnFixture
{
    /// <summary>
    /// One stored row: a precursor (peptide and charge) in a run, with what Orion reports for it. The group's values
    /// (group q, group quantity and its state) are the group's in that run, repeated on each of its rows.
    /// </summary>
    public sealed record Row(
        string Run, string Peptide, int Charge, string ProteinGroup, string Genes, double Q, float Quantity,
        double GroupQ, double GroupQCohort, float ProteinGroupQuantity, string ProteinGroupQuantityState = Available,
        byte Decoy = 0, byte Admission = 1, double QCohort = double.NaN, string Provenance = OrnProvenance.Retained,
        string? MappedAccessions = null, byte? EvidenceFragments = null);

    /// <summary>A protein of the embedded FASTA.</summary>
    public sealed record FastaProtein(string Accession, string EntryName, string Description, string Gene, string Sequence);

    /// <summary>What to write. The defaults give the standard result with provenance and an embedded FASTA.</summary>
    public sealed record Options
    {
        /// <summary>The stored rows, grouped by run in the order the runs first appear; null for <see cref="Rows"/>.</summary>
        public IReadOnlyList<Row>? Rows { get; init; }

        /// <summary>Whether the file has a provenance column (a Parallax result).</summary>
        public bool Provenance { get; init; } = true;

        /// <summary>Whether the FASTA is embedded.</summary>
        public bool EmbedFasta { get; init; } = true;

        /// <summary>The search's identification q limit, recorded in the run metadata.</summary>
        public double IdentificationQ { get; init; } = 0.01;

        /// <summary>Whether the file has an evidence_fragments column (each row's <see cref="Row.EvidenceFragments"/>, null for a missing cell).</summary>
        public bool Fragments { get; init; }

        /// <summary>The Orion version recorded in each run's metadata.</summary>
        public string OrionVersion { get; init; } = "1.0.0.7";
    }

    public const string Available = "Available";
    public const string NoIdentifiedPrecursor = "NoIdentifiedPrecursor";
    public const string DisconnectedComponentNotPrimary = "DisconnectedComponentNotPrimary";
    public const string NoPrivateWitness = "NoPrivateWitness";

    public const string Run1 = "Cell_01", Run2 = "Cell_02", Run3 = "Cell_03";
    public static readonly IReadOnlyList<string> Runs = [Run1, Run2, Run3];

    public const string GroupA = "Q9FX01", GroupB = "Q9FX02", GroupC = "Q9FX03", GroupK = "Q9FX04";

    /// <summary>The file name the embedded FASTA records.</summary>
    public const string FastaName = "fixture.fasta";

    /// <summary>The four made-up proteins of the embedded FASTA; each target peptide of <see cref="Rows"/> is in its proteins' sequences.</summary>
    public static readonly IReadOnlyList<FastaProtein> FastaProteins =
    [
        new(GroupA, "FXGA_SYNTH", "Fixture protein alpha", "FXGA", "MAEFVLTGHKLSDQWNPERVTYEGSAIRWEDLYTPSKPLMNEGHTKGSW"),
        new(GroupB, "FXGB_SYNTH", "Fixture protein beta", "FXGB", "MGLNDTFAVKQPESLWNIRTDLAGNEVYKPLMNEGHTKAEW"),
        new(GroupC, "FXGC_SYNTH", "Fixture protein gamma", "FXGC", "MKTDLAGNEVYKAPMWPHESGLRQDFTNSAW"),
        new(GroupK, "K1_SYNTH", "Fixture keratin type II", "KRT1", "MSRSYGTEQLAKNVQDLFEGRGGSSGGGY"),
    ];

    /// <summary>The standard result's stored rows (see the class summary).</summary>
    public static readonly IReadOnlyList<Row> Rows =
    [
        new(Run1, "AEFVLTGHK", 2, GroupA, "FXGA", 0.001, 1000f, 0.001, 0.001, 1500f),
        new(Run1, "LSDQWNPER", 2, GroupA, "FXGA", 0.002, 2000f, 0.001, 0.001, 1500f),
        new(Run1, "GLNDTFAVK", 2, GroupB, "FXGB", 0.001, 4000f, 0.001, 0.02, 5000f),
        new(Run1, "TDLAGNEVYK", 2, GroupB, "FXGB", 0.003, 3000f, 0.001, 0.001, 5000f, MappedAccessions: GroupB + ";" + GroupC),
        new(Run1, "SYGTEQLAK", 2, GroupK, "KRT1", 0.004, 800f, 0.002, 0.002, 800f),
        new(Run1, "KHGTLVFEAK", 2, "DECOY_" + GroupA, "", 0.004, 500f, 0.003, 0.003, float.NaN, NoIdentifiedPrecursor,
            Decoy: 1, Provenance: OrnProvenance.NotApplicable),
        new(Run1, "WEDLYTPSK", 2, GroupA, "FXGA", 0.03, 600f, 0.001, 0.001, 1500f),

        new(Run2, "AEFVLTGHK", 2, GroupA, "FXGA", 0.001, 1100f, 0.002, 0.001, 1600f),
        new(Run2, "VTYEGSAIR", 3, GroupA, "FXGA", 0.008, 900f, 0.002, 0.001, 1600f),
        new(Run2, "QPESLWNIR", 2, GroupB, "FXGB", 0.002, 4500f, 0.001, 0.001, 5200f, QCohort: 0.02),
        new(Run2, "TDLAGNEVYK", 2, GroupB, "FXGB", 0.002, 2500f, 0.001, 0.001, 5200f, MappedAccessions: GroupB + ";" + GroupC),
        new(Run2, "TDLAGNEVYK", 3, GroupC, "FXGC", 0.005, 700f, 0.004, 0.004, float.NaN, NoIdentifiedPrecursor,
            MappedAccessions: GroupB + ";" + GroupC),
        new(Run2, "SYGTEQLAK", 2, GroupK, "KRT1", 0.001, 900f, 0.001, 0.002, 900f),
        new(Run2, "NVQDLFEGR", 2, GroupK, "KRT1", 0.002, 400f, 0.001, 0.002, 900f, Admission: 0, Provenance: OrnProvenance.NotAdmitted),
        new(Run2, "PLMNEGHTK", 2, "", "FXGA;FXGB", 0.003, 300f, double.NaN, double.NaN, float.NaN, NoPrivateWitness,
            MappedAccessions: GroupA + ";" + GroupB),

        new(Run3, "LSDQWNPER", 2, GroupA, "FXGA", 0.002, 1200f, 0.003, 0.001, 1200f, QCohort: 0.004, Provenance: OrnProvenance.Added),
        new(Run3, "GLNDTFAVK", 2, GroupB, "FXGB", 0.001, 3800f, 0.02, 0.001, 4800f),
        new(Run3, "QPESLWNIR", 2, GroupB, "FXGB", 0.004, float.NaN, 0.02, 0.001, 4800f),
        new(Run3, "SYGTEQLAK", 2, GroupK, "KRT1", 0.002, 700f, 0.001, 0.002, float.NaN, DisconnectedComponentNotPrimary,
            Provenance: OrnProvenance.FirstPassCarry),
    ];

    /// <summary>Writes an Orion result to <paramref name="path"/>; with no options, the standard result.</summary>
    public static void Write(string path, Options? options = null) =>
        Task.Run(() => WriteAsync(path, options ?? new Options(), "orionms.result/3")).GetAwaiter().GetResult();

    /// <summary>The standard result without a provenance column and without an embedded FASTA.</summary>
    public static void WriteTwin(string path) => Write(path, new Options { Provenance = false, EmbedFasta = false });

    /// <summary>
    /// The standard result declared as another result format (<c>orionms.result/4</c>), which the package refuses
    /// with its own message.
    /// </summary>
    public static void WriteRefused(string path) =>
        Task.Run(() => WriteAsync(path, new Options(), "orionms.result/4")).GetAwaiter().GetResult();

    private static async Task WriteAsync(string path, Options options, string format)
    {
        IReadOnlyList<Row> rows = options.Rows ?? Rows;
        List<string> runs = rows.Select(r => r.Run).Distinct().ToList();

        // Each column as its field and the writer of one run's values; the kinds follow OrnColumnCatalog.
        var columns = new List<(DataField Field, Func<ParquetRowGroupWriter, Row[], Task> Write)>();
        void Text(string name, Func<Row, string> value)
        {
            var field = new DataField<string>(name);
            columns.Add((field, (group, part) => group.WriteAsync(field, part.Select(value).ToArray())));
        }
        void Number<T>(string name, Func<Row, T> value) where T : struct
        {
            var field = new DataField<T?>(name);
            columns.Add((field, (group, part) => group.WriteAsync(field, new ReadOnlyMemory<T?>(part.Select(r => (T?)value(r)).ToArray()))));
        }

        Text(OrnColumnCatalog.Names.Run, r => r.Run);
        Text(OrnColumnCatalog.Names.Precursor, r => r.Peptide + r.Charge.ToString(CultureInfo.InvariantCulture));
        Text(OrnColumnCatalog.Names.Peptidoform, r => r.Peptide);
        Text(OrnColumnCatalog.Names.CleanedPeptide, r => r.Peptide);
        Number(OrnColumnCatalog.Names.Charge, r => r.Charge);
        Number(OrnColumnCatalog.Names.Decoy, r => r.Decoy);
        Number(OrnColumnCatalog.Names.Q, r => r.Q);
        Number(OrnColumnCatalog.Names.QCohort, r => r.QCohort);
        Number(OrnColumnCatalog.Names.Admission, r => r.Admission);
        Text(OrnColumnCatalog.Names.MappedAccessions, r => r.MappedAccessions ?? r.ProteinGroup);
        Text(OrnColumnCatalog.Names.Genes, r => r.Genes);
        Text(OrnColumnCatalog.Names.ProteinGroup, r => r.ProteinGroup);
        Number(OrnColumnCatalog.Names.UniquePeptide, r => (byte)((r.MappedAccessions ?? r.ProteinGroup).Contains(';') ? 0 : 1));
        Number(OrnColumnCatalog.Names.GroupQ, r => r.GroupQ);
        Number(OrnColumnCatalog.Names.GroupQCohort, r => r.GroupQCohort);
        Number(OrnColumnCatalog.Names.Quantity, r => r.Quantity);
        Number(OrnColumnCatalog.Names.QuantityState, r => (byte)(float.IsNaN(r.Quantity) ? 0 : 1));
        Number(OrnColumnCatalog.Names.ProteinGroupQuantity, r => r.ProteinGroupQuantity);
        // Without this column the package refuses the file as one written by an older Orion.
        Text(OrnColumnCatalog.Names.ProteinGroupQuantityState, r => r.ProteinGroupQuantityState);
        if (options.Provenance)
            Text(OrnColumnCatalog.Provenance.Id, r => r.Provenance);
        if (options.Fragments)
        {
            var field = new DataField<byte?>(OrnColumnCatalog.EvidenceFragments.Id);
            columns.Add((field, (group, part) => group.WriteAsync(field, new ReadOnlyMemory<byte?>(part.Select(r => r.EvidenceFragments).ToArray()))));
        }

        JsonObject Metadata() => new()
        {
            ["schema"] = "orionms.report-metadata/2",
            ["values"] = new JsonObject { ["q_value_threshold"] = options.IdentificationQ.ToString(CultureInfo.InvariantCulture) },
            ["parameters"] = new JsonObject { ["identification_q_limit"] = options.IdentificationQ },
            ["context"] = new JsonObject { ["build"] = new JsonObject { ["version"] = options.OrionVersion } },
        };

        var index = new JsonArray();
        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(new ParquetSchema(columns.Select(c => (Field)c.Field).ToArray()), stream);
        for (int g = 0; g < runs.Count; g++)
        {
            Row[] part = rows.Where(r => r.Run == runs[g]).ToArray();
            using (var group = writer.CreateRowGroup())
                foreach (var column in columns)
                    await column.Write(group, part);
            index.Add(new JsonObject
            {
                ["run"] = runs[g],
                ["row_group_first"] = g,
                ["row_group_count"] = 1,
                ["row_count"] = part.Length,
                ["stored_q_max"] = 0.05,
                ["report_metadata"] = Metadata(),
                ["columns"] = new JsonArray(columns.Select(c => (JsonNode?)c.Field.Name).ToArray()),
            });
        }

        var footer = new Dictionary<string, string>
        {
            [format] = new JsonObject
            {
                ["schema"] = format,
                ["plan_sha256"] = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", runs)))),
                ["result_rows"] = "q_0_05",
                ["runs"] = index,
            }.ToJsonString(),
            ["orionms.run_metadata"] = Metadata().ToJsonString(),
        };
        if (options.EmbedFasta)
            footer["orionms.fasta/1"] = FastaFooter();
        writer.CustomMetadata = footer;
    }

    /// <summary>The FASTA text of <see cref="FastaProteins"/>, with UniProt's header layout.</summary>
    public static string FastaText()
    {
        var text = new StringBuilder();
        foreach (var p in FastaProteins)
            text.Append($">sp|{p.Accession}|{p.EntryName} {p.Description} OS=Synthetic OX=0 GN={p.Gene} PE=1 SV=1\n{p.Sequence}\n");
        return text.ToString();
    }

    private static string FastaFooter()
    {
        byte[] bytes = Encoding.ASCII.GetBytes(FastaText());
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal, leaveOpen: true))
            gzip.Write(bytes);
        return new JsonObject
        {
            ["schema"] = "orionms.fasta/1",
            ["status"] = "available",
            ["reason"] = null,
            ["fasta"] = new JsonObject
            {
                ["name"] = FastaName,
                ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes)),
                ["size_bytes"] = bytes.Length,
            },
            ["compression"] = "gzip",
            ["encoding"] = "base64",
            ["compressed_bytes"] = packed.Length,
            ["data"] = Convert.ToBase64String(packed.ToArray()),
        }.ToJsonString();
    }
}
