using System;
using System.Collections.Generic;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using SCPBrowser.Controls;
using Xunit;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Roadmap V14: the Explorer's confidence slider applies (and saves) its threshold once per user gesture, not once
    /// per snapped tick crossed during a drag.
    /// </summary>
    public class ConfidenceSliderDebounceTests
    {
        [Fact]
        public void DragAcrossTenTicks_AppliesTheThresholdOnce()
        {
            PlotSta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
                slider.Value = 0.0;
                PlotSta.Drain(TimeSpan.FromMilliseconds(400));

                int applies = 0;
                control.SelectionChangedForBioTessera += (_, _) => applies++;

                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                for (int i = 1; i <= 10; i++)
                {
                    slider.Value = i * 0.05;
                    PlotSta.Drain(TimeSpan.FromMilliseconds(30));
                }
                // The user pauses on the thumb without letting go: still nothing applied.
                PlotSta.Drain(TimeSpan.FromMilliseconds(400));
                Assert.Equal(0, applies);

                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                PlotSta.Drain(TimeSpan.FromMilliseconds(400));

                Assert.Equal(1, applies);
                Assert.Equal(0.5, slider.Value, 6);
            });
        }

        [Fact]
        public void KeyboardSteps_AreCoalescedIntoOneApply()
        {
            PlotSta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
                slider.Value = 0.0;
                PlotSta.Drain(TimeSpan.FromMilliseconds(400));

                int applies = 0;
                control.SelectionChangedForBioTessera += (_, _) => applies++;

                for (int i = 1; i <= 5; i++)
                {
                    slider.Value = i * 0.05;
                    PlotSta.Drain(TimeSpan.FromMilliseconds(20));
                }
                PlotSta.Drain(TimeSpan.FromMilliseconds(600));

                Assert.Equal(1, applies);
            });
        }

        [Fact]
        public void ValueSetFromCode_IsAppliedAtOnce()
        {
            PlotSta.Run(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());

                int applies = 0;
                control.SelectionChangedForBioTessera += (_, _) => applies++;

                // The settings restore path sets the slider from code and applies the threshold itself; no debounce.
                control.ApplyConfidenceThresholdFromSettings();
                Assert.True(applies >= 1);
            });
        }

        [Fact]
        public void Debouncer_DragWithoutAChange_CommitsNothing()
        {
            PlotSta.Run(() =>
            {
                var slider = new Slider { Minimum = 0, Maximum = 1 };
                int commits = 0;
                var debouncer = new SliderDebouncer(slider, TimeSpan.FromMilliseconds(50), () => commits++);

                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                PlotSta.Drain(TimeSpan.FromMilliseconds(150));
                Assert.Equal(0, commits);

                debouncer.Schedule();
                debouncer.Cancel();
                PlotSta.Drain(TimeSpan.FromMilliseconds(150));
                Assert.Equal(0, commits);
                Assert.False(debouncer.IsPending);
            });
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
