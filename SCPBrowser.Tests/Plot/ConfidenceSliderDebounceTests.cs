using System;
using System.Collections.Generic;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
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
            RunOnSta(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
                slider.Value = 0.0;
                DrainDispatcher(TimeSpan.FromMilliseconds(400));

                int applies = 0;
                control.SelectionChangedForBioTessera += (_, _) => applies++;

                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                for (int i = 1; i <= 10; i++)
                {
                    slider.Value = i * 0.05;
                    DrainDispatcher(TimeSpan.FromMilliseconds(30));
                }
                // The user pauses on the thumb without letting go: still nothing applied.
                DrainDispatcher(TimeSpan.FromMilliseconds(400));
                Assert.Equal(0, applies);

                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                DrainDispatcher(TimeSpan.FromMilliseconds(400));

                Assert.Equal(1, applies);
                Assert.Equal(0.5, slider.Value, 6);
            });
        }

        [Fact]
        public void KeyboardSteps_AreCoalescedIntoOneApply()
        {
            RunOnSta(() =>
            {
                var control = new PeptideTicControl();
                control.SetCellTypePredictions(TwoPredictions(), TwoColours());
                var slider = (Slider)control.FindName("ConfidenceThresholdSlider");
                slider.Value = 0.0;
                DrainDispatcher(TimeSpan.FromMilliseconds(400));

                int applies = 0;
                control.SelectionChangedForBioTessera += (_, _) => applies++;

                for (int i = 1; i <= 5; i++)
                {
                    slider.Value = i * 0.05;
                    DrainDispatcher(TimeSpan.FromMilliseconds(20));
                }
                DrainDispatcher(TimeSpan.FromMilliseconds(600));

                Assert.Equal(1, applies);
            });
        }

        [Fact]
        public void ValueSetFromCode_IsAppliedAtOnce()
        {
            RunOnSta(() =>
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
            RunOnSta(() =>
            {
                var slider = new Slider { Minimum = 0, Maximum = 1 };
                int commits = 0;
                var debouncer = new SliderDebouncer(slider, TimeSpan.FromMilliseconds(50), () => commits++);

                slider.RaiseEvent(new DragStartedEventArgs(0, 0));
                slider.RaiseEvent(new DragCompletedEventArgs(0, 0, false));
                DrainDispatcher(TimeSpan.FromMilliseconds(150));
                Assert.Equal(0, commits);

                debouncer.Schedule();
                debouncer.Cancel();
                DrainDispatcher(TimeSpan.FromMilliseconds(150));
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

        /// <summary>Runs the dispatcher of the current thread for the given time, so timers and queued work fire.</summary>
        private static void DrainDispatcher(TimeSpan duration)
        {
            var frame = new DispatcherFrame();
            var stop = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
            stop.Tick += (_, _) =>
            {
                stop.Stop();
                frame.Continue = false;
            };
            stop.Start();
            Dispatcher.PushFrame(frame);
        }

        /// <summary>
        /// Runs a test body on a fresh STA thread. The Explorer's XAML takes two toolbar styles from the application
        /// resources, so a bare Application carrying stand-ins for them is created once per process.
        /// </summary>
        private static void RunOnSta(Action body)
        {
            ExceptionDispatchInfo failure = null;
            var thread = new Thread(() =>
            {
                try
                {
                    EnsureApplicationResources();
                    body();
                }
                catch (Exception ex)
                {
                    failure = ExceptionDispatchInfo.Capture(ex);
                }
                finally
                {
                    Dispatcher.CurrentDispatcher.InvokeShutdown();
                }
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
            thread.Join();
            failure?.Throw();
        }

        private static readonly object AppLock = new();

        private static void EnsureApplicationResources()
        {
            lock (AppLock)
            {
                if (Application.Current != null)
                    return;
                var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                var comboStyle = new Style(typeof(ComboBox));
                var itemStyle = new Style(typeof(ComboBoxItem));
                comboStyle.Seal();
                itemStyle.Seal();
                app.Resources["ToolbarComboBox"] = comboStyle;
                app.Resources["ToolbarComboBoxItem"] = itemStyle;
            }
        }
    }
}
