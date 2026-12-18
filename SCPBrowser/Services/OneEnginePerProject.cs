using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>
    /// A project holds the results of one search engine: Orion's and DIA-NN's quantities are not comparable, and the
    /// classifier would mix them. A result of the other engine is refused before anything is written, with a message
    /// that names both engines and suggests a new project.
    /// </summary>
    public static class OneEnginePerProject
    {
        public const string Caption = "One Search Engine Per Project";

        /// <summary>
        /// Why <paramref name="fileName"/>, a result of <paramref name="fileEngine"/>, cannot go into a project whose
        /// imports were made by <paramref name="projectEngines"/>; null when the project takes it.
        /// </summary>
        public static string? Refusal(IEnumerable<string> projectEngines, string fileEngine, string fileName)
        {
            string? held = projectEngines.FirstOrDefault(engine => !string.Equals(engine, fileEngine, StringComparison.Ordinal));
            if (held == null)
                return null;
            return $"This project holds {held} results, and {fileName} is {Article(fileEngine)} {fileEngine} result.\n\n" +
                   $"A project takes the results of one search engine only: {held} and {fileEngine} quantities are not " +
                   "comparable, and the classifier would mix them.\n\n" +
                   $"Create a new project for the {fileEngine} result.";
        }

        /// <summary>As <see cref="Refusal"/>, for the project <paramref name="project"/> reads.</summary>
        public static async Task<string?> RefusalAsync(ParquetDataService project, string fileEngine, string fileName) =>
            Refusal((await project.GetImportRecordsAsync()).Select(record => record.Engine), fileEngine, fileName);

        private static string Article(string engine) => engine == SearchEngines.Orion ? "an" : "a";
    }
}
