using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using BioTessera.Core.Models;
using BioTessera.GO;
using BioTessera.Utilities;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Gives proteins the GO terms of their gene in one species, from the central GO database. BioTessera reads them for
    /// every protein whose UniProt accession the database does not know (all of a gene matrix, for one), so the species
    /// must be the one BioTessera is set to. The annotations of the last species are kept until another is asked for or
    /// the database file changes.
    /// </summary>
    public sealed class GoTermResolver
    {
        private Dictionary<string, List<int>>? _annotations;
        private int _taxonId;
        private string _stamp = "";

        /// <summary>The GO database file as it is now (path, size and write time); a new import changes it.</summary>
        public static string DatabaseStamp()
        {
            var file = new FileInfo(PatternLabPaths.GoDatabasePath);
            return file.Exists
                ? string.Format(CultureInfo.InvariantCulture, "{0}|{1}|{2}", file.FullName, file.Length, file.LastWriteTimeUtc.Ticks)
                : file.FullName + "|missing";
        }

        /// <summary>True when the terms given last were those of this species, from the database as it is now.</summary>
        public bool IsCurrentFor(int taxonId) => _annotations != null && _taxonId == taxonId && _stamp == DatabaseStamp();

        /// <summary>
        /// Gives each protein the terms of its gene in <paramref name="taxonId"/>, none when the species has no such gene.
        /// Each protein gets a new list, so a map being built from the earlier terms keeps reading those. A database that is
        /// not there or cannot be read throws, and the proteins keep the terms they had: it is not a species without terms.
        /// </summary>
        public void ResolveGoTerms(IReadOnlyList<Protein> proteins, int taxonId)
        {
            if (!IsCurrentFor(taxonId))
            {
                string stamp = DatabaseStamp();
                _annotations = ReadAnnotations(taxonId);
                (_taxonId, _stamp) = (taxonId, stamp);
            }

            foreach (var protein in proteins)
            {
                var terms = new List<string>();
                if (!string.IsNullOrWhiteSpace(protein.GeneName) && _annotations!.TryGetValue(protein.GeneName, out var ids))
                    foreach (int id in ids)
                        terms.Add(string.Format(CultureInfo.InvariantCulture, "GO:{0:D7}", id));
                protein.GoTerms = terms;
            }
        }

        private static Dictionary<string, List<int>> ReadAnnotations(int taxonId)
        {
            string path = PatternLabPaths.GoDatabasePath;
            if (!File.Exists(path))
                throw new FileNotFoundException($"The GO database was not found at {path}. Set it up with Utils ▸ GO Database.", path);
            using var database = new GoDatabase(path);
            return database.GetAllGeneAnnotations(taxonId);
        }
    }
}
