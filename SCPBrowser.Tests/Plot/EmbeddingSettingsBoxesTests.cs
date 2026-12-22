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

        /// <summary>
        /// A text that is no number stops Apply: the card says which box and why, nothing is applied, and the other boxes stay
        /// as typed. In the card, for a message box would close it.
        /// </summary>
        [Theory]
        [InlineData("UmapMinDistTextBox", "0,3x", "Min dist", "0.1")]
        [InlineData("PcaComponentsTextBox", "", "Components", "30")]
        [InlineData("UmapNeighborsTextBox", "1.000", "Neighbors", "15")]
        [InlineData("SmoothingKTextBox", "99999999999", "kNN smoothing", "0")]
        public void ATextThatIsNoNumberStopsApplyWithAMessage(string box, string text, string name, string back)
        {
            using var messages = TestMessages.Start();
            var (inForce, shown, said, after) = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                TextBox Box(string of) => (TextBox)control.FindName(of);
                void Apply() => Descendants(((Popup)control.FindName("DimRedSettingsPopup")).Child).OfType<Button>().Single(b => b.Content as string == "Apply")
                    .RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                DimensionReductionSettings InForce() => (DimensionReductionSettings)typeof(PeptideTicControl).GetField("_dimRedSettings", Private)!.GetValue(control)!;
                string Said() => control.FindName("SettingsProblemText") is TextBlock { Visibility: Visibility.Visible } problem ? problem.Text : "";

                Box(box).Text = text;
                Box("UmapSeedTextBox").Text = "7";
                Apply();
                var first = (InForce(), (Box(box).Text, Box("UmapSeedTextBox").Text), Said());
                if (box == "UmapMinDistTextBox")
                {
                    var card = (FrameworkElement)((Popup)control.FindName("DimRedSettingsPopup")).Child;
                    card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                    card.Arrange(new Rect(card.DesiredSize));
                    card.UpdateLayout();
                    Renders.Save(card, "settings_card_refused", card.DesiredSize.Width, card.DesiredSize.Height);
                }
                Apply();   // the values shown are all numbers now
                return (first.Item1, first.Item2, first.Item3, (InForce().UmapSeed, Said()));
            });

            Assert.False(inForce.DiffersFrom(DimensionReductionSettings.CreateDefaults()));
            Assert.StartsWith("Nothing was applied", said);
            Assert.Contains(name, said);
            Assert.Contains(text.Length == 0 ? "empty" : $"\"{text}\"", said);
            Assert.Equal((back, "7"), shown);
            Assert.Equal((7, ""), after);
            Assert.Empty(messages);
        }

        [Fact]
        public void TheProteinCountCanBeTypedBeforeAProjectIsOpen()
        {
            string shown = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                var box = (TextBox)control.FindName("HvpCountTextBox");
                box.Text = "";
                typeof(PeptideTicControl).GetMethod("HvpCountUp_Click", Private)!.Invoke(control, [control, new RoutedEventArgs()]);
                return box.Text;
            });
            Assert.Equal("550", shown);
        }

        [Fact]
        public void AValueOutOfRangeIsSaid()
        {
            using var messages = TestMessages.Start();
            var (inForce, _) = Type("en-US", "Apply", ("UmapNeighborsTextBox", "500"), ("MinDetectionTextBox", "120"), ("PcsForUmapTextBox", "60"), ("UmapMinDistTextBox", "3"));

            Assert.Equal((200, 0.99, 30, 0.99), (inForce.UmapNeighbors, inForce.MinDetectionRate, inForce.NumPcsForUmap, inForce.UmapMinDist));
            string text = Assert.Single(messages).Text;
            Assert.Contains("Neighbors: 200 (2 to 200)", text);
            Assert.Contains("Min detection: 99 (0 to 99)", text);
            Assert.Contains("PCs for UMAP: 30 (no more than Components)", text);
            Assert.Contains("Min dist: 0.99 (below Spread)", text);
        }

        [Fact]
        public void ValuesInRangeAreAppliedWithoutAMessage()
        {
            using var messages = TestMessages.Start();
            Type("en-US", "Apply", ("UmapNeighborsTextBox", "200"), ("ClipMaxTextBox", "300"), ("UmapMinDistTextBox", "0"));
            Assert.Empty(messages);
        }

        /// <summary>Each box's tooltip gives the range Apply uses and the default.</summary>
        [Theory]
        [InlineData("ClipMaxTextBox", "1 or more", "10")]
        [InlineData("PcaComponentsTextBox", "2 to 100", "30")]
        [InlineData("PcsForUmapTextBox", "2 to 100", "20")]
        [InlineData("UmapNeighborsTextBox", "2 to 200", "15")]
        [InlineData("UmapSeedTextBox", "0 or more", "42")]
        [InlineData("UmapSpreadTextBox", "0.1 to 10", "1")]
        [InlineData("UmapMinDistTextBox", "0 or more", "0.1")]
        [InlineData("MinDetectionTextBox", "0 to 99", "0")]
        [InlineData("SmoothingKTextBox", "0 to 200", "0")]
        [InlineData("SmoothingStepsTextBox", "1 to 5", "1")]
        [InlineData("HvpCountTextBox", "10 to 5000", "500")]
        public void TheTooltipGivesTheRangeInUse(string box, string range, string standard)
        {
            string tip = Sta.Run(() => (string)((TextBox)new PeptideTicControl().FindName(box)).ToolTip);
            Assert.EndsWith($"Range: {range}. Default: {standard}.", tip);
            Assert.Equal(tip.IndexOf("Range", StringComparison.Ordinal), tip.LastIndexOf("Range", StringComparison.Ordinal));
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
