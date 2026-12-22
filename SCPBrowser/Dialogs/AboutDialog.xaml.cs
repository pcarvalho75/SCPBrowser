using System;
using System.IO;
using System.Windows;
using SCPBrowser.Services;

namespace SCPBrowser
{
    /// <summary>Help, About: the program, its version, and the licences of the libraries it ships with.</summary>
    public partial class AboutDialog : Window
    {
        /// <summary>
        /// The licences and copyrights of the shipped libraries, made from the packages by third-party/make-notices.ps1 and
        /// copied next to the executable by the build.
        /// </summary>
        public static string NoticesPath => Path.Combine(AppContext.BaseDirectory, "Help", "ThirdPartyNotices.txt");

        public AboutDialog()
        {
            InitializeComponent();
            VersionText.Text = $"Version {ProgramName.VersionWithBuild}";
        }

        private void Notices_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (!File.Exists(NoticesPath))
                    throw new FileNotFoundException("The file is not next to the application.", NoticesPath);
                AppShell.Open(NoticesPath);
            }
            catch (Exception ex)
            {
                MessageBox.Show($"Could not open the third-party notices:\n\n{NoticesPath}\n\n{ex.Message}",
                    "Third-Party Notices", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
    }
}
