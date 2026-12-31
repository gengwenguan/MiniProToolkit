using System.Globalization;
using System.Windows;
using System.Windows.Media;
using MiniProToolkit.Core;
using PathShape = System.Windows.Shapes.Path;
using WpfPoint = System.Windows.Point;
using WpfColor = System.Windows.Media.Color;
using WpfMouseEventArgs = System.Windows.Input.MouseEventArgs;

namespace MiniProToolkit.App;

public partial class FanTrendPanel : System.Windows.Controls.UserControl
{
    private readonly FanTrendHistory _history = new(FanTrendHistory.LongWindow);
    private double? _cursorFraction;
    private bool _syncingWindow;
    private string _upperPeak = "", _lowerPeak = "";
    private bool Thermal => ThermalView.IsChecked == true;
    private HistoryChartSeries UpperSeries => Thermal ? HistoryChartSeries.CpuTemperature : HistoryChartSeries.CpuPower;
    private HistoryChartSeries LowerSeries => Thermal ? HistoryChartSeries.ActualRpm : HistoryChartSeries.Duty;

    public event Action<int>? WindowMinutesChanged;

    public FanTrendPanel()
    {
        InitializeComponent();
        ThermalView.Checked += (_, _) => ChangeView();
        DriveView.Checked += (_, _) => ChangeView();
        Window2Min.Checked += (_, _) => OnWindowRadioChanged(2);
        Window10Min.Checked += (_, _) => OnWindowRadioChanged(10);
        UpdateAxisLabels();
        ChangeView();
        UpperPlot.SizeChanged += (_, _) => Redraw();
        LowerPlot.SizeChanged += (_, _) => Redraw();
        IsVisibleChanged += (_, _) => { if (IsVisible) Redraw(); };
    }

    public void SetWindowMinutes(int minutes)
    {
        int normalized = AppPreferences.NormalizeTrendWindowMinutes(minutes);
        var target = TimeSpan.FromMinutes(normalized);
        _history.SetDisplayWindow(target);
        _syncingWindow = true;
        try
        {
            Window2Min.IsChecked = normalized == 2;
            Window10Min.IsChecked = normalized == 10;
        }
        finally
        {
            _syncingWindow = false;
        }
        UpdateAxisLabels();
        Redraw();
    }

    private void OnWindowRadioChanged(int minutes)
    {
        if (_syncingWindow) return;
        SetWindowMinutes(minutes);
        WindowMinutesChanged?.Invoke(minutes);
    }

    private void UpdateAxisLabels()
    {
        int totalMinutes = (int)Math.Round(_history.DisplayWindow.TotalMinutes);
        int halfMinutes = Math.Max(1, totalMinutes / 2);
        AxisLeftLabel.Text = $"−{totalMinutes} 分钟";
        AxisMidLabel.Text = $"−{halfMinutes} 分钟";
    }

    private void ChangeView()
    {
        static void Paint(PathShape line, WpfColor ink)
        {
            line.Stroke = new SolidColorBrush(ink);
            var fade = new LinearGradientBrush(WpfColor.FromArgb(66, ink.R, ink.G, ink.B),
                WpfColor.FromArgb(9, ink.R, ink.G, ink.B), 90);
            fade.Freeze();
            line.Fill = fade;
        }
        Paint(UpperLine, Thermal ? WpfColor.FromRgb(20, 133, 120) : WpfColor.FromRgb(168, 97, 38));
        Paint(LowerLine, Thermal ? WpfColor.FromRgb(70, 108, 185) : WpfColor.FromRgb(110, 85, 157));
        Redraw();
    }

    public void Append(FanModeReadout state)
    {
        _history.Add(state);
        Redraw();
    }

    internal void AppendRange(IEnumerable<FanModeReadout> samples)
    {
        foreach (var sample in samples) _history.Add(sample);
        Redraw();
    }

    private void Redraw()
    {
        if (!IsVisible || UpperPlot.ActualWidth < 2 || LowerPlot.ActualHeight < 2) return;
        bool thermal = Thermal;
        var upperSeries = UpperSeries;
        var lowerSeries = LowerSeries;
        var upper = _history.Points(upperSeries).ToArray();
        var lower = _history.Points(lowerSeries).ToArray();
        var target = thermal ? _history.Points(HistoryChartSeries.TargetRpm).ToArray() : Array.Empty<FanTrendPoint>();
        var upperAxis = FanTrendHistory.Axis(upperSeries, upper);
        var lowerAxis = FanTrendHistory.Axis(lowerSeries, lower.Concat(target));

        UpperTitle.Text = thermal ? "CPU 温度" : "封装功耗";
        LowerTitle.Text = thermal ? "实际转速" : "驱动占空比";
        UpperUnit.Text = upperAxis.Label;
        LowerUnit.Text = lowerAxis.Label;
        UpperMax.Text = upperAxis.Maximum.ToString("0", CultureInfo.InvariantCulture);
        UpperMin.Text = upperAxis.Minimum.ToString("0", CultureInfo.InvariantCulture);
        LowerMax.Text = lowerAxis.Maximum.ToString("0", CultureInfo.InvariantCulture);
        LowerMin.Text = lowerAxis.Minimum.ToString("0", CultureInfo.InvariantCulture);
        UpperEmpty.Visibility = upper.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LowerEmpty.Visibility = lower.Length + target.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        LowerEmpty.Text = thermal ? "暂无转速读数" : "暂无自定义驱动记录";
        RpmLegend.Visibility = target.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _upperPeak = upper.Length == 0 ? "" : $"峰值 {upper.Max(p => p.Value):0.#} {upperAxis.Label}";
        _lowerPeak = lower.Length == 0 ? "" : $"峰值 {lower.Max(p => p.Value):0.#} {lowerAxis.Label}";

        Draw(UpperLine, upper, upperAxis, UpperPlot.RenderSize, stepped: false);
        Draw(LowerLine, lower, lowerAxis, LowerPlot.RenderSize, stepped: !thermal);
        Draw(TargetLine, target, lowerAxis, LowerPlot.RenderSize, stepped: true);
        UpdateDetails();
    }

