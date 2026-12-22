using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace SCPBrowser.Services
{
    /// <summary>
    /// What separates a stored cell-type call from the one a pass would make now, in words: each text is the end of
    /// "1 cell type call was made ..." (<see cref="CellTypePredictionResult.MadeOtherwise"/>). Only what is certain is said;
    /// a call nothing is known against gets no text.
    /// </summary>
    public static class StoredCallOrigin
    {
        /// <summary>
        /// The first program that kept identifications to 1% FDR and read precursor quantities was made at this time, so a
        /// call older than this was made without either.
        /// </summary>
        private static readonly DateTime FdrLimitAndPrecursorQuantities = new(2026, 8, 5, 6, 47, 0, DateTimeKind.Utc);

        /// <summary>
        /// For a call that says nothing of its input: calls carry a fingerprint since 17 December 2026, and since that day the
        /// classifier leaves the project's contaminants out, so any contaminant marked now was read then.
        /// </summary>
        /// <param name="classifiedAt">When the call was made; null when not known.</param>
        /// <param name="searchReport">True for data read from a search engine's report, which has q-values and precursor
        /// quantities; false for a gene matrix.</param>
        /// <param name="contaminants">The number of protein groups the project marks as contaminants.</param>
        public static string WithoutFingerprint(DateTime? classifiedAt, bool searchReport, int contaminants)
        {
            var since = new List<string>();
            if (searchReport && classifiedAt < FdrLimitAndPrecursorQuantities)
                since.AddRange(new[] { "kept identifications to 1% FDR", "read precursor quantities" });
            if (contaminants > 0)
                since.Add($"left the project's {contaminants.ToString(CultureInfo.InvariantCulture)} contaminant protein group{(contaminants == 1 ? "" : "s")} out");
            return since.Count == 0 ? null : "before the program " + Join(since);
        }

        /// <summary>"a", "a and b", "a, b and c".</summary>
        private static string Join(List<string> parts) =>
            parts.Count < 2 ? string.Concat(parts) : string.Join(", ", parts.Take(parts.Count - 1)) + " and " + parts[^1];

        /// <summary>For a call of another method than the one the project is set to.</summary>
        public static string OtherMethod(string stored, string now) =>
            $"with the {ClassifierMethods.DisplayName(stored)} method, while the project is set to {ClassifierMethods.DisplayName(now)}";

        /// <summary>
        /// For a call whose fingerprint is not that of the input now: what its parameters differ in from
        /// <paramref name="parametersNow"/>, or when they are the same, the data or the reference.
        /// </summary>
        /// <param name="dataChanged">True when the project records a change of its contaminants or negative controls that no
        /// pass has followed.</param>
        public static string OtherInput(string storedParameters, string parametersNow, bool dataChanged)
        {
            var others = Differences(storedParameters, parametersNow);
            if (others.Count > 0)
                return "with other " + Join(others) + " than the project has now";
            return dataChanged ? "before the project's contaminants or negative controls were changed"
                               : "from other protein values, or another reference, than the project has now";
        }

        /// <summary>For the calls of the marker classes when their input is no longer the project's.</summary>
        public const string OtherMarkerInput = "from other marker classes, settings, cells or protein values than the project has now";

        internal static string RecordedPriors(string parameters)
        {
            try
            {
                using var json = JsonDocument.Parse(parameters ?? "{}");
                return json.RootElement.ValueKind == JsonValueKind.Object
                    && json.RootElement.TryGetProperty("prior_weights", out var weights)
                    && weights.ValueKind == JsonValueKind.Object ? weights.GetRawText() : null;
            }
            catch (JsonException) { return null; }
        }

        /// <summary>Profile never applied priors. Compare old runs with the unused metadata their fingerprint includes.</summary>
        internal static string WithRecordedProfilePriors(string current, string recordedPriors)
        {
            if (recordedPriors == null) return current;
            using var json = JsonDocument.Parse(current);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
            {
                writer.WriteStartObject();
                foreach (var property in json.RootElement.EnumerateObject())
                {
                    if (property.NameEquals("prior_weights"))
                    {
                        writer.WritePropertyName(property.Name);
                        writer.WriteRawValue(recordedPriors);
                    }
                    else
                        property.WriteTo(writer);
                }
                writer.WriteEndObject();
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        /// <summary>The settings two parameter texts differ in, as the user knows them, in the order they are stored in.</summary>
        private static List<string> Differences(string stored, string now)
        {
            var names = new List<string>();
            try
            {
                using var a = JsonDocument.Parse(stored ?? "{}");
                using var b = JsonDocument.Parse(now ?? "{}");
                if (a.RootElement.ValueKind != JsonValueKind.Object || b.RootElement.ValueKind != JsonValueKind.Object) return names;
                string Value(JsonDocument json, string key) => json.RootElement.TryGetProperty(key, out var value) ? value.GetRawText() : null;
                foreach (string key in a.RootElement.EnumerateObject().Concat(b.RootElement.EnumerateObject()).Select(p => p.Name).Distinct())
                {
                    if (string.Equals(Value(a, key), Value(b, key), StringComparison.Ordinal)) continue;
                    string name = key switch
                    {
                        "key_markers" or "marker_options" => "key markers",
                        "prior_weights" => "prior weights",
                        "excluded_cell_types" => "excluded cell types",
                        "reference_classes" => "reference cell types",
                        _ => "method settings",
                    };
                    if (!names.Contains(name)) names.Add(name);
                }
            }
            catch (JsonException) { }   // a text that cannot be read says nothing
            return names;
        }
    }
}
