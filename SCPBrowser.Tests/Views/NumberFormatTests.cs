using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Markup;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Views;

/// <summary>
/// The numbers formatted in XAML follow the number format of Windows, as those formatted in code do, so one row never
/// writes 1234 and 1.234 the same way.
/// </summary>
public class NumberFormatTests
{
    private static MethodInfo? LanguageOf => typeof(App).GetMethod("LanguageOf", BindingFlags.Static | BindingFlags.NonPublic);

    /// <summary>The application, once made, has set the language of every element, and it is that of Windows.</summary>
    [Fact]
    public void TheApplicationSetsTheNumberFormatOfItsBindings()
    {
        var (elementSet, textSet, language) = Sta.Run(() => (
            !ReferenceEquals(FrameworkElement.LanguageProperty.GetMetadata(typeof(FrameworkElement)), FrameworkElement.LanguageProperty.DefaultMetadata),
            FrameworkContentElement.LanguageProperty.GetMetadata(typeof(Run)).DefaultValue,
            new FrameworkElement().Language));

        Assert.True(elementSet, "WPF formats the numbers of a binding as in the United States whatever Windows says");
        Assert.Equal(language, textSet);
        Assert.Equal(CultureInfo.GetCultureInfo(CultureInfo.CurrentCulture.Name), language.GetSpecificCulture());
    }

    [Theory]
    [InlineData("pt-BR", "1.234", "2.345", "1,23%", "1,234")]
    [InlineData("en-US", "1,234", "2,345", "1.23%", "1.234")]
    public void ARowOfSelectedPointsUsesOneNumberFormat(string culture, string peptides, string proteins, string contaminants, string score)
    {
        var texts = Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                var grid = new SelectedPointsGridControl();
                if (LanguageOf?.Invoke(null, [CultureInfo.CurrentCulture]) is XmlLanguage language)   // what the application sets under this Windows
                    grid.Language = language;
                grid.UpdateGrid([new SelectedPointData
                {
                    RunName = "run1", PeptideCount = 1234, ProteinCount = 2345, TicValue = 1.5e8, ContaminantRatio = 0.0123,
                    ContaminantRatioPercent = $"{1.23:F2}%", Score = 1.234, CompositeScore = $"{1.234:F3}",
                }]);
                grid.Measure(new Size(1200, 300));
                grid.Arrange(new Rect(0, 0, 1200, 300));
                grid.UpdateLayout();
                return ScreenText.Of(grid);
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });

        foreach (string expected in new[] { peptides, proteins, contaminants, score })
            Assert.Contains(expected, texts);
    }

    /// <summary>A language WPF cannot take a number format from leaves its own default.</summary>
    [Fact]
    public void AnInvariantWindowsKeepsTheDefault() =>
        Assert.Equal("en-us", ((XmlLanguage)LanguageOf!.Invoke(null, [CultureInfo.InvariantCulture])!).IetfLanguageTag);
}
