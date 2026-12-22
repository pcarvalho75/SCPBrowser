using System;
using System.Threading;
using System.Windows;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Copies text to the clipboard. Windows gives the clipboard to one program at a time, so a copy fails while another
    /// one (a remote desktop, a clipboard tool) holds it: the user is told, and nothing else happens.
    /// </summary>
    public static class AppClipboard
    {
        // Tests only, for their own flow of execution: takes the text in place of the clipboard.
        private static readonly AsyncLocal<Action<string>?> WriteForTest = new();

        /// <summary>Puts <paramref name="text"/> on the clipboard; false, with a message under <paramref name="caption"/>, when it could not.</summary>
        public static bool TrySetText(string text, string caption)
        {
            try
            {
                (WriteForTest.Value ?? Clipboard.SetText)(text);
                return true;
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Nothing was copied: the clipboard could not be used. Another program may be holding it; try again in a moment.\n\n{ex.Message}",
                    caption, MessageBoxButton.OK, MessageBoxImage.Warning);
                return false;
            }
        }
    }
}
