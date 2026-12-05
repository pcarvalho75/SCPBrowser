using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Shapes;

namespace SCPBrowser
{
    /// <summary>
    /// Handles rendering of scatter plot including axes, grid, data points, and color legend
    /// </summary>
    public class PlotRenderer
    {
        private const double PlotMarginLeft = 80;
        private const double PlotMarginRight = 20;
        private const double PlotMarginTop = 20;
        private const double PlotMarginBottom = 60;

        private const double MarkerSize = 10;
        private const int NumTicksX = 5;
        private const int NumTicksY = 5;

        // Selection styling constants
        private static readonly Color UnselectedGray = Color.FromRgb(210, 210, 210);
        private const double UnselectedOpacity = 0.5;

        private double _minX, _maxX, _minY, _maxY;
        private bool _useLogLog;

        /// <summary>
        /// When true the underlying data is a gene × sample matrix (no peptide/precursor dimension), so the axis
        /// titles read "Proteins" / "Total Intensity" instead of "Peptides" / "Summed Precursor Quantity".
        /// </summary>
        public bool IsGeneMatrix { get; set; }

        public double MinX => _minX;
        public double MaxX => _maxX;
        public double MinY => _minY;
        public double MaxY => _maxY;

        public void CalculateAxisRanges(List<int> peptideCounts, List<double> ticValues, bool useLogLog)
        {
            _useLogLog = useLogLog;

            double minX = peptideCounts.Min();
            double maxX = peptideCounts.Max();
            double minY = ticValues.Where(v => v > 0).Min();
            double maxY = ticValues.Max();

            if (useLogLog)
            {
                minX = Math.Log10(Math.Max(minX, 1));
                maxX = Math.Log10(maxX);
                minY = Math.Log10(Math.Max(minY, 1));
                maxY = Math.Log10(maxY);
            }

            _minX = minX;
            _maxX = maxX;
            _minY = minY;
            _maxY = maxY;
        }




        /// <summary>
        /// The value an axis of the QC view shows for a raw peptide count or TIC: log10 in log-log mode, where values
        /// below 1 sit at 1 (0 on the axis); the value itself otherwise.
        /// </summary>
        public static double ToAxisValue(double value, bool useLogLog) =>
            useLogLog ? Math.Log10(Math.Max(value, 1)) : value;

        /// <summary>The transform of the Peptide/TIC view at this canvas size, from the ranges of the last draw.</summary>
        public PlotTransform CreateTransform(double canvasWidth, double canvasHeight) => new PlotTransform(
            _minX, _maxX, _minY, _maxY, _useLogLog,
            PlotMarginLeft, PlotMarginRight, PlotMarginTop, PlotMarginBottom, inset: 0,
            canvasWidth, canvasHeight);

        public Point DataToScreen(double dataX, double dataY, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).DataToScreen(dataX, dataY);

        /// <summary>The exact inverse of <see cref="DataToScreen"/>: peptide count and TIC, not their log10.</summary>
        public Point ScreenToData(Point screenPoint, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).ScreenToData(screenPoint);

        public bool IsPointInPlotArea(Point screenPoint, double canvasWidth, double canvasHeight) =>
            CreateTransform(canvasWidth, canvasHeight).IsInPlotArea(screenPoint);

        /// <summary>Draws the empty plot frame with a message in its middle, for a view that has nothing to plot.</summary>
        public void DrawMessageFrame(Canvas canvas, double canvasWidth, double canvasHeight, string message)
        {
            double plotWidth = canvasWidth - PlotMarginLeft - PlotMarginRight;
            double plotHeight = canvasHeight - PlotMarginTop - PlotMarginBottom;
            if (plotWidth <= 0 || plotHeight <= 0)
                return;

            var frame = new Rectangle
            {
                Width = plotWidth,
                Height = plotHeight,
                Stroke = new SolidColorBrush(Color.FromRgb(170, 170, 170)),
                StrokeThickness = 1
            };
            Canvas.SetLeft(frame, PlotMarginLeft);
            Canvas.SetTop(frame, PlotMarginTop);
            canvas.Children.Add(frame);

            var text = new TextBlock
            {
                Text = message,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(70, 70, 70)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxWidth = Math.Max(60, plotWidth - 40)
            };
            text.Measure(new Size(text.MaxWidth, double.PositiveInfinity));
            Canvas.SetLeft(text, PlotMarginLeft + (plotWidth - text.DesiredSize.Width) / 2);
            Canvas.SetTop(text, PlotMarginTop + (plotHeight - text.DesiredSize.Height) / 2);
            canvas.Children.Add(text);
        }

