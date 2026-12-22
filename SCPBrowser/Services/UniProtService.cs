using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SCPBrowser.Services
{
    /// <summary>A UniProt lookup that failed (the network, the service or its answer), as opposed to a protein UniProt does not have.</summary>
    public sealed class UniProtLookupException : Exception
    {
        public UniProtLookupException(string message, Exception inner = null) : base(message, inner) { }
    }

    /// <summary>
    /// What a batch lookup found: the entries by the id asked for, the ids UniProt has no entry for, and the ids whose
    /// lookup failed, with the reason.
    /// </summary>
    public sealed class UniProtBatchResult
    {
        public Dictionary<string, UniProtEntry> Found { get; } = new();
        public List<string> NotFound { get; } = new();
        public Dictionary<string, string> Failed { get; } = new();

        /// <summary>One plain line on the outcome, for a status bar.</summary>
        public string Describe()
        {
            string text = $"Loaded info for {Found.Count} protein{(Found.Count == 1 ? "" : "s")}";
            if (NotFound.Count > 0)
                text += $"; {NotFound.Count} not in UniProt";
            if (Failed.Count > 0)
                text += $"; {Failed.Count} could not be fetched ({Failed.Values.First()})";
            return text;
        }
    }

    /// <summary>
    /// Service for fetching protein information from UniProt REST API.
    /// Results are cached to avoid repeated network calls.
    /// </summary>
    public class UniProtService
    {
        private static readonly HttpClient SharedClient = NewClient(null);
        private readonly HttpClient _httpClient;
        private readonly ConcurrentDictionary<string, UniProtEntry> _cache = new();

        private const string UniProtApiBase = "https://rest.uniprot.org/uniprotkb/";

        public UniProtService() => _httpClient = SharedClient;

        /// <summary>A service that sends its requests through <paramref name="handler"/> (a test's stand-in for the network).</summary>
        public UniProtService(HttpMessageHandler handler) => _httpClient = NewClient(handler);

        private static HttpClient NewClient(HttpMessageHandler handler)
        {
            var client = handler == null ? new HttpClient() : new HttpClient(handler);
            client.DefaultRequestHeaders.Add("Accept", "application/json");
            client.DefaultRequestHeaders.Add("User-Agent", "SCPBrowser/1.0 (Proteomics Analysis Tool)");
            client.Timeout = TimeSpan.FromSeconds(15);
            return client;
        }

        /// <summary>
        /// Gets protein information from UniProt. Accepts various ID formats:
        /// - UniProt accession (P36578)
        /// - UniProt mnemonic (RPL4_HUMAN)
        /// - Full FASTA header (sp|P36578|RL4_HUMAN)
        /// Returns null when UniProt has no such protein. A lookup that fails (no network, a timeout, an error status
        /// other than not found, an answer that cannot be read) throws <see cref="UniProtLookupException"/>, and a
        /// cancelled one throws <see cref="OperationCanceledException"/>: neither is reported as a missing protein.
        /// </summary>
        public async Task<UniProtEntry> GetProteinInfoAsync(string proteinId, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(proteinId))
                return null;

            // Normalize the ID
            string normalizedId = NormalizeProteinId(proteinId);

            // Check cache
            if (_cache.TryGetValue(normalizedId, out var cached))
                return cached;

            UniProtEntry entry;
            try
            {
                entry = await FetchFromUniProtAsync(normalizedId, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException ex)
            {
                throw new UniProtLookupException("UniProt did not answer in time", ex);
            }
            catch (HttpRequestException ex)
            {
                throw new UniProtLookupException($"UniProt could not be reached: {ex.Message}", ex);
            }
            catch (JsonException ex)
            {
                throw new UniProtLookupException("UniProt's answer could not be read", ex);
            }

            if (entry != null)
            {
                _cache[normalizedId] = entry;
                // Also cache by accession and entry name for faster lookups
                if (!string.IsNullOrEmpty(entry.AccessionId))
                    _cache[entry.AccessionId] = entry;
                if (!string.IsNullOrEmpty(entry.EntryName))
                    _cache[entry.EntryName] = entry;
            }
            return entry;
        }

        /// <summary>
        /// Batch fetch multiple proteins with progress reporting. Each id is found, not in UniProt, or failed
        /// (<see cref="UniProtBatchResult"/>); a cancellation stops the batch and throws.
        /// </summary>
        public async Task<UniProtBatchResult> GetProteinInfoBatchAsync(
            IEnumerable<string> proteinIds,
            IProgress<(int Current, int Total, string ProteinId)> progress = null,
            CancellationToken cancellationToken = default)
        {
            var batch = new UniProtBatchResult();
            var results = batch.Found;
            var toFetch = new List<string>();

            // Check cache first
            foreach (var id in proteinIds)
            {
                var normalizedId = NormalizeProteinId(id);
                if (_cache.TryGetValue(normalizedId, out var cached))
                {
                    results[id] = cached;
                }
                else
                {
                    toFetch.Add(id);
                }
            }

            // Fetch remaining with throttling (max 5 concurrent)
            int completed = results.Count;
            int total = completed + toFetch.Count;

            using var semaphore = new SemaphoreSlim(5);
            var tasks = toFetch.Select(async id =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    UniProtEntry entry = null;
                    string failure = null;
                    try
                    {
                        entry = await GetProteinInfoAsync(id, cancellationToken);
                    }
                    catch (UniProtLookupException ex)
                    {
                        failure = ex.Message;
                    }
                    lock (results)
                    {
                        if (failure != null)
                            batch.Failed[id] = failure;
                        else if (entry != null)
                            results[id] = entry;
                        else
                            batch.NotFound.Add(id);
                        completed++;
                        progress?.Report((completed, total, id));
                    }
                }
                finally
                {
                    semaphore.Release();
                }
            });

            await Task.WhenAll(tasks);
            return batch;
        }

        private async Task<UniProtEntry> FetchFromUniProtAsync(string proteinId, CancellationToken cancellationToken)
        {
            string url = $"{UniProtApiBase}{Uri.EscapeDataString(proteinId)}";

            using var response = await _httpClient.GetAsync(url, cancellationToken);

            if (!response.IsSuccessStatusCode)
            {
                // Try search if direct lookup fails (for mnemonics like RPL4_HUMAN)
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                {
                    return await SearchUniProtAsync(proteinId, cancellationToken);
                }
                throw new UniProtLookupException($"UniProt answered {(int)response.StatusCode} ({response.ReasonPhrase})");
            }

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseUniProtResponse(json);
        }

        private async Task<UniProtEntry> SearchUniProtAsync(string query, CancellationToken cancellationToken)
        {
            // Search by ID or mnemonic, the query encoded for the URL.
            string url = $"{UniProtApiBase}search?query={Uri.EscapeDataString($"(id:{query} OR mnemonic:{query})")}&size=1";

            using var response = await _httpClient.GetAsync(url, cancellationToken);
            if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
                return null;
            if (!response.IsSuccessStatusCode)
                throw new UniProtLookupException($"UniProt answered {(int)response.StatusCode} ({response.ReasonPhrase})");

            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            return ParseSearchResponse(json);
        }

        /// <summary>
        /// Reads one UniProt entry. An answer that is not JSON throws <see cref="JsonException"/>; a field it lacks is
        /// left empty.
        /// </summary>
        private UniProtEntry ParseUniProtResponse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException("The answer is not a UniProt entry.");

            var entry = new UniProtEntry
            {
                AccessionId = GetFirstAccession(root),
                EntryName = GetStringProperty(root, "uniProtkbId"),
                ProteinName = GetProteinName(root),
                GeneName = GetGeneName(root),
                Organism = GetOrganism(root),
                Function = GetFunction(root),
                SubcellularLocations = GetSubcellularLocations(root),
                SequenceLength = GetSequenceLength(root),
                MolecularWeight = GetMolecularWeight(root),
                PdbIds = GetPdbIds(root),
                Features = GetFeatures(root)
            };

            return entry;
        }

        /// <summary>The first entry a search found, or null when it found none. An answer that is not JSON throws.</summary>
        private UniProtEntry ParseSearchResponse(string json)
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            if (root.TryGetProperty("results", out var results))
            {
                if (results.ValueKind != JsonValueKind.Array)
                    throw new JsonException("The search results are not an array.");
                if (results.GetArrayLength() > 0)
                {
                    var firstResult = results[0];
                    // Re-parse the first result using the main parser
                    return ParseUniProtResponse(firstResult.GetRawText());
                }
            }

            return null;
        }

        #region JSON Parsing Helpers

        private string GetFirstAccession(JsonElement root)
        {
            if (root.TryGetProperty("primaryAccession", out var acc))
                return acc.GetString();
            return null;
        }

        private string GetStringProperty(JsonElement root, string propertyName)
        {
            if (root.TryGetProperty(propertyName, out var prop))
                return prop.GetString();
            return null;
        }

        private string GetProteinName(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("proteinDescription", out var desc))
                {
                    // Try recommendedName first
                    if (desc.TryGetProperty("recommendedName", out var recName))
                    {
                        if (recName.TryGetProperty("fullName", out var fullName))
                        {
                            if (fullName.TryGetProperty("value", out var value))
                                return value.GetString();
                        }
                    }

                    // Fall back to submittedName
                    if (desc.TryGetProperty("submissionNames", out var subNames) && subNames.GetArrayLength() > 0)
                    {
                        var first = subNames[0];
                        if (first.TryGetProperty("fullName", out var fullName))
                        {
                            if (fullName.TryGetProperty("value", out var value))
                                return value.GetString();
                        }
                    }
                }
            }
            catch { }

            return null;
        }

        private string GetGeneName(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("genes", out var genes) && genes.GetArrayLength() > 0)
                {
                    var firstGene = genes[0];
                    if (firstGene.TryGetProperty("geneName", out var geneName))
                    {
                        if (geneName.TryGetProperty("value", out var value))
                            return value.GetString();
                    }
                }
            }
            catch { }

            return null;
        }

        private string GetOrganism(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("organism", out var org))
                {
                    if (org.TryGetProperty("scientificName", out var name))
                        return name.GetString();
                }
            }
            catch { }

            return null;
        }

        private string GetFunction(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("comments", out var comments))
                {
                    foreach (var comment in comments.EnumerateArray())
                    {
                        if (comment.TryGetProperty("commentType", out var type) &&
                            type.GetString() == "FUNCTION")
                        {
                            if (comment.TryGetProperty("texts", out var texts) && texts.GetArrayLength() > 0)
                            {
                                if (texts[0].TryGetProperty("value", out var value))
                                    return value.GetString();
                            }
                        }
                    }
                }
            }
            catch { }
            return null;
        }

        private List<string> GetSubcellularLocations(JsonElement root)
        {
            var result = new List<string>();
            try
            {
                if (root.TryGetProperty("comments", out var comments))
                {
                    foreach (var comment in comments.EnumerateArray())
                    {
                        if (comment.TryGetProperty("commentType", out var type) &&
                            type.GetString() == "SUBCELLULAR LOCATION")
                        {
                            if (comment.TryGetProperty("subcellularLocations", out var locs))
                            {
                                foreach (var loc in locs.EnumerateArray())
                                {
                                    if (loc.TryGetProperty("location", out var location))
                                    {
                                        if (location.TryGetProperty("value", out var value))
                                            result.Add(value.GetString());
                                    }
                                }
                            }
                        }
                    }
                }
            }
            catch { }
            return result;
        }

        private int? GetSequenceLength(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("sequence", out var seq))
                {
                    if (seq.TryGetProperty("length", out var length))
                        return length.GetInt32();
                }
            }
            catch { }
            return null;
        }

        private double? GetMolecularWeight(JsonElement root)
        {
            try
            {
                if (root.TryGetProperty("sequence", out var seq))
                {
                    if (seq.TryGetProperty("molWeight", out var weight))
                        return weight.GetDouble();
                }
            }
            catch { }
            return null;
        }

        private List<ProteinFeature> GetFeatures(JsonElement root)
        {
            var result = new List<ProteinFeature>();
            try
            {
                if (root.TryGetProperty("features", out var features))
                {
                    foreach (var feature in features.EnumerateArray())
                    {
                        string type = null;
                        if (feature.TryGetProperty("type", out var typeProp))
                            type = typeProp.GetString();

                        if (string.IsNullOrEmpty(type))
                            continue;

                        // Only keep structurally relevant features
                        if (!IsRelevantFeatureType(type))
                            continue;

                        var pf = new ProteinFeature { Type = type };

                        if (feature.TryGetProperty("description", out var desc))
                            pf.Description = desc.GetString();

                        if (feature.TryGetProperty("location", out var location))
                        {
                            if (location.TryGetProperty("start", out var start) &&
                                start.TryGetProperty("value", out var startVal))
                                pf.Start = startVal.GetInt32();

                            if (location.TryGetProperty("end", out var end) &&
                                end.TryGetProperty("value", out var endVal))
                                pf.End = endVal.GetInt32();
                        }

                        if (pf.Start.HasValue && pf.End.HasValue)
                            result.Add(pf);
                    }
                }
            }
            catch { }
            return result;
        }

        private static bool IsRelevantFeatureType(string type)
        {
            return type switch
            {
                "Domain" => true,
                "Region" => true,
                "Repeat" => true,
                "Motif" => true,
                "Compositional bias" => true,
                "Signal peptide" => true,
                "Transit peptide" => true,
                "Transmembrane" => true,
                "Topological domain" => true,
                "Active site" => true,
                "Binding site" => true,
                "Site" => true,
                "Disulfide bond" => true,
                "Modified residue" => true,
                "Chain" => true,
                "Propeptide" => true,
                _ => false
            };
        }

        private List<string> GetPdbIds(JsonElement root)
        {
            var result = new List<string>();
            try
            {
                if (root.TryGetProperty("uniProtKBCrossReferences", out var refs))
                {
                    foreach (var reference in refs.EnumerateArray())
                    {
                        if (reference.TryGetProperty("database", out var db) && db.GetString() == "PDB")
                        {
                            if (reference.TryGetProperty("id", out var id))
                                result.Add(id.GetString());
                        }
                    }
                }
            }
            catch { }
            return result;
        }

        #endregion

        private string NormalizeProteinId(string proteinId)
        {
            if (string.IsNullOrWhiteSpace(proteinId))
                return proteinId;

            // Handle sp|P36578|RL4_HUMAN format
            if (proteinId.Contains("|"))
            {
                var parts = proteinId.Split('|');
                if (parts.Length >= 2)
                    return parts[1]; // Return the accession
            }

            // Handle RPL4_HUMAN or P36578 format - use directly
            return proteinId.Trim();
        }
    }

    #region Data Models

    /// <summary>What the PCA loadings and the coverage map show of a UniProt entry; a field the answer lacks is null or empty.</summary>
    public class UniProtEntry
    {
        // Identifiers
        public string AccessionId { get; set; } = string.Empty;
        public string EntryName { get; set; } = string.Empty;

        // Names
        public string ProteinName { get; set; } = string.Empty;
        public string GeneName { get; set; } = string.Empty;

        // Organism
        public string Organism { get; set; } = string.Empty;

        // Function & Location
        public string Function { get; set; } = string.Empty;
        public List<string> SubcellularLocations { get; set; } = new();

        // Sequence info
        public int? SequenceLength { get; set; }
        public double? MolecularWeight { get; set; }

        // Structural features (domains, regions, sites from UniProt)
        public List<ProteinFeature> Features { get; set; } = new();

        // Cross-references
        public List<string> PdbIds { get; set; } = new();

        // Computed properties
        public string MolecularWeightFormatted => MolecularWeight.HasValue
            ? $"{MolecularWeight.Value / 1000:F1} kDa"
            : null;

        // URLs
        public string UniProtUrl => !string.IsNullOrEmpty(AccessionId)
            ? $"https://www.uniprot.org/uniprotkb/{AccessionId}"
            : null;

        public override string ToString()
        {
            return $"{GeneName ?? EntryName}: {ProteinName ?? "Unknown"}";
        }
    }

    /// <summary>
    /// A structural or functional feature from UniProt (domain, region, binding site, etc.)
    /// with residue-level positions for overlay on coverage maps.
    /// </summary>
    public class ProteinFeature
    {
        /// <summary>
        /// Feature type (Domain, Region, Transmembrane, Active site, Signal peptide, etc.)
        /// </summary>
        public string Type { get; set; } = string.Empty;

        /// <summary>
        /// Human-readable description (e.g. "Kinase domain", "ATP binding")
        /// </summary>
        public string Description { get; set; } = string.Empty;

        /// <summary>
        /// 1-based start position in the protein sequence
        /// </summary>
        public int? Start { get; set; }

        /// <summary>
        /// 1-based end position in the protein sequence
        /// </summary>
        public int? End { get; set; }

        /// <summary>
        /// Length of this feature in residues
        /// </summary>
        public int Length => (Start.HasValue && End.HasValue) ? End.Value - Start.Value + 1 : 0;

        /// <summary>
        /// Whether this is a range feature (domain, region) or a point feature (active site, modified residue)
        /// </summary>
        public bool IsRange => Start.HasValue && End.HasValue && End.Value > Start.Value;

        public override string ToString()
        {
            string pos = Start == End ? $"pos {Start}" : $"{Start}-{End}";
            return $"{Type}: {Description} ({pos})";
        }
    }

    #endregion
}