    private void PlotMouseMove(object sender, WpfMouseEventArgs e)
    {
        var plot = (FrameworkElement)sender;
        if (plot.ActualWidth <= 2) return;
        _cursorFraction = (e.GetPosition(plot).X - 1) / (plot.ActualWidth - 2);
        UpdateDetails();
    }

    private void PlotMouseLeave(object sender, WpfMouseEventArgs e)
    {
        _cursorFraction = null;
        UpdateDetails();
    }

    private void UpdateDetails()
    {
        if (_cursorFraction is not { } fraction)
        {
            UpperCursor.Visibility = LowerCursor.Visibility = Visibility.Collapsed;
            UpperDetail.Text = _upperPeak;
            LowerDetail.Text = _lowerPeak;
            return;
        }
        var (snapped, sample) = _history.Inspect(fraction);
        int seconds = (int)Math.Round((1 - snapped) * _history.DisplayWindow.TotalSeconds);
        string when = seconds == 0 ? "现在" :
            seconds < 60 ? $"−{seconds} 秒" :
            seconds % 60 == 0 ? $"−{seconds / 60} 分" :
            $"−{seconds / 60} 分 {seconds % 60:00} 秒";
        string Reading(HistoryChartSeries series, string unit) =>
            sample is not null && HistoryChartScale.Value(sample, series) is { } value ? $"{when} · {value:0.#} {unit}" : $"{when} · —";
        UpperDetail.Text = Reading(UpperSeries, UpperUnit.Text);
        if (Thermal && sample is not null && HistoryChartScale.Value(sample, HistoryChartSeries.TargetRpm) is { } targetRpm)
        {
            var actualText = HistoryChartScale.Value(sample, HistoryChartSeries.ActualRpm) is { } actualRpm
                ? $"{actualRpm:0.#} RPM"
                : "—";
            LowerDetail.Text = $"{when} · {actualText}（目标 {targetRpm:0.#}）";
        }
        else
        {
            LowerDetail.Text = Reading(LowerSeries, LowerUnit.Text);
        }
        UpperCursor.X1 = UpperCursor.X2 = 1 + snapped * (UpperPlot.ActualWidth - 2);
        LowerCursor.X1 = LowerCursor.X2 = 1 + snapped * (LowerPlot.ActualWidth - 2);
        UpperCursor.Y2 = UpperPlot.ActualHeight;
        LowerCursor.Y2 = LowerPlot.ActualHeight;
        UpperCursor.Visibility = LowerCursor.Visibility = Visibility.Visible;
    }

    private static void Draw(PathShape line, FanTrendPoint[] points, HistoryAxis axis, System.Windows.Size size, bool stepped)
    {
        if (points.Length == 0) { line.Data = Geometry.Empty; return; }
        var geometry = new StreamGeometry();
        using (var drawing = geometry.Open())
        {
            double previousY = 0, firstX = 0, lastX = 0;
            bool fill = line.Fill is not null, started = false;
            void EndArea()
            {
                if (!fill || !started) return;
                drawing.LineTo(new WpfPoint(lastX, size.Height), false, false);
                drawing.LineTo(new WpfPoint(firstX, size.Height), false, false);
            }
            foreach (var sample in points)
            {
                var point = new WpfPoint(1 + sample.TimeFraction * (size.Width - 2),
                    1 + (1 - axis.Normalize(sample.Value)) * (size.Height - 2));
                if (sample.StartsLine)
                {
                    EndArea();
                    firstX = point.X - 0.5;
                    drawing.BeginFigure(new WpfPoint(firstX, point.Y), fill, false);
                    started = true;
                }
                else if (stepped)
                    drawing.LineTo(new WpfPoint(point.X, previousY), true, false);
                drawing.LineTo(point, true, true);
                lastX = point.X;
                previousY = point.Y;
            }
            EndArea();
        }
        geometry.Freeze();
        line.Data = geometry;
    }
}
