using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SCPBrowser.Models;

namespace SCPBrowser.Services
{
    /// <summary>
    /// The parameters of one classification pass as a JSON object, stored on every row of its result so that a stored
    /// call says how it was made. Names and lists are written in ordinal order and numbers in their shortest invariant
    /// form, so the same pass always gives the same text whatever the culture.
    /// </summary>
    public static class ClassificationParameters
    {
        /// <summary>
        /// A pass of a profile classifier: the method, the reference's classes, the method's own settings (QScore:
        /// channel weights and tie tolerance; Standard: softmax temperatures), and the key markers, prior weights (none for
        /// a method that applies none, so that changing one there classifies nothing again) and excluded cell types it
        /// used. From its second version on, the method's calculation is named as well;
        /// <paramref name="calculation"/> gives the text an earlier version wrote (null: the current one).
        /// </summary>
        public static string ForProfileMethod(IClassifier classifier, TranscriptomicDatabase reference,
            Dictionary<string, HashSet<string>> keyMarkers, HashSet<string> excludedCellTypes, Dictionary<string, double> priorWeights,
            int? calculation = null)
        {
            return Write(w =>
            {
                w.WriteString("method", classifier?.MethodName);
                int version = calculation ?? ClassifierMethods.CalculationVersion(classifier?.MethodName);
                if (version > 1) w.WriteNumber("calculation", version);
                WriteStrings(w, "reference_classes", reference?.CellTypeProfiles?.Keys);
                switch (classifier)
                {
                    case QuantitativeClassifier quantitative:
                        w.WriteStartArray("channel_weights");
                        foreach (double weight in quantitative.ChannelWeights) WriteNumberValue(w, weight);
                        w.WriteEndArray();
                        w.WriteNumber("tie_tolerance", QuantitativeCellTypeScorer.TieTolerance);
                        break;
                    case StandardClassifier:
                        w.WriteStartObject("softmax_temperatures");
                        w.WriteNumber("spearman", CellTypePredictor.TSpearman);
                        w.WriteNumber("enrichment", CellTypePredictor.TEnrichment);
                        w.WriteNumber("coverage", CellTypePredictor.TCoverage);
                        w.WriteNumber("specificity_median_factor", CellTypePredictor.TSpecificityMedianFactor);
                        w.WriteNumber("specificity_floor", CellTypePredictor.TSpecificityFloor);
                        w.WriteEndObject();
                        break;
                    case ProfileMethodClassifier profile:
                        // The second look's settings and each key marker's strength and direction, as the pass used them.
                        w.WriteStartObject("second_look");
                        w.WriteNumber("separating_genes", profile.SecondLook.SeparatingGenes);
                        w.WritePropertyName("normal_fraction");
                        WriteNumberValue(w, profile.SecondLook.NormalFraction);
                        w.WritePropertyName("strong_fraction");
                        WriteNumberValue(w, profile.SecondLook.StrongFraction);
                        w.WritePropertyName("cap_fraction");
                        WriteNumberValue(w, profile.SecondLook.CapFraction);
                        w.WriteEndObject();
                        w.WriteStartObject("marker_options");
                        foreach (var (cellType, markers) in (keyMarkers ?? new Dictionary<string, HashSet<string>>())
                                     .Where(kv => kv.Key != null && kv.Value != null && kv.Value.Count > 0)
                                     .OrderBy(kv => kv.Key, StringComparer.Ordinal))
                        {
                            w.WriteStartObject(cellType);
                            foreach (string gene in markers.Where(g => g != null).OrderBy(g => g, StringComparer.Ordinal))
                            {
                                var declared = profile.Declaration(cellType, gene);
                                w.WriteString(gene, $"{declared.Strength} {declared.Direction}");
                            }
                            w.WriteEndObject();
                        }
                        w.WriteEndObject();
                        break;
                }

                w.WriteStartObject("key_markers");
                foreach (var (cellType, markers) in (keyMarkers ?? new Dictionary<string, HashSet<string>>())
                             .Where(kv => kv.Key != null && kv.Value != null && kv.Value.Count > 0)
                             .OrderBy(kv => kv.Key, StringComparer.Ordinal))
                    WriteStrings(w, cellType, markers);
                w.WriteEndObject();

                var applied = ClassifierMethods.AppliesPriors(classifier?.MethodName) ? priorWeights : null;
                w.WriteStartObject("prior_weights");
                foreach (var (cellType, weight) in (applied ?? new Dictionary<string, double>())
                             .Where(kv => kv.Key != null).OrderBy(kv => kv.Key, StringComparer.Ordinal))
                {
                    w.WritePropertyName(cellType);
                    WriteNumberValue(w, weight);
                }
                w.WriteEndObject();

                WriteStrings(w, "excluded_cell_types", excludedCellTypes);
            });
        }

        /// <summary>
        /// A pass of the marker panels: the method, the minimum number of markers, the expression cut, and each enabled
        /// class with its enabled markers.
        /// </summary>
        public static string ForMarkerPanels(IEnumerable<MarkerClass> classes, int minimumMarkers, int expressionTopPercent, int expressionGatePercent)
        {
            return Write(w =>
            {
                w.WriteString("method", MarkerClassificationService.MarkerScorerMethod);
                w.WriteNumber("minimum_markers", minimumMarkers);
                w.WriteNumber("expression_top_percent", expressionTopPercent);
                w.WriteNumber("expression_gate_percent", expressionGatePercent);
                w.WriteStartObject("marker_classes");
                foreach (var cls in (classes ?? Enumerable.Empty<MarkerClass>()).Where(c => c != null && c.Enabled)
                             .OrderBy(c => c.Name, StringComparer.Ordinal))
                    WriteStrings(w, cls.Name, cls.EnabledGenes);
                w.WriteEndObject();
            });
        }

        /// <summary>The calculation version that stored parameters name: 1 when they name none, or cannot be read.</summary>
        public static int CalculationOf(string parameters)
        {
            if (string.IsNullOrWhiteSpace(parameters)) return 1;
            try
            {
                using var json = JsonDocument.Parse(parameters);
                return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("calculation", out var version)
                       && version.ValueKind == JsonValueKind.Number && version.TryGetInt32(out int number) ? number : 1;
            }
            catch (JsonException) { return 1; }
        }

        private static string Write(Action<Utf8JsonWriter> body)
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                body(writer);
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static void WriteStrings(Utf8JsonWriter w, string name, IEnumerable<string> values)
        {
            w.WriteStartArray(name);
            foreach (string value in (values ?? Enumerable.Empty<string>()).Where(v => v != null).Distinct().OrderBy(v => v, StringComparer.Ordinal))
                w.WriteStringValue(value);
            w.WriteEndArray();
        }

        /// <summary>A finite number as a JSON number; NaN or an infinity, which JSON cannot hold, as its invariant text.</summary>
        private static void WriteNumberValue(Utf8JsonWriter w, double value)
        {
            if (double.IsFinite(value)) w.WriteNumberValue(value);
            else w.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
        }
    }
}
