using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using Mse8EcuSimulator.Models;
using ScottPlot;

namespace Mse8EcuSimulator.Views;

public partial class MapCurvePreviewWindow : Window
{
    private CalibrationParameter? _currentMeta;
    private double[,]? _current2D;
    private double[]? _current1D;

    public MapCurvePreviewWindow()
    {
        InitializeComponent();
    }

    public void RenderParameter(CalibrationParameter meta, double[,]? map2D, double[]? curve1D)
    {
        _currentMeta = meta;
        _current2D = map2D;
        _current1D = curve1D;
        TxtTitle.Text = $"{meta.Name} — {meta.LongName} [{meta.UnitW}]";
        Redraw();
    }

    private void OnModeChanged(object sender, RoutedEventArgs e) => Redraw();

    private void Redraw()
    {
        if (_currentMeta == null || MapPlot == null) return;
        MapPlot.Plot.Clear();

        if (_current1D != null && _current1D.Length > 0)
        {
            double[] xs = _currentMeta.AxisX.Length == _current1D.Length
                ? _currentMeta.AxisX
                : Enumerable.Range(0, _current1D.Length).Select(i => (double)i).ToArray();

            var sp = MapPlot.Plot.Add.Scatter(xs, _current1D);
            sp.MarkerSize = 6;
            sp.LineWidth = 2;
            MapPlot.Plot.XLabel(_currentMeta.UnitX);
            MapPlot.Plot.YLabel(_currentMeta.UnitW);
        }
        else if (_current2D != null)
        {
            int rows = _current2D.GetLength(0);
            int cols = _current2D.GetLength(1);
            double[] xs = _currentMeta.AxisX.Length == cols
                ? _currentMeta.AxisX
                : Enumerable.Range(0, cols).Select(i => (double)i).ToArray();

            if (RbHeatmap.IsChecked == true)
            {
                var hm = MapPlot.Plot.Add.Heatmap(_current2D);
                hm.Colormap = new ScottPlot.Colormaps.Viridis();
                MapPlot.Plot.XLabel($"X Index ({_currentMeta.UnitX})");
                MapPlot.Plot.YLabel($"Y Index ({_currentMeta.UnitY})");
            }
            else
            {
                for (int r = 0; r < rows; r++)
                {
                    double[] rowVals = new double[cols];
                    for (int c = 0; c < cols; c++) rowVals[c] = _current2D[r, c];

                    var line = MapPlot.Plot.Add.Scatter(xs, rowVals);
                    string yLabel = r < _currentMeta.AxisY.Length
                        ? _currentMeta.AxisY[r].ToString("G4", CultureInfo.InvariantCulture)
                        : $"Y{r}";
                    line.LegendText = $"{_currentMeta.UnitY}={yLabel}";
                    line.MarkerSize = 4;
                    line.LineWidth = 1.6f;
                }
                MapPlot.Plot.ShowLegend(Alignment.UpperLeft);
                MapPlot.Plot.XLabel(_currentMeta.UnitX);
                MapPlot.Plot.YLabel(_currentMeta.UnitW);
            }
        }

        MapPlot.Plot.Axes.AutoScale();
        MapPlot.Refresh();
    }
}
