using Parquet;
using Parquet.Schema;

namespace SCPBrowser.Tests.Filters;

/// <summary>
/// One precursor row of a planted DIA-NN report for the protein filters: its run, protein group, stripped sequence and
/// quantity, its precursor and run-specific protein-group q-values, and its value in the report's protein-group q-value
/// column (null for an empty cell).
/// </summary>
internal sealed record FilterRow(string Run, string Group, string Peptide, double Quantity, float GroupQ, float Q = 0.001f,
    float PgQ = 0.001f, bool EmptyGroupQ = false);

/// <summary>
/// Writes planted DIA-NN reports with a protein-group q-value column of any name (Global.PG.Q.Value, PG.Q.Value,
/// Protein.Q.Value, or none), in row groups of a given size, so the reader's two readings meet several row groups.
/// </summary>
internal static class FilterReport
{
    /// <summary>
    /// Writes <paramref name="rows"/> to <paramref name="path"/>. <paramref name="groupQColumn"/> names the protein-group
    /// q-value column (PG.Q.Value itself takes the rows' group value; null writes none besides PG.Q.Value). Without
    /// <paramref name="runSpecific"/> the report has no PG.Q.Value column of its own.
    /// </summary>
    public static async Task WriteAsync(string path, IReadOnlyList<FilterRow> rows, string? groupQColumn = "Global.PG.Q.Value",
        int rowGroupSize = 4, bool runSpecific = true)
    {
        var fields = new List<DataField>
        {
            new DataField<string>("Run"),
            new DataField<string>("Protein.Group"),
            new DataField<string>("Genes"),
            new DataField<string>("Stripped.Sequence"),
            new DataField<double>("Precursor.Quantity"),
            new DataField<float>("Q.Value"),
        };
        if (runSpecific || groupQColumn == "PG.Q.Value")
            fields.Add(new DataField<float?>("PG.Q.Value"));
        int pgQ = fields.Count - 1;
        bool own = groupQColumn != null && groupQColumn != "PG.Q.Value";
        if (own)
            fields.Add(new DataField<float?>(groupQColumn!));
        var schema = new ParquetSchema(fields.Cast<Field>().ToArray());

        await using var stream = File.Create(path);
        await using var writer = await ParquetWriter.CreateAsync(schema, stream);
        foreach (var chunk in rows.Chunk(rowGroupSize))
        {
            using var group = writer.CreateRowGroup();
            await group.WriteAsync(fields[0], chunk.Select(r => r.Run).ToArray());
            await group.WriteAsync(fields[1], chunk.Select(r => r.Group).ToArray());
            await group.WriteAsync(fields[2], chunk.Select(r => "G" + r.Group).ToArray());
            await group.WriteAsync(fields[3], chunk.Select(r => r.Peptide).ToArray());
            await group.WriteAsync(fields[4], new ReadOnlyMemory<double>(chunk.Select(r => r.Quantity).ToArray()));
            await group.WriteAsync(fields[5], new ReadOnlyMemory<float>(chunk.Select(r => r.Q).ToArray()));
            float? Cell(FilterRow r) => r.EmptyGroupQ ? null : r.GroupQ;
            if (fields[pgQ].Name == "PG.Q.Value")
                await group.WriteAsync<float>(fields[pgQ], new ReadOnlyMemory<float?>(chunk
                    .Select(r => groupQColumn == "PG.Q.Value" ? Cell(r) : r.PgQ).ToArray()));
            if (own)
                await group.WriteAsync<float>(fields[^1], new ReadOnlyMemory<float?>(chunk.Select(Cell).ToArray()));
        }
    }
}
