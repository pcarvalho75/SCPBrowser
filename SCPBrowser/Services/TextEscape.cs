namespace SCPBrowser.Services
{
    /// <summary>
    /// The one encoding of text for each format the program writes: a field of a comma-separated file, and text inside
    /// XML, SVG or HTML.
    /// </summary>
    public static class TextEscape
    {
        private static readonly char[] CsvSpecial = { ',', '"', '\r', '\n' };

        /// <summary>
        /// A CSV field as RFC 4180 has it: in quotes, with each quote doubled, when it holds a comma, a quote, a carriage
        /// return or a line feed, so that it stays one field on one record; as it is otherwise. Empty for null.
        /// </summary>
        public static string CsvField(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            return text.IndexOfAny(CsvSpecial) >= 0 ? "\"" + text.Replace("\"", "\"\"") + "\"" : text;
        }

        /// <summary>
        /// Text for XML, SVG or HTML, in an element or in a double-quoted attribute: the ampersand, the angle brackets and
        /// the double quote as entities. Line breaks are kept as they are. Empty for null.
        /// </summary>
        public static string Markup(string? text) => string.IsNullOrEmpty(text)
            ? string.Empty
            : text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\"", "&quot;");
    }
}
