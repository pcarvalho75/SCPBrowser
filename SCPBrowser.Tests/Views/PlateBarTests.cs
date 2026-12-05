using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using Microsoft.Data.Sqlite;
using SCPBrowser.Models;
using SCPBrowser.Services;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The plate bar is the single source of plate ticks and plate colours. These tests hold it to its contract when the
/// plates of the open project are read again (after a plate is registered or runs are imported), when another project
/// is loaded, and when a project holds two plates of one name.
/// </summary>
public class PlateBarTests
{
    private static async Task<string> NewProjectAsync(params string[] plateNames)
    {
        string path = Path.Combine(TestData.NewScratchFolder("plates"), "project.db");
        await new ProjectDatabaseService(path).CreateProjectAsync("test project", "");
        var plates = new PlateService(path);
        foreach (string name in plateNames)
            await plates.CreatePlateAsync(new PlateInfo { PlateName = name });
        SqliteConnection.ClearAllPools();
        return path;
    }

    private static List<PlateFilterItem> Items(PlateFilterControl bar) =>
        ((ItemsControl)bar.FindName("PlateButtonsControl")).Items.Cast<PlateFilterItem>().ToList();

    private static PlateFilterItem Item(PlateFilterControl bar, string name) => Items(bar).Single(p => p.PlateName == name);

    /// <summary>Lays the bar out without showing it, so its plate buttons exist, and returns the button of one plate.</summary>
    private static ToggleButton PlateButton(PlateFilterControl bar, string name)
    {
        bar.Measure(new Size(1200, 60));
        bar.Arrange(new Rect(0, 0, 1200, 60));
        bar.UpdateLayout();
        return FindButtons(bar).Single(b => ((PlateFilterItem)b.DataContext).PlateName == name);
    }

