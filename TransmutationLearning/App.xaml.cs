using System;
using System.IO;
using System.Windows;

namespace TransmutationLearning
{
    public partial class App : Application
    {
        public App()
        {
            // Most of the work starts in click handlers that nothing awaits. Without this, an error that leaves one of them
            // closes the program without a word.
            DispatcherUnhandledException += (_, e) =>
            {
                ReportError(e.Exception, LogFolder, closing: false);
                e.Handled = true; // the loaded data and the panel are worth more than one failed action
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                if (e.ExceptionObject is Exception ex && !Dispatcher.HasShutdownStarted)
                    ReportError(ex, LogFolder, closing: true);
            };
        }

        private static string LogFolder => Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TransmutationLearning");

        /// <summary>Appends the error to transmutation-errors.log in <paramref name="folder"/> and tells the user where it is.</summary>
        internal static void ReportError(Exception error, string folder, bool closing)
        {
            string log = Path.Combine(folder, "transmutation-errors.log");
            string written;
            try
            {
                Directory.CreateDirectory(folder);
                File.AppendAllText(log, FormattableString.Invariant($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}{Environment.NewLine}{error}{Environment.NewLine}{Environment.NewLine}"));
                written = $"The details were added to:{Environment.NewLine}{log}";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                written = "The details could not be written to a log file.";
            }

            MessageBox.Show(
                $"Something went wrong inside TransmutationLearning.\n\n{error.GetType().Name}: {error.Message}\n\n{written}\n\n" +
                (closing ? "The program has to close." : "The last action was not completed. Check what is on screen before you go on."),
                "TransmutationLearning", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
