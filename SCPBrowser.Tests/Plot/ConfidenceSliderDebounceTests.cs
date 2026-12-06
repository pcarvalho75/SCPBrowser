using System.Reflection;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Controls;
using SCPBrowser.Tests.Infrastructure;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// The Explorer's confidence slider applies (and saves) its threshold once per user gesture, not once per snapped
    /// tick crossed during a drag. Applies are counted through SelectionChangedForBioTessera, which every apply raises
    /// outside k-means mode. A commit is awaited by its result, never by a sleep that a busy machine could outlast; a
    /// sleep only checks that nothing happens while the thumb is held.
    /// </summary>
    [Collection(RunsAloneCollection.Name)] // it writes user settings; they are put back after it
    public class ConfidenceSliderDebounceTests
    {
        // Longer than the slider's quiet interval (250 ms), so a pending commit has fired when the wait ends.
        private static readonly TimeSpan PastQuietInterval = TimeSpan.FromMilliseconds(450);

        private sealed class Harness
        {
            public PeptideTicControl Control = null!;
            public Slider Slider = null!;
            public SliderDebouncer Debouncer = null!;
            public int Applies;

            /// <summary>True once a change has been applied and nothing waits to be applied.</summary>
            public bool Applied => Applies >= 1 && !Debouncer.IsPending;
        }

        /// <summary>Builds the Explorer with two predictions, moves the slider to 0 and waits until that has been applied.</summary>
        private static Harness CreateSettled()
        {
            var h = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
                slider.Value = 0.0;
                var debouncer = typeof(PeptideTicControl).GetFields(BindingFlags.Instance | BindingFlags.NonPublic)
                    .Where(f => f.FieldType == typeof(SliderDebouncer)).Select(f => f.GetValue(control)).OfType<SliderDebouncer>().Single();
                return new Harness { Control = control, Slider = slider, Debouncer = debouncer };
            });
            Eventually.Until(() => !h.Debouncer.IsPending, "the move to 0 to be applied");
            Sta.Run(() => h.Control.SelectionChangedForBioTessera += (_, _) => h.Applies++);
            return h;
        }

        private static void Settle()
        {
            Thread.Sleep(PastQuietInterval);
            Sta.WaitForIdle();
        }

        [Fact]
        public void DragAcrossTenTicks_AppliesTheThresholdOnce()
        {
            var h = CreateSettled();

            Sta.Run(() => h.Slider.RaiseEvent(new DragStartedEventArgs(0, 0)));
            for (int i = 1; i <= 10; i++)
            {
                int step = i;
                Sta.Run(() => h.Slider.Value = step * 0.05);
            }
            // The user pauses on the thumb without letting go, longer than the quiet interval: still nothing applied.
            Settle();
            Assert.Equal(0, Sta.Run(() => h.Applies));

            Sta.Run(() => h.Slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false)));
            Eventually.Until(() => h.Applied, "the drag to be applied");

            Assert.Equal(1, Sta.Run(() => h.Applies));
            Assert.Equal(0.5, Sta.Run(() => h.Slider.Value), 6);
        }

        [Fact]
        public void KeyboardSteps_AreCoalescedIntoOneApply()
        {
            var h = CreateSettled();

            // Five arrow-key steps, each a value change within the quiet interval of the one before. They are made in
            // one go on the UI thread, so a busy machine cannot stretch the gap between two of them past the interval.
            Sta.Run(() =>
            {
                for (int i = 1; i <= 5; i++)
                    h.Slider.Value = i * 0.05;
            });
            Eventually.Until(() => h.Applied, "the steps to be applied");

            // Once applied nothing is pending, so no second apply can follow.
            Assert.Equal(1, Sta.Run(() => h.Applies));
        }

        [Fact]
        public void ValueSetFromCode_IsAppliedAtOnce()
        {
            int applies = Sta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                int count = 0;
                control.SelectionChangedForBioTessera += (_, _) => count++;

                // The settings restore path sets the slider from code and applies the threshold itself; no debounce.
                control.ApplyConfidenceThresholdFromSettings();
                return count;
            });
            Assert.True(applies >= 1);
        }

        [Fact]
        public void Debouncer_DragWithoutAChange_CommitsNothing()
        {
            var (slider, debouncer, commits) = Sta.Run(() =>
            {
                var s = new Slider { Minimum = 0, Maximum = 1 };
                var counter = new int[1];
                var d = new SliderDebouncer(s, TimeSpan.FromMilliseconds(50), () => counter[0]++);
                s.RaiseEvent(new DragStartedEventArgs(0, 0));
                s.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                return (s, d, counter);
            });
            Settle();
            Assert.Equal(0, Sta.Run(() => commits[0]));

            Sta.Run(() =>
            {
                debouncer.Schedule();
                debouncer.Cancel();
            });
            Settle();
            Assert.Equal(0, Sta.Run(() => commits[0]));
            Assert.False(Sta.Run(() => debouncer.IsPending));
            GC.KeepAlive(slider);
        }

        private static Dictionary<string, CellTypePredictionResult> TwoPredictions()
        {
            CellTypePredictionResult Make(string top, string other, double confidence) => new()
            {
                TopCellType = top,
                Confidence = confidence,
                Scores = new Dictionary<string, CellTypeScore>
                {
                    [top] = new CellTypeScore(),
                    [other] = new CellTypeScore(),
                },
            };
            return new Dictionary<string, CellTypePredictionResult>
            {
                ["run_A"] = Make("TypeA", "TypeB", 0.9),
                ["run_B"] = Make("TypeB", "TypeA", 0.3),
            };
        }

        private static Dictionary<string, Color> TwoColours() => new()
        {
            ["TypeA"] = Colors.SteelBlue,
            ["TypeB"] = Colors.IndianRed,
        };
    }
}
