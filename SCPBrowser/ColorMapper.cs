using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows.Media;

namespace SCPBrowser
{
    /// <summary>
    /// Provides color mapping utilities for data visualization using Viridis-like gradient
    /// </summary>
    public static class ColorMapper
    {
        /// <summary>
        /// Converts HSV color values to an RGB Color.
        /// </summary>
        public static Color HsvToRgb(double h, double s, double v)
        {
            double c = v * s;
            double x = c * (1 - Math.Abs((h / 60.0) % 2 - 1));
            double m = v - c;

            double r, g, b;

            if (h < 60) { r = c; g = x; b = 0; }
            else if (h < 120) { r = x; g = c; b = 0; }
            else if (h < 180) { r = 0; g = c; b = x; }
            else if (h < 240) { r = 0; g = x; b = c; }
            else if (h < 300) { r = x; g = 0; b = c; }
            else { r = c; g = 0; b = x; }

            return Color.FromRgb(
                (byte)((r + m) * 255),
                (byte)((g + m) * 255),
                (byte)((b + m) * 255)
            );
        }

        /// <summary>Colour <paramref name="index"/> of <paramref name="count"/> spread evenly round the colour wheel from red, all of one saturation and value.</summary>
        public static Color EvenHue(int index, int count, double saturation, double value) =>
            HsvToRgb((double)index / count * 360.0, saturation, value);

        /// <summary>The colour as SVG, CSS and the tooltips write it: "#RRGGBB".</summary>
        public static string Hex(Color colour) => $"#{colour.R:X2}{colour.G:X2}{colour.B:X2}";

        /// <summary>A brush of one colour that no longer changes, so that it can be shared and drawn faster.</summary>
        public static SolidColorBrush FrozenBrush(Color colour)
        {
            var brush = new SolidColorBrush(colour);
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Gets a Viridis-inspired color based on a normalized value (0-1)
        /// </summary>
        /// <param name="normalizedValue">Value between 0 and 1</param>
        /// <returns>Color from blue (0) through green to yellow (1), with gray for values near 0</returns>
        public static Color GetViridisColor(double normalizedValue)
        {
            normalizedValue = Math.Max(0, Math.Min(1, normalizedValue));

            if (normalizedValue < 0.001)
            {
                return Color.FromRgb(200, 200, 200);
            }

            byte r, g, b;

            if (normalizedValue < 0.25)
            {
                double t = normalizedValue / 0.25;
                r = (byte)(68 + t * (59 - 68));
                g = (byte)(1 + t * (82 - 1));
                b = (byte)(84 + t * (139 - 84));
            }
            else if (normalizedValue < 0.5)
            {
                double t = (normalizedValue - 0.25) / 0.25;
                r = (byte)(59 + t * (33 - 59));
                g = (byte)(82 + t * (145 - 82));
                b = (byte)(139 + t * (140 - 139));
            }
            else if (normalizedValue < 0.75)
            {
                double t = (normalizedValue - 0.5) / 0.25;
                r = (byte)(33 + t * (94 - 33));
                g = (byte)(145 + t * (201 - 145));
                b = (byte)(140 + t * (97 - 140));
            }
            else
            {
                double t = (normalizedValue - 0.75) / 0.25;
                r = (byte)(94 + t * (253 - 94));
                g = (byte)(201 + t * (231 - 201));
                b = (byte)(97 + t * (37 - 97));
            }

            return Color.FromRgb(r, g, b);
        }

        /// <summary>
        /// A colour map as the project saves it ("CellTypeColors", "BioConditionColors", "PlateColors"): comma separated
        /// "key=RRGGBB" entries, the key escaped so that a comma or an equals sign in a name survives. Empty for no map.
        /// </summary>
        public static string FormatSavedColors(IReadOnlyDictionary<string, Color>? map)
        {
            if (map == null || map.Count == 0) return string.Empty;
            return string.Join(",", map.Select(kvp =>
                $"{Uri.EscapeDataString(kvp.Key)}={kvp.Value.R:X2}{kvp.Value.G:X2}{kvp.Value.B:X2}"));
        }

        /// <summary>
        /// Reads a colour map written by <see cref="FormatSavedColors"/>. An entry with no "=", or whose colour is not
        /// six hexadecimal digits, is skipped; a key given twice keeps its last colour. Empty for null or empty text.
        /// </summary>
        public static Dictionary<string, Color> ParseSavedColors(string? saved)
        {
            var map = new Dictionary<string, Color>();
            if (string.IsNullOrEmpty(saved)) return map;
            foreach (var entry in saved.Split(','))
            {
                var eq = entry.LastIndexOf('=');
                if (eq < 0) continue;
                string key = Uri.UnescapeDataString(entry.Substring(0, eq));
                string hex = entry.Substring(eq + 1);
                if (hex.Length != 6) continue;
                if (!byte.TryParse(hex.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var r) ||
                    !byte.TryParse(hex.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var g) ||
                    !byte.TryParse(hex.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var b))
                {
                    System.Diagnostics.Debug.WriteLine($"[ParseSavedColors] Skipping malformed hex for '{key}': '{hex}'");
                    continue;
                }
                map[key] = Color.FromRgb(r, g, b);
            }
            return map;
        }
    }
}