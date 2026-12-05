using System;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace SCPBrowser.Controls
{
    /// <summary>
    /// Turns the stream of ValueChanged events of a slider into one commit per user gesture. While the thumb is being
    /// dragged nothing is committed, and the last value is committed once when the drag ends; any other change
    /// (arrow keys, a click on the track) is committed after the slider has been quiet for the given interval.
    /// The owner calls <see cref="Schedule"/> from its ValueChanged handler for changes the user made, and
    /// <see cref="Cancel"/> when it sets the value from code and applies it itself.
    /// </summary>
    public sealed class SliderDebouncer
    {
        private readonly DispatcherTimer _timer;
        private readonly Action _commit;
        private bool _dragging;
        private bool _pending;

        public SliderDebouncer(Slider slider, TimeSpan quietInterval, Action commit)
        {
            ArgumentNullException.ThrowIfNull(slider);
            _commit = commit ?? throw new ArgumentNullException(nameof(commit));

            _timer = new DispatcherTimer(DispatcherPriority.Normal, slider.Dispatcher) { Interval = quietInterval };
            _timer.Tick += (_, _) => Flush();

            // handledEventsToo: the thumb's drag events must reach us whatever a template or the slider does with them.
            slider.AddHandler(Thumb.DragStartedEvent, new DragStartedEventHandler((_, _) =>
            {
                _dragging = true;
                _timer.Stop();
            }), true);
            slider.AddHandler(Thumb.DragCompletedEvent, new DragCompletedEventHandler((_, _) =>
            {
                _dragging = false;
                Flush();
            }), true);
        }

        /// <summary>True while a change is waiting to be committed.</summary>
        public bool IsPending => _pending;

        /// <summary>Records a change made by the user; it is committed at the end of the drag or after the quiet interval.</summary>
        public void Schedule()
        {
            _pending = true;
            _timer.Stop();
            if (!_dragging)
                _timer.Start();
        }

        /// <summary>Drops a change that has not been committed yet.</summary>
        public void Cancel()
        {
            _pending = false;
            _timer.Stop();
        }

        /// <summary>Commits a waiting change now; does nothing when none is waiting.</summary>
        public void Flush()
        {
            _timer.Stop();
            if (!_pending)
                return;
            _pending = false;
            _commit();
        }
    }
}
