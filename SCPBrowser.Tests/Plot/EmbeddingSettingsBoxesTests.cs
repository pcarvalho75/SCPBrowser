using System.Globalization;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using SCPBrowser.Models;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The boxes of the Explorer's dimensionality reduction popup: a decimal is read with a comma or a point under any
    /// culture, by the program's typed-number rule, and after Apply or Refresh every box shows the value in force, so a
    /// text that was refused never looks accepted. The popup is never opened; its boxes and buttons are used in place.
    /// </summary>
    public class EmbeddingSettingsBoxesTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

        /// <summary>Types the texts into the boxes under a culture and clicks a button of the popup; the settings then in force and what the boxes show.</summary>
        private static (DimensionReductionSettings InForce, Dictionary<string, string> Shown) Type(string culture, string button, params (string Box, string Text)[] typed) => Sta.Run(() =>
        {
            var saved = CultureInfo.CurrentCulture;
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            try
            {
                var control = new PeptideTicControl();
                foreach (var (box, text) in typed)
                    ((TextBox)control.FindName(box)).Text = text;
                var popup = (Popup)control.FindName("DimRedSettingsPopup");
                Descendants(popup.Child).OfType<Button>().Single(b => b.Content as string == button)
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                var inForce = (DimensionReductionSettings)typeof(PeptideTicControl).GetField("_dimRedSettings", Private)!.GetValue(control)!;
                return (inForce, typed.ToDictionary(t => t.Box, t => ((TextBox)control.FindName(t.Box)).Text));
            }
            finally { CultureInfo.CurrentCulture = saved; }
        });

        private static IEnumerable<DependencyObject> Descendants(DependencyObject root) =>
            LogicalTreeHelper.GetChildren(root).OfType<DependencyObject>().SelectMany(child => Descendants(child).Prepend(child));

        [Theory]
        [InlineData("pt-BR", "Apply")]
        [InlineData("en-US", "Apply")]
        [InlineData("pt-BR", "Refresh")]
        public void ADecimalCommaIsReadAsADecimal(string culture, string button)
        {
            var (inForce, shown) = Type(culture, button, ("ClipMaxTextBox", "3,5"), ("UmapMinDistTextBox", "0,5"), ("UmapSpreadTextBox", "1,5"), ("MinDetectionTextBox", "12,5"));

            Assert.Equal((3.5, 0.5, 1.5, 0.125), (inForce.ClipMaxValue, inForce.UmapMinDist, inForce.UmapSpread, inForce.MinDetectionRate));
            Assert.Equal(new[] { "3.5", "0.5", "1.5", "12.5" }, shown.Values);
        }

        [Theory]
        [InlineData("pt-BR")]
        [InlineData("en-US")]
        public void ADecimalPointIsReadAsADecimal(string culture)
        {
            var (inForce, _) = Type(culture, "Apply", ("ClipMaxTextBox", "3.5"), ("UmapMinDistTextBox", "0.5"), ("UmapSpreadTextBox", "1.5"), ("MinDetectionTextBox", "12.5"));

            Assert.Equal((3.5, 0.5, 1.5, 0.125), (inForce.ClipMaxValue, inForce.UmapMinDist, inForce.UmapSpread, inForce.MinDetectionRate));
        }

        [Theory]
        [InlineData("Apply")]
        [InlineData("Refresh")]
        public void ARefusedTextGoesBackToTheValueInForce_InEveryBox(string button)
        {
            string[] boxes =
            [
                "ClipMaxTextBox", "UmapMinDistTextBox", "UmapSpreadTextBox", "MinDetectionTextBox", "PcaComponentsTextBox", "PcsForUmapTextBox",
                "UmapNeighborsTextBox", "UmapSeedTextBox", "SmoothingKTextBox", "SmoothingStepsTextBox", "HvpCountTextBox",
            ];

            var (inForce, shown) = Type("pt-BR", button, boxes.Select((box, i) => (box, i % 3 == 0 ? "abc" : i % 3 == 1 ? "" : "1.000")).ToArray());

            Assert.False(inForce.DiffersFrom(DimensionReductionSettings.CreateDefaults()));
            Assert.Equal(new[] { "10", "0.1", "1", "0", "30", "20", "15", "42", "0", "1", "500" }, shown.Values);
        }

        [Fact]
        public void AValueOutOfRangeIsShownAsItIsApplied()
        {
            var (inForce, shown) = Type("en-US", "Apply", ("PcaComponentsTextBox", "500"), ("UmapMinDistTextBox", "3"), ("SmoothingStepsTextBox", "9"));

            Assert.Equal((100, 0.99, 5), (inForce.NumPcaComponents, inForce.UmapMinDist, inForce.SmoothingSteps));
            Assert.Equal(new[] { "100", "0.99", "5" }, shown.Values);
        }

        [Fact]
        public void AnAppliedValueIsShownInFull_SoThatTheNextApplyKeepsIt()
        {
            var (inForce, shown) = Type("en-US", "Apply", ("UmapMinDistTextBox", "0.0625"), ("UmapSpreadTextBox", "0.9375"), ("MinDetectionTextBox", "7.25"));

            Assert.Equal((0.0625, 0.9375), (inForce.UmapMinDist, inForce.UmapSpread));
            Assert.Equal(new[] { "0.0625", "0.9375", "7.25" }, shown.Values);
        }

        [Theory]
        [InlineData("UmapMinDistTextBox", ",", true)]
        [InlineData("ClipMaxTextBox", ".", true)]
        [InlineData("MinDetectionTextBox", "5", true)]
        [InlineData("UmapSpreadTextBox", "a", false)]
        [InlineData("UmapSpreadTextBox", "", true)]
        [InlineData("PcaComponentsTextBox", "5", true)]
        [InlineData("PcaComponentsTextBox", ",", false)]
        [InlineData("UmapSeedTextBox", ".", false)]
        public void ADecimalBoxTakesBothSeparators_AWholeNumberBoxNone(string box, string key, bool taken)
        {
            bool handled = Sta.Run(() =>
            {
                var target = (TextBox)new PeptideTicControl().FindName(box);
                var args = new TextCompositionEventArgs(InputManager.Current.PrimaryKeyboardDevice, new TextComposition(InputManager.Current, target, key))
                {
                    RoutedEvent = TextCompositionManager.PreviewTextInputEvent,
                };
                target.RaiseEvent(args);
                return args.Handled;
            });

            Assert.Equal(taken, !handled);
        }

        [Fact]
        public void DismissingThePopupPutsTheValueInForceBack()
        {
            string shown = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var box = (TextBox)control.FindName("UmapMinDistTextBox");
                box.Text = "0,5";
                var popup = (Popup)control.FindName("DimRedSettingsPopup");
                typeof(Popup).GetMethod("OnClosed", Private)!.Invoke(popup, [EventArgs.Empty]);
                return box.Text;
            });

            Assert.Equal("0.1", shown);
        }
    }
}
