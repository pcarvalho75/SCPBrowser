// Every MessageBox.Show in this program resolves to AppMessageBox.Show through this alias, so that one switch decides
// whether a message box may appear on the desktop at all.
global using MessageBox = SCPBrowser.Services.AppMessageBox;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;

namespace SCPBrowser.Services
{
    /// <summary>A message the program raised, as a message box would have shown it, and the answer it got.</summary>
    public sealed record AppMessage(string Caption, string Text, MessageBoxButton Buttons, MessageBoxImage Icon, MessageBoxResult Answer)
    {
        /// <summary>True for an error or a warning (the icons of failures), false for information and questions.</summary>
        public bool IsProblem => Icon is MessageBoxImage.Error or MessageBoxImage.Warning;
    }

    /// <summary>
    /// The program's message boxes. Normally <see cref="Show(string)"/> and its overloads show the box exactly as
    /// <see cref="System.Windows.MessageBox"/> does. While <see cref="Unattended"/> is set (a scripted run, a test) nothing
    /// is shown: the message is recorded and answered with the box's default button, the answer Enter would give.
    /// </summary>
    public static class AppMessageBox
    {
        private static int _unattended;
        private static readonly object Gate = new();
        private static readonly List<AppMessage> RecordedList = new();

        /// <summary>When true, no message box is shown; each message is recorded and answered with its default button.</summary>
        public static bool Unattended
        {
            get => Volatile.Read(ref _unattended) == 1;
            set => Volatile.Write(ref _unattended, value ? 1 : 0);
        }

        /// <summary>Raised on the calling thread for every message answered while unattended.</summary>
        public static event Action<AppMessage>? Recorded;

        /// <summary>The messages answered while unattended since the last <see cref="ClearRecorded"/>, oldest first.</summary>
        public static IReadOnlyList<AppMessage> RecordedMessages
        {
            get { lock (Gate) return RecordedList.ToArray(); }
        }

        public static void ClearRecorded()
        {
            lock (Gate) RecordedList.Clear();
        }

        /// <summary>The button a box answers with when Enter is pressed: the default given, else its first button.</summary>
        public static MessageBoxResult DefaultAnswer(MessageBoxButton buttons, MessageBoxResult defaultResult)
        {
            bool offered = buttons switch
            {
                MessageBoxButton.OK => defaultResult == MessageBoxResult.OK,
                MessageBoxButton.OKCancel => defaultResult is MessageBoxResult.OK or MessageBoxResult.Cancel,
                MessageBoxButton.YesNo => defaultResult is MessageBoxResult.Yes or MessageBoxResult.No,
                MessageBoxButton.YesNoCancel => defaultResult is MessageBoxResult.Yes or MessageBoxResult.No or MessageBoxResult.Cancel,
                _ => false,
            };
            if (offered)
                return defaultResult;
            return buttons is MessageBoxButton.YesNo or MessageBoxButton.YesNoCancel ? MessageBoxResult.Yes : MessageBoxResult.OK;
        }

        public static MessageBoxResult Show(string messageBoxText) =>
            Decide(null, messageBoxText, string.Empty, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(string messageBoxText, string caption) =>
            Decide(null, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button) =>
            Decide(null, messageBoxText, caption, button, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon) =>
            Decide(null, messageBoxText, caption, button, icon, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult) =>
            Decide(null, messageBoxText, caption, button, icon, defaultResult, MessageBoxOptions.None);

        public static MessageBoxResult Show(string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, MessageBoxOptions options) =>
            Decide(null, messageBoxText, caption, button, icon, defaultResult, options);

        public static MessageBoxResult Show(Window owner, string messageBoxText) =>
            Decide(owner, messageBoxText, string.Empty, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption) =>
            Decide(owner, messageBoxText, caption, MessageBoxButton.OK, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption, MessageBoxButton button) =>
            Decide(owner, messageBoxText, caption, button, MessageBoxImage.None, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon) =>
            Decide(owner, messageBoxText, caption, button, icon, MessageBoxResult.None, MessageBoxOptions.None);

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult) =>
            Decide(owner, messageBoxText, caption, button, icon, defaultResult, MessageBoxOptions.None);

        public static MessageBoxResult Show(Window owner, string messageBoxText, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, MessageBoxOptions options) =>
            Decide(owner, messageBoxText, caption, button, icon, defaultResult, options);

        private static MessageBoxResult Decide(Window? owner, string text, string caption, MessageBoxButton button, MessageBoxImage icon,
            MessageBoxResult defaultResult, MessageBoxOptions options)
        {
            if (Unattended)
            {
                var message = new AppMessage(caption ?? string.Empty, text ?? string.Empty, button, icon, DefaultAnswer(button, defaultResult));
                lock (Gate) RecordedList.Add(message);
                Recorded?.Invoke(message);
                return message.Answer;
            }

            return owner == null
                ? System.Windows.MessageBox.Show(text, caption, button, icon, defaultResult, options)
                : System.Windows.MessageBox.Show(owner, text, caption, button, icon, defaultResult, options);
        }
    }
}
