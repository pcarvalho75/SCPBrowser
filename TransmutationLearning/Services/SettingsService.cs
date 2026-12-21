using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace TransmutationLearning.Services
{
    /// <summary>
    /// Keeps the expected order and weights of the cell types beside the parquet file they belong to. A file that cannot
    /// be read or written is reported to the caller, which goes on without it.
    /// </summary>
    public class SettingsService
    {
        private const string OrderFileExtension = ".distillorder.json";
        private const string WeightsFileExtension = ".distillweights.json";
        private static readonly JsonSerializerOptions Indented = new JsonSerializerOptions { WriteIndented = true };

        /// <summary>The saved order and weights, empty where nothing was saved, and what went wrong, or null.</summary>
        public (List<string> Order, Dictionary<string, double> Weights, string? Problem) Load(string? parquetPath)
        {
            string? problem = null;
            T Read<T>(string extension) where T : new()
            {
                string path = parquetPath + extension;
                try
                {
                    return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) ?? new T() : new T();
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
                {
                    problem = $"The saved settings in {Path.GetFileName(path)} could not be read: {ex.Message}";
                    return new T();
                }
            }

            if (string.IsNullOrEmpty(parquetPath))
                return (new List<string>(), new Dictionary<string, double>(), null);
            var order = Read<List<string>>(OrderFileExtension);
            var weights = Read<Dictionary<string, double>>(WeightsFileExtension);
            return (order, weights, problem);
        }

        /// <summary>Saves the order and the weights; returns what went wrong, or null.</summary>
        public string? Save(string? parquetPath, List<string> order, Dictionary<string, double> weights)
        {
            if (string.IsNullOrEmpty(parquetPath) || order.Count == 0)
                return null;
            try
            {
                File.WriteAllText(parquetPath + OrderFileExtension, JsonSerializer.Serialize(order, Indented));
                File.WriteAllText(parquetPath + WeightsFileExtension, JsonSerializer.Serialize(weights, Indented));
                return null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return $"The expected order and weights could not be saved beside the parquet file: {ex.Message}";
            }
        }
    }
}
