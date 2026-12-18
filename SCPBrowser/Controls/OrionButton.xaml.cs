using System.Windows;
using System.Windows.Controls;
using SCPBrowser.Services;

namespace SCPBrowser.Controls
{
    /// <summary>
    /// Get Orion when Orion is not installed for this user, Open Orion when it is (<see cref="OrionLaunch"/>). It looks
    /// again each time it is shown or clicked, so an Orion installed or removed meanwhile is seen.
    /// </summary>
    public partial class OrionButton : UserControl
    {
        private string? _localAppData = OrionInstall.LocalAppData;

        public OrionButton()
        {
            InitializeComponent();
            Loaded += (_, _) => Refresh();
            Refresh();
        }

        /// <summary>The LocalApplicationData folder Orion is looked for in: this user's, unless a test gives another.</summary>
        public string? LocalAppData
        {
            get => _localAppData;
            set
            {
                _localAppData = value;
                Refresh();
            }
        }

        /// <summary>Whether Orion was installed when the button last looked.</summary>
        public bool OrionInstalled { get; private set; }

        /// <summary>The caption the button shows: Get Orion or Open Orion.</summary>
        public string Caption => CaptionText.Text;

        /// <summary>Looks again whether Orion is installed, and says so.</summary>
        public void Refresh()
        {
            OrionInstalled = OrionInstall.IsInstalled(_localAppData);
            CaptionText.Text = OrionLaunch.Caption(OrionInstalled);
            LaunchButton.ToolTip = OrionLaunch.Description(OrionInstalled);
        }

        private void LaunchButton_Click(object sender, RoutedEventArgs e)
        {
            Refresh();
            OrionLaunch.Open(_localAppData);
        }
    }
}