        public void DrawAxesAndGrid(Canvas canvas, double canvasWidth, double canvasHeight)
        {
            double plotWidth = canvasWidth - PlotMarginLeft - PlotMarginRight;
            double plotHeight = canvasHeight - PlotMarginTop - PlotMarginBottom;

            if (plotWidth <= 0 || plotHeight <= 0)
                return;

            var axisBrush = new SolidColorBrush(Colors.Black);
            var gridBrush = new SolidColorBrush(Color.FromArgb(40, 0, 0, 0));

            // Draw axes
            var leftAxis = new Line
            {
                X1 = PlotMarginLeft,
                Y1 = PlotMarginTop,
                X2 = PlotMarginLeft,
                Y2 = canvasHeight - PlotMarginBottom,
                Stroke = axisBrush,
                StrokeThickness = 2
            };
            canvas.Children.Add(leftAxis);

            var bottomAxis = new Line
            {
                X1 = PlotMarginLeft,
                Y1 = canvasHeight - PlotMarginBottom,
                X2 = canvasWidth - PlotMarginRight,
                Y2 = canvasHeight - PlotMarginBottom,
                Stroke = axisBrush,
                StrokeThickness = 2
            };
            canvas.Children.Add(bottomAxis);

            // Draw X-axis ticks and labels
            for (int i = 0; i <= NumTicksX; i++)
            {
                double fraction = (double)i / NumTicksX;
                double x = PlotMarginLeft + fraction * plotWidth;
                double value = _minX + fraction * (_maxX - _minX);

                var gridLine = new Line
                {
                    X1 = x,
                    Y1 = PlotMarginTop,
                    X2 = x,
                    Y2 = canvasHeight - PlotMarginBottom,
                    Stroke = gridBrush,
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 }
                };
                canvas.Children.Add(gridLine);

                var tick = new Line
                {
                    X1 = x,
                    Y1 = canvasHeight - PlotMarginBottom,
                    X2 = x,
                    Y2 = canvasHeight - PlotMarginBottom + 5,
                    Stroke = axisBrush,
                    StrokeThickness = 2
                };
                canvas.Children.Add(tick);

                string labelText = _useLogLog ? Math.Pow(10, value).ToString("N0") : value.ToString("N0");
                var label = new TextBlock
                {
                    Text = labelText,
                    FontSize = 10,
                    Foreground = axisBrush
                };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, x - label.DesiredSize.Width / 2);
                Canvas.SetTop(label, canvasHeight - PlotMarginBottom + 8);
                canvas.Children.Add(label);
            }

            // Draw Y-axis ticks and labels
            for (int i = 0; i <= NumTicksY; i++)
            {
                double fraction = (double)i / NumTicksY;
                double y = canvasHeight - PlotMarginBottom - fraction * plotHeight;
                double value = _minY + fraction * (_maxY - _minY);

                var gridLine = new Line
                {
                    X1 = PlotMarginLeft,
                    Y1 = y,
                    X2 = canvasWidth - PlotMarginRight,
                    Y2 = y,
                    Stroke = gridBrush,
                    StrokeThickness = 1,
                    StrokeDashArray = new DoubleCollection { 4, 4 }
                };
                canvas.Children.Add(gridLine);

                var tick = new Line
                {
                    X1 = PlotMarginLeft - 5,
                    Y1 = y,
                    X2 = PlotMarginLeft,
                    Y2 = y,
                    Stroke = axisBrush,
                    StrokeThickness = 2
                };
                canvas.Children.Add(tick);

                string labelText = _useLogLog ? Math.Pow(10, value).ToString("E1") : value.ToString("E1");
                var label = new TextBlock
                {
                    Text = labelText,
                    FontSize = 10,
                    Foreground = axisBrush
                };
                label.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
                Canvas.SetLeft(label, PlotMarginLeft - label.DesiredSize.Width - 8);
                Canvas.SetTop(label, y - label.DesiredSize.Height / 2);
                canvas.Children.Add(label);
            }

