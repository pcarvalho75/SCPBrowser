using System.Windows;

namespace SCPBrowser
{
    public partial class EditProjectDialog : Window
    {
        private readonly string _currentName;

        public string ProjectName { get; private set; }
        public string ProjectDescription { get; private set; }

        public EditProjectDialog(string currentName, string currentDescription)
        {
            InitializeComponent();
            _currentName = currentName ?? "";
            ProjectNameTextBox.Text = _currentName;
            DescriptionTextBox.Text = currentDescription ?? "";
        }

        private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
            SaveButton.IsEnabled = !string.IsNullOrWhiteSpace(ProjectNameTextBox.Text);

        private void Save_Click(object sender, RoutedEventArgs e)
        {
            string name = ProjectNameTextBox.Text.Trim();
            // A name the project already has is kept as it is; a new one follows the rule of a new project.
            if (name != _currentName.Trim() && NewProjectDialog.NameProblem(name) is string problem)
            {
                MessageBox.Show(problem, "Invalid Project Name", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            ProjectName = name;
            ProjectDescription = DescriptionTextBox.Text.Trim();
            DialogResult = true;
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
