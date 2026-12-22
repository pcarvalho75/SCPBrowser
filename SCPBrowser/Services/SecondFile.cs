using System.IO;
using System.Windows;

namespace SCPBrowser.Services
{
    /// <summary>
    /// For an export that writes a second file beside the one the user names (a vector image, a table, a text). The save
    /// dialog asks before it replaces the file the user named, and nobody asked about the other one.
    /// </summary>
    public static class SecondFile
    {
        /// <summary>
        /// True when the export may write <paramref name="path"/>: no such file exists, or the user agrees to replace it.
        /// Otherwise the export writes nothing. Ask before the first file is written.
        /// </summary>
        public static bool MayWrite(string path) =>
            !File.Exists(path) ||
            MessageBox.Show(
                $"This export writes a second file, and a file of that name exists already:\n\n{path}\n\n" +
                "Replace it? With No, nothing is exported, and you can export again under another name.",
                "Replace File",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No) == MessageBoxResult.Yes;
    }
}
