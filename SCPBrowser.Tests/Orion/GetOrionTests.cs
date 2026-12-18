using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using SCPBrowser.Controls;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Orion;

/// <summary>
/// Get Orion and Open Orion, in the three places they are offered: the welcome screen, the Help menu and the import
/// dialog's header. Without Orion they open its download page, with Orion they start its program, both through the
/// shell-open helper, which records and opens nothing here. Orion is looked for in a fake LocalApplicationData folder.
/// The places are drawn to pictures in both states (Renders), never shown. The class runs alone: it reads the
/// process-wide record of shell opens.
/// </summary>
[Collection(RunsAloneCollection.Name)]
public sealed class GetOrionTests
{
    private static string FakeLocalAppData(bool installed)
    {
        string localAppData = TestData.NewScratchFolder("localappdata");
        Directory.CreateDirectory(Path.Combine(localAppData, "OrionDIA", "current"));
        if (installed)
        {
            File.WriteAllBytes(Path.Combine(localAppData, "OrionDIA", "Update.exe"), []);
            File.WriteAllBytes(OrionInstall.DesktopProgram(localAppData), []);
        }
        return localAppData;
    }

    private static void Click(OrionButton button) =>
        ((Button)button.FindName("LaunchButton")).RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));

    [Fact]
    public void TheTargetIsOrionsProgramWhenItIsInstalledAndItsDownloadPageWhenItIsNot()
    {
        string installed = FakeLocalAppData(installed: true);

        Assert.Equal(Path.Combine(installed, "OrionDIA", "current", "OrionMS.Desktop.exe"), OrionLaunch.Target(installed));
        Assert.Equal("https://pcarvalho75.github.io/OrionDIA-releases/", OrionLaunch.Target(FakeLocalAppData(installed: false)));
        Assert.Equal(OrionLaunch.DownloadPage, OrionLaunch.Target(null));
        Assert.Equal(("Open Orion", "Get Orion"), (OrionLaunch.Caption(true), OrionLaunch.Caption(false)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TheWelcomeScreenAndTheHelpMenuGetOrOpenOrion(bool installed)
    {
        string localAppData = FakeLocalAppData(installed);
        string state = installed ? "installed" : "not-installed";
        AppShell.ClearRecorded();
        var (caption, header, opens) = Sta.Run(() =>
        {
            var window = new MainWindow();
            try
            {
                var button = (OrionButton)window.FindName("WelcomeOrionButton");
                button.LocalAppData = localAppData;
                var help = ((Menu)window.FindName("MainMenu")).Items.OfType<MenuItem>().Single(m => (string)m.Header == "_Help");
                help.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, help));
                var item = (MenuItem)window.FindName("OrionMenuItem");
                string header = (string)item.Header;

                Click(button);
                item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent, item));
                var opens = AppShell.RecordedOpens.ToList();

                Renders.Save(Renders.TakeContent(window), $"get-orion-welcome-{state}", 1400, 900);
                Renders.Save(Renders.SubmenuOf(help), $"get-orion-help-menu-{state}");
                return (button.Caption, header, opens);
            }
            finally
            {
                window.Close();
            }
        });
        AppShell.ClearRecorded();

        string target = installed ? OrionInstall.DesktopProgram(localAppData) : OrionLaunch.DownloadPage;
        Assert.Equal(installed ? "Open Orion" : "Get Orion", caption);
        Assert.Equal(installed ? "Open _Orion" : "Get _Orion", header);
        Assert.Equal([target, target], opens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TheImportDialogsHeaderGetsOrOpensOrion(bool installed)
    {
        string localAppData = FakeLocalAppData(installed);
        string state = installed ? "installed" : "not-installed";
        string folder = TestData.NewScratchFolder("get-orion-dialog");
        string project = Path.Combine(folder, "project.db");
        await new ProjectDatabaseService(project).CreateProjectAsync("get orion", "");
        await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate 1" });
        SqlitePools.Release(project);
        AppShell.ClearRecorded();

        var (caption, opens) = await Sta.RunAsync(async () =>
        {
            var dialog = new ImportParquetDialog(new ParquetDataService(project), new PlateService(project), folder);
            try
            {
                await dialog.Loading;
                var button = (OrionButton)dialog.FindName("OrionButton");
                button.LocalAppData = localAppData;
                Click(button);
                var opens = AppShell.RecordedOpens.ToList();
                await Renders.SaveAsync(Renders.TakeContent(dialog), $"get-orion-import-dialog-{state}", 950, 750);
                return (button.Caption, opens);
            }
            finally
            {
                dialog.Close();
            }
        });
        AppShell.ClearRecorded();
        SqlitePools.Release(project);

        string target = installed ? OrionInstall.DesktopProgram(localAppData) : OrionLaunch.DownloadPage;
        Assert.Equal(installed ? "Open Orion" : "Get Orion", caption);
        Assert.Equal([target], opens);
    }
}
