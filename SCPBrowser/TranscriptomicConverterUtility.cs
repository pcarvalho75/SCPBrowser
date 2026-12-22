using SCPBrowser.Services;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SCPBrowser
{
    /// <summary>What a count-table import could not read, left out or joined, for the message shown when it finishes.</summary>
    public sealed record CountTableImportSummary(int SkippedValues, IReadOnlyList<string> SkippedValueExamples, IReadOnlyList<string> Notes)
    {
        /// <summary>The notes and a plain sentence about the skipped values, a paragraph each, or null when all was read as it is.</summary>
        public string Describe()
        {
            var parts = Notes.ToList();
            if (TranscriptomicTsvParser.DescribeSkippedValues(SkippedValues, SkippedValueExamples) is string skipped)
                parts.Add(skipped);
            return parts.Count == 0 ? null : string.Join("\n\n", parts);
        }
    }

    public class TranscriptomicConverterUtility
    {
        public static async Task<CountTableImportSummary> ConvertTsvToSqliteAsync(
            string expressionTsvPath,
            string metadataTsvPath,
            string outputDatabasePath,
            IProgressReporter progress = null)
        {
            // Run the heavy work on a background thread to keep UI responsive
            return await Task.Run(async () =>
            {
                var parser = new TranscriptomicTsvParser();
                var referenceService = new ReferenceDataService();

                progress?.ReportMessage("Starting transcriptomic data conversion...");

                var parsedData = await parser.ParseTranscriptomicDataAsync(
                    expressionTsvPath,
                    metadataTsvPath,
                    progress);

                // The output can be a project or a standalone reference. Never add a project_info row here.
                progress?.ReportMessage("Preparing the reference tables...");
                var projectService = new ProjectDatabaseService(outputDatabasePath);
                await projectService.CreateSchemaOnlyAsync();

                progress?.ReportMessage("Writing data to database...");
                await referenceService.WriteTranscriptomicDataAsync(
                    outputDatabasePath,
                    parsedData,
                    clearExistingData: true,
                    progress: progress);

                progress?.ReportMessage("Conversion complete!");
                progress?.ReportProgress($"Stored {parsedData.CellTypeProfiles.Count} cell types with " +
                                         $"{TranscriptomicDatabase.FromParsed(parsedData).TotalGenes:N0} genes");

                return new CountTableImportSummary(parsedData.SkippedValues, parsedData.SkippedValueExamples.ToList(), parsedData.Notes.ToList());
            });
        }
    }
}