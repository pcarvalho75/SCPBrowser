using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The box for a number: what is typed becomes the value once, on Enter, on leaving the box or on a step; a text it
/// cannot take is refused with the numbers it takes, and the value stays.
/// </summary>
public class NumberBoxTests
{
    private static TextBox Text(NumberBox box) => (TextBox)box.FindName("ValueTextBox");

    private static void Leave(NumberBox box) =>
        Text(box).RaiseEvent(new KeyboardFocusChangedEventArgs(Keyboard.PrimaryDevice, Environment.TickCount, Text(box), null) { RoutedEvent = Keyboard.LostKeyboardFocusEvent });

    private static void Press(NumberBox box, Key key) =>
        Text(box).RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(box), Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent });

    private static void Under(string culture, Action test) => Sta.Run(() =>
    {
        var saved = CultureInfo.CurrentCulture;
        CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
        try { test(); }
        finally { CultureInfo.CurrentCulture = saved; }
    });

    [Theory]
    [InlineData("en-US", 2, "0,5", 0.5, "0.50")]
    [InlineData("en-US", 2, "0.5", 0.5, "0.50")]
    [InlineData("pt-BR", 2, "0,5", 0.5, "0,50")]
    [InlineData("pt-BR", 2, "0.5", 0.5, "0,50")]
    [InlineData("pt-BR", 2, "0.125", 0.125, "0,125")]
    [InlineData("en-US", 0, "1", 1.0, "1")]
    public void ATypedNumberIsReadWithAPointOrAComma(string culture, int decimals, string typed, double expected, string shown) => Under(culture, () =>
    {
        var box = new NumberBox { Maximum = 1, Decimals = decimals, Value = 0 };
        Text(box).Text = typed;
        Leave(box);
        Assert.Equal((expected, shown, null), (box.Value, Text(box).Text, box.Problem));
    });

    [Theory]
    [InlineData("en-US", 2, "1.000", "\"1.000\" could be read as 1000 or as 1. Type it without a thousands separator: 1000 or 1. The range is 0 to 1. Still in use: 0.25.")]
    [InlineData("pt-BR", 2, "1.000", "\"1.000\" could be read as 1000 or as 1. Type it without a thousands separator: 1000 or 1. The range is 0 to 1. Still in use: 0,25.")]
    [InlineData("en-US", 2, "1.5", "Type a number from 0 to 1. Still in use: 0.25.")]
    [InlineData("pt-BR", 2, "-0,1", "Type a number from 0 to 1. Still in use: 0,25.")]
    [InlineData("en-US", 2, "half", "Type a number from 0 to 1. Still in use: 0.25.")]
    [InlineData("en-US", 2, "", "Type a number from 0 to 1. Still in use: 0.25.")]
    [InlineData("en-US", 0, "0.5", "Type a whole number from 0 to 1. Still in use: 0.25.")]
    public void ATextTheBoxCannotTakeIsRefusedAloudAndTheValueStays(string culture, int decimals, string typed, string problem) => Under(culture, () =>
    {
        var box = new NumberBox { Maximum = 1, Decimals = decimals, Value = 0.25 };
        int changes = 0;
        box.ValueChanged += (_, _) => changes++;
        Text(box).Text = typed;
        Leave(box);
        Assert.Equal((0.25, typed, problem, 0), (box.Value, Text(box).Text, box.Problem, changes));
        Assert.Equal(Visibility.Visible, ((UIElement)box.FindName("ProblemEdge")).Visibility);

        box.Value = 0.25;   // the program shows its value again
        Assert.Equal((culture == "pt-BR" ? "0,25" : "0.25", null), (Text(box).Text, box.Problem));
    });

    [Theory]
    [InlineData("en-US")]
    [InlineData("pt-BR")]
    public void AnAmbiguousDecimalIsRefusedWithADecimalTheBoxAccepts(string culture) => Under(culture, () =>
    {
        var box = new NumberBox { Maximum = 100000, Decimals = 4, Value = 0.25 };
        int changes = 0;
        box.ValueChanged += (_, _) => changes++;
        Text(box).Text = "12.125";
        Leave(box);
        Assert.Equal(0.25, box.Value);
        Assert.Equal("12.125", Text(box).Text);
        Assert.Equal(0, changes);
        Assert.Contains("Type it without a thousands separator: 12125 or 12.1250.", box.Problem);
        Assert.DoesNotContain("or 12.125.", box.Problem);

        Text(box).Text = "12.1250";
        Leave(box);
        Assert.Equal(12.125, box.Value);
        Assert.Equal(1, changes);
        Assert.Null(box.Problem);
    });

    [Fact]
    public void OnlyABoxThatMayBeEmptyTakesNoNumber_AndAPercentageIsAShare() => Under("en-US", () =>
    {
        var zone = new NumberBox { Maximum = 1000, AllowEmpty = true, Value = 100 };
        Text(zone).Text = "";
        Assert.True(zone.Commit());
        Assert.Null(zone.Value);

        var share = new NumberBox { Maximum = 1, Percent = true, Value = 0.1 };
        Assert.Equal("10%", Text(share).Text);
        Text(share).Text = "15";
        Assert.True(share.Commit());
        Assert.Equal((0.15, "15%"), (share.Value, Text(share).Text));
        Text(share).Text = "150%";
        Assert.False(share.Commit());
        Assert.Equal((0.15, "Type a percentage from 0% to 100%. Still in use: 15%."), (share.Value, share.Problem));
    });

    [Fact]
    public void TypingCommitsOnce_EscapeBringsTheValueBack_AndStepsDoNotDrift() => Under("en-US", () =>
    {
        var source = new Weighted { Weight = 0 };
        var box = new NumberBox { Maximum = 5, Increment = 0.1, Decimals = 1, DataContext = source };
        box.SetBinding(NumberBox.ValueProperty, new Binding(nameof(Weighted.Weight)));
        using var host = new HiddenHost(box, 100, 30, 1.0);
        var changes = new List<(double? From, double? To, double Source)>();
        box.ValueChanged += (_, e) => changes.Add((e.OldValue, e.NewValue, source.Weight));   // the bound object has the number by then

        Press(box, Key.Up);
        Press(box, Key.Up);
        Press(box, Key.Up);
        Assert.Equal(new (double?, double?, double)[] { (0, 0.1, 0.1), (0.1, 0.2, 0.2), (0.2, 0.3, 0.3) }, changes);
        Press(box, Key.PageUp);
        Assert.Equal((1.3, 1.3), (box.Value, source.Weight));

        changes.Clear();
        foreach (string typing in new[] { "2", "2.", "2.5" })
            Text(box).Text = typing;
        Assert.Empty(changes);
        Press(box, Key.Enter);
        Leave(box);
        Assert.Equal((1.3, 2.5, 2.5), Assert.Single(changes));

        changes.Clear();
        Text(box).Text = "3";
        Press(box, Key.Escape);
        Leave(box);
        Text(box).Text = "4";
        Press(box, Key.Down);   // a step starts from the number typed, and is one change
        Assert.Equal((2.5, 3.9, 3.9), Assert.Single(changes));

        // The step after a text that cannot be taken tells so; the one after that goes on from the value.
        Text(box).Text = "40";
        Press(box, Key.Down);
        Assert.Equal((3.9, "40", "Type a number from 0 to 5. Still in use: 3.9."), (box.Value, Text(box).Text, box.Problem));
        Press(box, Key.Down);
        Assert.Equal((3.8, "3.8", null), (box.Value, Text(box).Text, box.Problem));
    });

    [Fact]
    public void SettingsWithABoxInErrorAreNotSaved()
    {
        using var messages = TestMessages.Start();
        Sta.Run(() =>
        {
            var page = new SettingsControl();
            Text((NumberBox)page.FindName("ProteinCutoffUpDown")).Text = "8oo";
            typeof(SettingsControl).GetMethod("SaveSettings_Click", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(page, [page, new RoutedEventArgs()]);
            Assert.Equal("", ((TextBlock)page.FindName("SaveStatusText")).Text);
        });
        Assert.Contains("Nothing was saved. Min. Proteins per Cell: Type a whole number from 0 to 99999. Still in use: 800.", Assert.Single(messages).Text);
    }

    private sealed class Weighted
    {
        public double Weight { get; set; }
    }
}
