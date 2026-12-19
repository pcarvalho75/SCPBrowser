using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using Microsoft.Win32;

namespace SCPBrowser.Services
{
    /// <summary>
    /// Opens a file or folder picker, or, while unattended (tests and scripts, <see cref="AppMessageBox.Unattended"/>),
    /// records the request and answers it without opening anything: with the answer the calling flow gave
    /// (<see cref="AnswerWith"/>), else as a cancel. Every picker of the program goes through <see cref="Show"/>, as every
    /// shell start goes through <see cref="AppShell"/>.
    /// </summary>
    public static class FilePicker
    {
        /// <summary>A picker asked for while unattended: open, save or folder, with its title, filter and file name.</summary>
        public sealed record Request(string Kind, string Title, string? Filter, string? FileName);

        private static readonly AsyncLocal<Func<Request, string?>?> Answer = new();
        private static readonly object Gate = new();
        private static readonly List<Request> Requests = new();

        /// <summary>The pickers asked for while unattended since the last clear, oldest first.</summary>
        public static IReadOnlyList<Request> RecordedRequests
        {
            get { lock (Gate) return Requests.ToArray(); }
        }

        public static void ClearRecorded()
        {
            lock (Gate) Requests.Clear();
        }

        /// <summary>
        /// Answers the pickers the calling flow (its awaits and the dispatcher calls it makes) asks for while unattended,
        /// until disposed: the path to pick, or null to cancel.
        /// </summary>
        public static IDisposable AnswerWith(Func<Request, string?> answer)
        {
            var previous = Answer.Value;
            Answer.Value = answer;
            return new Restore(previous);
        }

        /// <summary>
        /// Shows <paramref name="dialog"/>, owned by <paramref name="owner"/> when one is given, or answers it while
        /// unattended; true when a file or folder was picked (then in the dialog's FileName or FolderName).
        /// </summary>
        public static bool Show(CommonItemDialog dialog, Window? owner = null)
        {
            if (!AppMessageBox.Unattended)
                return (owner != null ? dialog.ShowDialog(owner) : dialog.ShowDialog()) == true;

            string kind = dialog switch { SaveFileDialog => "save", OpenFolderDialog => "folder", _ => "open" };
            var file = dialog as FileDialog;
            var request = new Request(kind, dialog.Title ?? string.Empty, file?.Filter, file?.FileName);
            lock (Gate) Requests.Add(request);

            string? path = Answer.Value?.Invoke(request);
            if (string.IsNullOrEmpty(path))
                return false;
            if (file != null)
                file.FileName = path;
            else if (dialog is OpenFolderDialog folder)
                folder.FolderName = path;
            return true;
        }

        private sealed class Restore(Func<Request, string?>? previous) : IDisposable
        {
            public void Dispose() => Answer.Value = previous;
        }
    }
}
