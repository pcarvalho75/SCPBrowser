using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace SCPBrowser.Tests.Plot
{
    /// <summary>
    /// Runs WPF test bodies on a fresh STA thread, one body at a time: loading XAML (InitializeComponent) on two threads
    /// at once fails inside WPF's resource package. The Explorer's XAML takes two toolbar styles from the application
    /// resources, so a bare Application carrying stand-ins for them is created once per process.
    /// </summary>
    internal static class PlotSta
    {
        private static readonly object AppLock = new();
        private static readonly object RunLock = new();

        public static void Run(Action body)
        {
            lock (RunLock)
                RunAlone(body);
        }

        private static void RunAlone(Action body)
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

        /// <summary>Runs the dispatcher of the current thread for the given time, so timers and queued work fire.</summary>
        public static void Drain(TimeSpan duration)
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