    private static IEnumerable<ToggleButton> FindButtons(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is ToggleButton button)
                yield return button;
            foreach (var deeper in FindButtons(child))
                yield return deeper;
        }
    }

    [Fact]
    public async Task RegisteringAThirdPlateKeepsTheUntickedPlateAndTheRecolouredPlate()
    {
        string project = await NewProjectAsync("Plate A", "Plate C");
        var recolour = Color.FromRgb(239, 68, 68);

        var result = await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(project);

            // The user unticks Plate A on its button and gives Plate C a colour from the swatch menu.
            PlateButton(bar, "Plate A").IsChecked = false;
            bar.UpdatePlateColor(Item(bar, "Plate C").PlateId, recolour);
            Color colourA = Item(bar, "Plate A").PlateColor.Color;

            // A third plate is registered; its name sorts between the two, and the bar reads the plates again.
            await new PlateService(project).CreatePlateAsync(new PlateInfo { PlateName = "Plate B" });
            await bar.LoadPlatesAsync(project);

            var plates = Items(bar).Select(p => (p.PlateName, p.PlateId, p.IsSelected, Colour: p.PlateColor.Color)).ToList();
            return (Plates: plates, Selected: bar.GetSelectedPlateIds(), ColourA: colourA);
        });

        var a = result.Plates.Single(p => p.PlateName == "Plate A");
        var b = result.Plates.Single(p => p.PlateName == "Plate B");
        var c = result.Plates.Single(p => p.PlateName == "Plate C");

        Assert.False(a.IsSelected);
        Assert.True(b.IsSelected);
        Assert.True(c.IsSelected);
        Assert.Equal(new[] { b.PlateId, c.PlateId }.OrderBy(i => i), result.Selected.OrderBy(i => i));

        Assert.Equal(result.ColourA, a.Colour);
        Assert.Equal(recolour, c.Colour);
        Assert.NotEqual(a.Colour, b.Colour);
        Assert.NotEqual(c.Colour, b.Colour);
    }

    [Fact]
    public async Task OpeningAProjectStartsWithEveryPlateTickedAndPaletteColours()
    {
        string first = await NewProjectAsync("Plate 1", "Plate 2");
        string second = await NewProjectAsync("Plate 1", "Plate 2");

        var result = await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(first);
            Item(bar, "Plate 1").IsSelected = false;
            bar.UpdatePlateColor(Item(bar, "Plate 2").PlateId, Colors.Black);

            // Another project whose plates carry the same ids and names.
            await bar.LoadPlatesAsync(second);
            var afterSwitch = Items(bar).Select(p => (p.IsSelected, p.PlateColor.Color)).ToList();

            // The same project opened again.
            await bar.LoadPlatesAsync(second);
            Item(bar, "Plate 1").IsSelected = false;
            bar.UpdatePlateColor(Item(bar, "Plate 2").PlateId, Colors.Black);
            await bar.LoadPlatesAsync(second, opening: true);
            var afterReopen = Items(bar).Select(p => (p.IsSelected, p.PlateColor.Color)).ToList();

            return (afterSwitch, afterReopen);
        });

        var expected = new[]
        {
            (true, PlateFilterControl.PlateColorPalette[0]),
            (true, PlateFilterControl.PlateColorPalette[1]),
        };
        Assert.Equal(expected, result.afterSwitch);
        Assert.Equal(expected, result.afterReopen);
    }

    [Fact]
    public async Task TwoPlatesOfOneNameStillLoadAndShareOneColourEntry()
    {
        // A project made before a repeated name was refused at registration.
        string project = await NewProjectAsync("Plate 1", "Plate 1", "Plate 2");

        var result = await Sta.RunAsync(async () =>
        {
            var bar = new PlateFilterControl();
            await bar.LoadPlatesAsync(project);
            var items = Items(bar);
            int lowestId = items.Where(p => p.PlateName == "Plate 1").Min(p => p.PlateId);
            return (ByName: bar.GetPlateColorMap(), ById: bar.GetPlateColorMapById(), Count: items.Count, LowestId: lowestId);
        });

        Assert.Equal(3, result.Count);
        Assert.Equal(3, result.ById.Count);
        Assert.Equal(new[] { "Plate 1", "Plate 2" }, result.ByName.Keys.OrderBy(k => k));
        Assert.Equal(result.ById[result.LowestId], result.ByName["Plate 1"]);
    }

    [Fact]
    public void ANewPlateCannotTakeANameTheProjectAlreadyHas()
    {
        var result = Sta.Run(() =>
        {
            var dialog = new NewPlateDialog { ExistingPlateNames = new[] { "Plate 1", "Plate 2" } };
            var name = (TextBox)dialog.FindName("PlateNameTextBox");
            var create = (Button)dialog.FindName("CreateButton");
            var message = (TextBlock)dialog.FindName("PlateNameMessage");

            var states = new List<(string Typed, bool CanCreate, bool MessageShown, string Message)>();
            foreach (string typed in new[] { "Plate 1", " plate 1 ", "Plate 3" })
            {
                name.Text = typed;
                states.Add((typed, create.IsEnabled, message.Visibility == Visibility.Visible, message.Text));
            }

            // The Create handler refuses a repeated name even if it is reached while the button is enabled.
            name.Text = "Plate 3";
            dialog.ExistingPlateNames = new[] { "Plate 3" };
            bool enabledAfterListChange = create.IsEnabled;
            create.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var created = dialog.PlateInfo;
            dialog.Close();
            return (states, enabledAfterListChange, created);
        });

        Assert.False(result.states[0].CanCreate);
        Assert.True(result.states[0].MessageShown);
        Assert.Contains("already has a plate named \"Plate 1\"", result.states[0].Message);
        Assert.False(result.states[1].CanCreate);
        Assert.True(result.states[1].MessageShown);
        Assert.True(result.states[2].CanCreate);
        Assert.False(result.states[2].MessageShown);
        Assert.False(result.enabledAfterListChange);
        Assert.Null(result.created);
    }
}
