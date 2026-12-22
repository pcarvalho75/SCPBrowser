using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SCPBrowser.Services;

namespace SCPBrowser.Controls;

public partial class FilterThresholdControl : UserControl
{
    private decimal _defaultValue;
    private decimal _minimum;
    private decimal _maximum;
    private decimal _increment;
    private decimal? _offValue;
    private bool _wholeNumbers;

    public FilterThresholdControl() => InitializeComponent();

    internal decimal Value { get; private set; }
    internal event EventHandler? ValueChanged;

    internal void Configure(decimal defaultValue, decimal minimum, decimal maximum, decimal increment,
        bool wholeNumbers, decimal? offValue = null)
    {
        _defaultValue = defaultValue;
        _minimum = minimum;
        _maximum = maximum;
        _increment = increment;
        _wholeNumbers = wholeNumbers;
        _offValue = offValue;
        DisplayValue(defaultValue);
    }

    private void DisplayValue(decimal value)
    {
        bool changed = Value != value;
        Value = value;
        ValueTextBox.Text = value.ToString("G29", CultureInfo.InvariantCulture);
        if (changed)
            ValueChanged?.Invoke(this, EventArgs.Empty);
    }

    private bool TryReadText(out decimal value)
    {
        var culture = CultureInfo.InvariantCulture;
        if (_wholeNumbers)
        {
            bool valid = int.TryParse(ValueTextBox.Text, NumberStyles.Integer, culture, out int count);
            value = count;
            return valid && count >= _minimum && count <= _maximum;
        }

        // A decimal comma or point, by the program's one rule for typed numbers; far outside the limits, no decimal can hold it.
        bool read = TypedNumber.TryRead(ValueTextBox.Text, CultureInfo.CurrentCulture, out double typed, out _) && Math.Abs(typed) < 1e12;
        value = read ? (decimal)typed : 0;
        return read && (value == _offValue || (value >= _minimum && value <= _maximum));
    }

    private void CommitEdit() => DisplayValue(TryReadText(out decimal value) ? value : Value);

    private void Step(int direction)
    {
        decimal current = TryReadText(out decimal typed) ? typed : Value;
        decimal next = current switch
        {
            _ when current == _offValue => direction > 0 ? _defaultValue : current,
            _ when current == _minimum && direction < 0 => _offValue ?? _minimum,
            _ => Math.Clamp(current + direction * _increment, _minimum, _maximum),
        };
        DisplayValue(next);
    }

    private void Increase_Click(object sender, RoutedEventArgs e) => Step(1);
    private void Decrease_Click(object sender, RoutedEventArgs e) => Step(-1);
    private void ValueTextBox_LostFocus(object sender, RoutedEventArgs e) => CommitEdit();

    private void ValueTextBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Enter:
                CommitEdit();
                break;
            case Key.Up:
                Step(1);
                break;
            case Key.Down:
                Step(-1);
                break;
            default:
                return;
        }
        e.Handled = true;
    }
}