            // Draw axis labels
            string xBase = IsGeneMatrix ? "Number of Proteins" : "Number of Peptides";
            var xLabel = new TextBlock
            {
                Text = _useLogLog ? $"{xBase} [Log Scale]" : xBase,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = axisBrush
            };
            xLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(xLabel, PlotMarginLeft + plotWidth / 2 - xLabel.DesiredSize.Width / 2);
            Canvas.SetTop(xLabel, canvasHeight - 20);
            canvas.Children.Add(xLabel);

            // The Y value of a run is the sum of DIA-NN's Precursor.Quantity over its passing precursors
            // (ParquetDataService, ColumnMapping.DefaultQuantityColumn): neither a total ion current nor an MS1 area.
            string yBase = IsGeneMatrix ? "Total Intensity" : "Summed Precursor Quantity";
            var yLabel = new TextBlock
            {
                Text = _useLogLog ? $"{yBase} [Log Scale]" : yBase,
                FontSize = 12,
                FontWeight = FontWeights.SemiBold,
                Foreground = axisBrush,
                RenderTransform = new RotateTransform(-90)
            };
            yLabel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Canvas.SetLeft(yLabel, 15);
            Canvas.SetTop(yLabel, PlotMarginTop + plotHeight / 2 + yLabel.DesiredSize.Width / 2);
            canvas.Children.Add(yLabel);
        }

        /// <summary>Draws the Peptide/TIC points coloured by contaminant ratio, placed through the view's transform.</summary>
        public List<DataPoint> DrawDataPoints(Canvas canvas, PlotTransform transform, List<string> rawFiles, List<int> peptideCounts,
            List<double> ticValues, List<int> proteinCounts, List<double> contaminantRatios)
        {
            var dataPoints = new List<DataPoint>();
            double maxRatio = contaminantRatios.Max();
            if (maxRatio < 0.01) maxRatio = 0.05;

            for (int i = 0; i < rawFiles.Count; i++)
            {
                if (ticValues[i] <= 0)
                    continue;

                Point screenPos = transform.DataToScreen(peptideCounts[i], ticValues[i]);

                double normalizedRatio = contaminantRatios[i] / maxRatio;
                Color markerColor = ColorMapper.GetViridisColor(normalizedRatio);

                var ellipse = new Ellipse
                {
                    Width = MarkerSize,
                    Height = MarkerSize,
                    Fill = new SolidColorBrush(markerColor),
                    Stroke = new SolidColorBrush(Color.FromRgb(50, 50, 50)),
                    StrokeThickness = 1,
                    Opacity = 1.0
                };

                Canvas.SetLeft(ellipse, screenPos.X - MarkerSize / 2);
                Canvas.SetTop(ellipse, screenPos.Y - MarkerSize / 2);
                canvas.Children.Add(ellipse);

                dataPoints.Add(new DataPoint
                {
                    RunName = rawFiles[i],
                    PeptideCount = peptideCounts[i],
                    TicValue = ticValues[i],
                    ProteinCount = proteinCounts[i],
                    ContaminantRatio = contaminantRatios[i],
                    XScreen = screenPos.X,
                    YScreen = screenPos.Y,
                    Visual = ellipse,
                    BaseColor = markerColor,
                    IsSelected = true
                });
            }

            return dataPoints;
        }
    }

    /// <summary>
    /// Maps one view's data coordinates to canvas pixels and back. Each view (Peptide/TIC, PCA, UMAP) builds one per
    /// draw from its own axis ranges, margins and marker inset, and everything that converts between the two (drawing,
    /// the lasso, hit testing) uses that one object. With a log scale the ranges are in log10 units: data pass through
    /// log10(max(v, 1)) on the way in and 10^ on the way out, so values of at least 1 round-trip exactly (smaller ones
    /// are drawn at 1 and come back as 1). Geometry drawn on the plot (a lasso) is kept in axis units instead
    /// (<see cref="ScreenToAxis"/> and <see cref="AxisToScreen"/>), a linear map that is reversible everywhere,
    /// outside the plot rectangle and below 1 included.
    /// </summary>
    public sealed class PlotTransform
    {
        private readonly double _minX, _maxX, _minY, _maxY;
        private readonly double _left, _right, _top, _bottom, _inset;
        private readonly double _canvasWidth, _canvasHeight;

        public PlotTransform(double minX, double maxX, double minY, double maxY, bool logScale,
            double marginLeft, double marginRight, double marginTop, double marginBottom, double inset,
            double canvasWidth, double canvasHeight)
        {
            _minX = minX; _maxX = maxX; _minY = minY; _maxY = maxY;
            LogScale = logScale;
            _left = marginLeft; _right = marginRight; _top = marginTop; _bottom = marginBottom;
            _inset = inset;
            _canvasWidth = canvasWidth; _canvasHeight = canvasHeight;
            _createdOnThisThread++;
        }

        [ThreadStatic] private static int _createdOnThisThread;

        /// <summary>How many transforms the current thread has built (a diagnostic: a draw should build one).</summary>
        public static int CreatedOnThisThread => _createdOnThisThread;

        /// <summary>True when both axes are log10 axes.</summary>
        public bool LogScale { get; }

        // The span markers are placed on: the plot rectangle less the inset on each side (never below one pixel).
        private double SpanX => _inset > 0 ? Math.Max(1, _canvasWidth - _left - _right - 2 * _inset) : _canvasWidth - _left - _right;
        private double SpanY => _inset > 0 ? Math.Max(1, _canvasHeight - _top - _bottom - 2 * _inset) : _canvasHeight - _top - _bottom;

        public Point DataToScreen(double dataX, double dataY) =>
            AxisToScreen(new Point(PlotRenderer.ToAxisValue(dataX, LogScale), PlotRenderer.ToAxisValue(dataY, LogScale)));

        public Point ScreenToData(Point screenPoint)
        {
            Point axis = ScreenToAxis(screenPoint);
            return LogScale ? new Point(Math.Pow(10, axis.X), Math.Pow(10, axis.Y)) : axis;
        }

        /// <summary>A position in axis units (log10 units on a log scale) to canvas pixels; no clamping.</summary>
        public Point AxisToScreen(Point axis)
        {
            double screenX = _left + _inset + (axis.X - _minX) / (_maxX - _minX) * SpanX;
            double screenY = _canvasHeight - _bottom - _inset - (axis.Y - _minY) / (_maxY - _minY) * SpanY;
            return new Point(screenX, screenY);
        }

        /// <summary>The exact inverse of <see cref="AxisToScreen"/>, for any screen point.</summary>
        public Point ScreenToAxis(Point screenPoint)
        {
            double x = (screenPoint.X - _left - _inset) / SpanX * (_maxX - _minX) + _minX;
            double y = (_canvasHeight - _bottom - _inset - screenPoint.Y) / SpanY * (_maxY - _minY) + _minY;
            return new Point(x, y);
        }

        /// <summary>True when the screen point lies inside this view's plot rectangle (its own margins).</summary>
        public bool IsInPlotArea(Point screenPoint) =>
            screenPoint.X >= _left && screenPoint.X <= _canvasWidth - _right &&
            screenPoint.Y >= _top && screenPoint.Y <= _canvasHeight - _bottom;
    }
}