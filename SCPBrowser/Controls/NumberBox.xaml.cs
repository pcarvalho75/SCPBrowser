using System;
using System.Globalization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using SCPBrowser.Services;

namespace SCPBrowser.Controls
{
    /// <summary>
    /// The program's box for a number, with arrows. What is typed is read by <see cref="TypedNumber"/> and becomes the
    /// value on Enter, on leaving the box or on a step, never while typing; Escape brings the value back. A text the box
    /// cannot take changes nothing: the box gets a red edge and a sentence with the numbers it takes, and keeps its
    /// value until the text is corrected.
    /// </summary>
    public partial class NumberBox : UserControl
    {
        private const string Infinity = "\u221E";

        public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double?), typeof(NumberBox),
            new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged,
                (d, value) => value is double number ? ((NumberBox)d).Limit(number) : null));

        public static readonly DependencyProperty MinimumProperty = DependencyProperty.Register(nameof(Minimum), typeof(double), typeof(NumberBox),
            new PropertyMetadata(0.0, OnLimitChanged));

        public static readonly DependencyProperty MaximumProperty = DependencyProperty.Register(nameof(Maximum), typeof(double), typeof(NumberBox),
            new PropertyMetadata(100.0, OnLimitChanged));

        public static readonly DependencyProperty IncrementProperty = DependencyProperty.Register(nameof(Increment), typeof(double), typeof(NumberBox),
            new PropertyMetadata(1.0));

        private int _decimals;
        private bool _percent;
        private bool _showInfinityAtMax;

        /// <summary>The text the box gave the value; any other text was typed and is not the value yet.</summary>
        private string _shown = "";

        private Notice? _notice;
        private int _wheel;

        /// <summary>Raised once for every change of <see cref="Value"/>, by the user or by code.</summary>
        public event RoutedPropertyChangedEventHandler<double?>? ValueChanged;

        public NumberBox()
        {
            InitializeComponent();
            MakeRoomForButtons();
            IsVisibleChanged += (_, _) => ShowNotice();
        }

        /// <summary>
        /// The number in force, always within the limits; null when the box is empty. Setting it, also to the number it
        /// is, replaces a text being typed.
        /// </summary>
        public double? Value
        {
            get => (double?)GetValue(ValueProperty);
            set
            {
                SetValue(ValueProperty, value);
                ShowValue();
            }
        }

        public double Minimum
        {
            get => (double)GetValue(MinimumProperty);
            set => SetValue(MinimumProperty, value);
        }

        public double Maximum
        {
            get => (double)GetValue(MaximumProperty);
            set => SetValue(MaximumProperty, value);
        }

        /// <summary>One step of the arrows, the Up and Down keys and the mouse wheel; Page Up and Page Down make ten.</summary>
        public double Increment
        {
            get => (double)GetValue(IncrementProperty);
            set => SetValue(IncrementProperty, value);
        }

        /// <summary>
        /// The decimals every number is shown with; a number that has more shows them. With 0 the box takes whole numbers
        /// only, except as a <see cref="Percent"/>.
        /// </summary>
        public int Decimals
        {
            get => _decimals;
            set
            {
                _decimals = value;
                ShowValue();
            }
        }

        /// <summary>Whether the value is a share, shown and typed as a percentage: 0.1 is 10%.</summary>
        public bool Percent
        {
            get => _percent;
            set
            {
                _percent = value;
                ShowValue();
            }
        }

        /// <summary>Whether the user may leave the box empty.</summary>
        public bool AllowEmpty { get; set; }

        /// <summary>Whether the maximum means no limit and is shown as the infinity sign.</summary>
        public bool ShowInfinityAtMax
        {
            get => _showInfinityAtMax;
            set
            {
                _showInfinityAtMax = value;
                ShowValue();
            }
        }

        /// <summary>When set, the first step down from the maximum goes to this value, and a step up past it to the maximum.</summary>
        public double? SnapDownValue { get; set; }

        /// <summary>A caption above the box, which is also its name for screen readers.</summary>
        public string Label
        {
            get => LabelText.Text;
            set
            {
                LabelText.Text = value;
                LabelText.Visibility = Visibility.Visible;
                AutomationProperties.SetName(this, value);
            }
        }

        /// <summary>The style of the text, where it is not that of the text boxes around it.</summary>
        public Style InputStyle
        {
            get => ValueTextBox.Style;
            set
            {
                ValueTextBox.Style = value;
                MakeRoomForButtons();
            }
        }

        /// <summary>Why the box cannot take the text in it, with the numbers it takes; null when it can.</summary>
        public string? Problem { get; private set; }

        /// <summary>
        /// Makes the text the value, as Enter and leaving the box do. False when the box cannot take it: the value stays,
        /// and <see cref="Problem"/> tells why.
        /// </summary>
        public bool Commit()
        {
            bool read = TryRead(out double? typed, out string? problem);
            if (read)
                Take(typed);
            else
                ShowProblem(problem);
            return read;
        }

        private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            var box = (NumberBox)d;
            box.ShowValue();
            box.ValueChanged?.Invoke(box, new RoutedPropertyChangedEventArgs<double?>((double?)e.OldValue, (double?)e.NewValue));
        }

        private static void OnLimitChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
        {
            d.CoerceValue(ValueProperty);
            ((NumberBox)d).ShowValue();   // the infinity sign follows the maximum
        }

        private double Limit(double number) => Math.Max(Minimum, Math.Min(Maximum, number));

        private void Take(double? number)
        {
            SetCurrentValue(ValueProperty, number);   // leaves a binding in place
            ShowValue();
        }

        private void ShowValue()
        {
            ShowProblem(null);
            ValueTextBox.Text = _shown = Value is double number ? TextOf(number) : "";
        }

        private string TextOf(double number) => ShowInfinityAtMax && number >= Maximum ? Infinity : TextOf(number, Decimals);

        private string TextOf(double number, int decimals)
        {
            string format = "0." + new string('0', decimals) + new string('#', 10 - decimals);
            return Percent
                ? ((decimal)number * 100).ToString(format, CultureInfo.CurrentCulture) + "%"
                : ((decimal)number).ToString(format, CultureInfo.CurrentCulture);
        }

        private bool TryRead(out double? value, out string? problem)
        {
            string text = ValueTextBox.Text.Trim();
            value = Value;
            problem = null;
            if (text == _shown)
                return true;   // nothing was typed
            if (text.Length == 0 && AllowEmpty)
            {
                value = null;
                return true;
            }
            if (ShowInfinityAtMax && text == Infinity)
            {
                value = Maximum;
                return true;
            }

            // Far outside the limits, no decimal can hold the number.
            if (TypedNumber.TryRead(Percent ? text.TrimEnd('%') : text, CultureInfo.CurrentCulture, out double typed, out string? unclear) && Math.Abs(typed) < 1e12)
            {
                if (Percent)
                    typed = (double)((decimal)typed / 100);
                if (typed >= Minimum && typed <= Maximum && (Decimals > 0 || Percent || typed == Math.Floor(typed)))
                {
                    value = typed;
                    return true;
                }
            }

            string range = $"{TextOf(Minimum, 0)} to {TextOf(Maximum, 0)}{(ShowInfinityAtMax ? " (no limit)" : "")}";
            string kind = Percent ? "a percentage" : Decimals > 0 ? "a number" : "a whole number";
            problem = unclear != null ? $"{unclear} The range is {range}." : $"Type {kind} from {range}{(AllowEmpty ? ", or leave the box empty" : "")}.";
            if (Value is double kept)
                problem += $" Still in use: {TextOf(kept)}.";
            return false;
        }

        private void Step(int steps)
        {
            if (!TryRead(out double? from, out string? problem))
            {
                // The typed text is not dropped unseen: the first step tells what is wrong with it, the next goes on from the value.
                if (Problem == null)
                {
                    ShowProblem(problem);
                    return;
                }
                from = Value;
            }
            Take(Limit(Next(from, steps)));
        }

        private double Next(double? from, int steps)
        {
            if (from is not double start)
                return 0;
            if (SnapDownValue is double snap)
            {
                if (steps < 0 && start >= Maximum)
                    return snap;
                if (steps > 0 && start + steps * Increment > snap)
                    return Maximum;
            }
            return (double)((decimal)start + steps * (decimal)Increment);   // as decimals, so that 0.1 three times is 0.3
        }

        private void UpButton_Click(object sender, RoutedEventArgs e)
        {
            ValueTextBox.Focus();
            Step(1);
        }

        private void DownButton_Click(object sender, RoutedEventArgs e)
        {
            ValueTextBox.Focus();
            Step(-1);
        }

        private void ValueTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
        {
            switch (e.Key)
            {
                case Key.Enter:
                    Commit();
                    break;
                case Key.Escape when ValueTextBox.Text != _shown:
                    ShowValue();
                    break;
                case Key.Up:
                    Step(1);
                    break;
                case Key.Down:
                    Step(-1);
                    break;
                case Key.PageUp:
                    Step(10);
                    break;
                case Key.PageDown:
                    Step(-10);
                    break;
                default:
                    return;
            }
            ValueTextBox.SelectAll();
            e.Handled = true;
        }

        /// <summary>The wheel changes the number only while the box has the focus; otherwise it scrolls the page.</summary>
        protected override void OnPreviewMouseWheel(MouseWheelEventArgs e)
        {
            base.OnPreviewMouseWheel(e);
            if (!ValueTextBox.IsKeyboardFocused)
                return;
            // A touchpad sends a notch in many small parts.
            _wheel += e.Delta;
            int notches = _wheel / Mouse.MouseWheelDeltaForOneLine;
            _wheel -= notches * Mouse.MouseWheelDeltaForOneLine;
            if (notches != 0)
                Step(notches);
            e.Handled = true;
        }

        /// <summary>The click that enters the box selects its text, as the Tab key does, so that typing replaces it.</summary>
        private void ValueTextBox_PreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (ValueTextBox.IsKeyboardFocused)
                return;
            ValueTextBox.Focus();
            e.Handled = true;
        }

        private void ValueTextBox_GotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            _wheel = 0;
            ValueTextBox.SelectAll();
        }

        private void ValueTextBox_LostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
        {
            // The box's own Cut, Copy and Paste menu does not leave it.
            var menu = e.NewFocus as ContextMenu ?? (e.NewFocus as FrameworkElement)?.Parent as ContextMenu;
            if (menu?.PlacementTarget != ValueTextBox)
                Commit();
        }

        /// <summary>While a problem is shown, it follows the correction being typed.</summary>
        private void ValueTextBox_TextChanged(object sender, TextChangedEventArgs e)
        {
            if (Problem == null)
                return;
            TryRead(out _, out string? problem);
            ShowProblem(problem);
        }

        /// <summary>Keeps the text clear of the arrows, which lie over the right end of the text box, whatever its style.</summary>
        private void MakeRoomForButtons()
        {
            ValueTextBox.ClearValue(PaddingProperty);
            Thickness own = ValueTextBox.Padding;
            ValueTextBox.Padding = new Thickness(own.Left, own.Top, 2, own.Bottom);
            ValueTextBox.ApplyTemplate();
            if (ValueTextBox.Template?.FindName("PART_ContentHost", ValueTextBox) is FrameworkElement text)
                text.Margin = new Thickness(0, text.Margin.Top, StepButtons.Width + StepButtons.Margin.Right, text.Margin.Bottom);
        }

        private void ShowProblem(string? problem)
        {
            if (problem == Problem)
                return;
            Problem = problem;
            ProblemEdge.Visibility = problem != null ? Visibility.Visible : Visibility.Collapsed;
            if (VisualTreeHelper.GetChildrenCount(ValueTextBox) > 0 && VisualTreeHelper.GetChild(ValueTextBox, 0) is Border edge)
                ProblemEdge.CornerRadius = edge.CornerRadius;
            AutomationProperties.SetHelpText(ValueTextBox, problem ?? "");
            ShowNotice();
        }

        /// <summary>Puts the problem beside the box, over the page, while both are on screen.</summary>
        private void ShowNotice()
        {
            if (_notice != null)
                (VisualTreeHelper.GetParent(_notice) as AdornerLayer)?.Remove(_notice);
            _notice = null;
            if (Problem == null || !IsVisible || AdornerLayer.GetAdornerLayer(this) is not AdornerLayer layer)
                return;
            _notice = new Notice(this, Problem);
            layer.Add(_notice);
        }

        /// <summary>The sentence under the box, or above it where there is no room below. It takes no clicks.</summary>
        private sealed class Notice : Adorner
        {
            private const double Gap = 3;
            private readonly Border _frame;

            public Notice(NumberBox box, string problem) : base(box)
            {
                IsHitTestVisible = false;
                var text = new TextBlock
                {
                    Text = problem,
                    FontSize = 12,
                    FontWeight = FontWeights.Normal,
                    Foreground = new SolidColorBrush(Color.FromRgb(0x99, 0x1b, 0x1b)),
                    TextWrapping = TextWrapping.Wrap,
                    MaxWidth = 320,
                };
                _frame = new Border
                {
                    Background = new SolidColorBrush(Color.FromRgb(0xfe, 0xf2, 0xf2)),
                    BorderBrush = new SolidColorBrush(Color.FromRgb(0xdc, 0x26, 0x26)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(8, 4, 8, 4),
                    Child = text,
                };
                AddVisualChild(_frame);
                AutomationProperties.SetLiveSetting(text, AutomationLiveSetting.Assertive);
                Loaded += (_, _) => UIElementAutomationPeer.CreatePeerForElement(text)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
            }

            protected override int VisualChildrenCount => 1;

            protected override Visual GetVisualChild(int index) => _frame;

            protected override Size MeasureOverride(Size constraint)
            {
                _frame.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                return AdornedElement.RenderSize;
            }

            protected override Size ArrangeOverride(Size finalSize)
            {
                Size size = _frame.DesiredSize;
                double x = 0, y = finalSize.Height + Gap;
                if (VisualTreeHelper.GetParent(this) is AdornerLayer layer)
                {
                    Point box = AdornedElement.TranslatePoint(new Point(), layer);
                    x = Math.Max(-box.X, Math.Min(0, layer.ActualWidth - box.X - size.Width));
                    if (box.Y + y + size.Height > layer.ActualHeight && box.Y >= size.Height + Gap)
                        y = -size.Height - Gap;
                }
                _frame.Arrange(new Rect(new Point(x, y), size));
                return finalSize;
            }
        }
    }
}
