using System.IO;
using System.Security.Cryptography;
using OrionMS.OrnReading;

namespace SCPBrowser.Services
{
    /// <summary>What became of the search database an Orion result carries when the result was imported.</summary>
    public enum EmbeddedFastaResult
    {
        /// <summary>The project had no search database; the embedded one is now the project's.</summary>
        Imported,

        /// <summary>The project already has this same search database; nothing changed.</summary>
        AlreadyThere,

        /// <summary>The project has another search database and keeps it; the embedded one was not imported.</summary>
        KeptExisting,

        /// <summary>The result holds no usable search database (the package says why); the user is asked for the FASTA.</summary>
        Unavailable,
    }

    /// <summary>The outcome of <see cref="EmbeddedFasta.ImportAsync"/>, with the words to show the user (null when there is nothing to say).</summary>
    public sealed record EmbeddedFastaOutcome(EmbeddedFastaResult Result, string? Message, int ProteinCount = 0, string? FastaPath = null);

    /// <summary>
    /// Brings the search database (FASTA) an Orion result carries into a project through SCPBrowser's own FASTA import,
    /// so its protein names and the sequence coverage need no FASTA picked by hand. Orion's package decodes it and checks
    /// it against its SHA-256; the bytes are written once into the project's imports folder, imported from there, and not
    /// kept in memory.
    /// </summary>
    public static class EmbeddedFasta
    {
        /// <summary>The largest search database the package is asked to decode.</summary>
        public const long MaxBytes = 1L << 30;

        /// <summary>
        /// For an Orion import into <paramref name="projectDbPath"/>: when the project has no search database, imports the
        /// one <paramref name="ornPath"/> carries (through <see cref="FastaParserService.ImportFastaAsync"/>, into a file in
        /// the imports folder beside the project); when the project has one, keeps it and says so unless it is the same
        /// file; when the result carries none, says which file and the package's reason, for the request of a FASTA.
        /// </summary>
        public static async Task<EmbeddedFastaOutcome> ImportAsync(string projectDbPath, string ornPath,
            IProgress<string>? progress = null, CancellationToken cancellation = default)
        {
            string ornName = Path.GetFileName(ornPath);
            var database = new ProjectDatabaseService(projectDbPath);
            await database.EnsureProteinAnnotationsTableExistsAsync();
            await database.MigrateProteinAnnotationsAddSourceColumnAsync();
            string existingPath = await database.GetFastaPathAsync();   // in the imports folder when the project was moved
            int existingAnnotations = (await new FastaParserService(projectDbPath).GetAllAnnotationsAsync()).Count;

            progress?.Report("Reading the search database in the Orion result...");
            var fasta = await Task.Run(() =>
            {
                using var orn = OrnFile.Open(ornPath, cancellation);
                return orn.ReadEmbeddedFasta(MaxBytes, cancellation);
            }, cancellation);

            if (existingPath.Length > 0 || existingAnnotations > 0)
            {
                if (existingPath.Length > 0 && !string.IsNullOrWhiteSpace(fasta.Sha256) && File.Exists(existingPath) &&
                    await SameAsync(existingPath, fasta.Sha256, cancellation))
                    return new EmbeddedFastaOutcome(EmbeddedFastaResult.AlreadyThere, null, existingAnnotations, existingPath);
                string kept = existingPath.Length > 0 ? $"its search database, {Path.GetFileName(existingPath)}" : "the protein annotations it holds";
                string detail = !string.IsNullOrWhiteSpace(fasta.Name)
                    ? $"{ornName} was searched with {SafeFileName(fasta.Name)}, which was not imported."
                    : $"{ornName} does not include an embedded search database.";
                return new EmbeddedFastaOutcome(EmbeddedFastaResult.KeptExisting,
                    $"The project keeps {kept}. {detail}",
                    existingAnnotations, existingPath.Length > 0 ? existingPath : null);
            }

            if (!fasta.IsAvailable)
                return new EmbeddedFastaOutcome(EmbeddedFastaResult.Unavailable,
                    $"{ornName} does not include the search database (FASTA) it was searched with: {fasta.Reason}\n\n" +
                    "Protein names and sequence coverage need it. Choose the FASTA file the search used.");

            string embeddedName = SafeFileName(fasta.Name);
            string folder = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(projectDbPath))!, "imports");
            Directory.CreateDirectory(folder);
            // The file goes under its recorded name, or, when another file of that name is there, beside it named by its
            // checksum; a file already there with the same checksum is used as it is.
            string sha = !string.IsNullOrWhiteSpace(fasta.Sha256)
                ? fasta.Sha256
                : Convert.ToHexString(SHA256.HashData(fasta.Bytes.Span));
            string stem = Path.GetFileNameWithoutExtension(embeddedName);
            string ext = Path.GetExtension(embeddedName);
            string shortSha = sha[..Math.Min(8, sha.Length)];
            string target = Path.Combine(folder, embeddedName);
            for (int suffix = 0; File.Exists(target) && !await SameAsync(target, sha, cancellation); suffix++)
                target = Path.Combine(folder, suffix == 0 ? $"{stem}-{shortSha}{ext}" : $"{stem}-{shortSha}-{suffix + 1}{ext}");
            bool written = false;
            if (!File.Exists(target))
            {
                progress?.Report($"Writing {Path.GetFileName(target)}...");
                await WriteNewAsync(target, fasta.Bytes, cancellation);
                written = true;
            }
            fasta = null!;   // the file holds the bytes now

            try
            {
                var imported = await new FastaParserService(projectDbPath).ImportFastaAsync(target, progress);
                return new EmbeddedFastaOutcome(EmbeddedFastaResult.Imported,
                    $"The search database {Path.GetFileName(target)}, carried in {ornName}, was imported: {imported.Proteins:N0} proteins." +
                    (imported.RepeatedText.Length == 0 ? "" : " " + imported.RepeatedText),
                    imported.Proteins, target);
            }
            catch when (written)
            {
                try { File.Delete(target); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }

        /// <summary>The recorded FASTA name as a file name of its own; "embedded.fasta" when it gives none.</summary>
        private static string SafeFileName(string? name)
        {
            string file = (name ?? "").Replace('\\', '/').Split('/').Last().Trim();
            foreach (char c in Path.GetInvalidFileNameChars())
                file = file.Replace(c, '_');
            return file.Length == 0 || file is "." or ".." ? "embedded.fasta" : file;
        }

        /// <summary>Whether the file's SHA-256 is <paramref name="sha256"/> (hexadecimal, either case).</summary>
        private static async Task<bool> SameAsync(string path, string? sha256, CancellationToken cancellation)
        {
            await using var stream = File.OpenRead(path);
            return string.Equals(Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellation)), sha256, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>Writes a file that did not exist (an existing one is an error, left alone); a partial file is removed.</summary>
        private static async Task WriteNewAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellation)
        {
            var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            try
            {
                await using (stream)
                    await stream.WriteAsync(bytes, cancellation);
            }
            catch
            {
                try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }
}
