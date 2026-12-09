using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.ViewModels;
using ScottPlot;

namespace Mse8EcuSimulator.Views;

public partial class SimulatorWorkspaceView : UserControl
{
    private const double WindowSpanSec = 15.0;
    private const int MaxPoints = 450;

    private SimulatorViewModel? _vm;

    private readonly List<double> _xs = new(MaxPoints);
    private readonly List<double> _rpm = new(MaxPoints);
    private readonly List<double> _targetRpm = new(MaxPoints);
    private readonly List<double> _zwout = new(MaxPoints);
    private readonly List<double> _iscDuty = new(MaxPoints);
    private readonly List<double> _loadRl = new(MaxPoints);
    private readonly List<double> _o2Volt = new(MaxPoints);
    private readonly List<double> _o2Fr = new(MaxPoints);

    public SimulatorWorkspaceView()
    {
        InitializeComponent();
        InitializePlots();
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_vm != null)
        {
            _vm.ChartPointReceived -= OnChartPointReceived;
            _vm.ChartCleared -= OnChartCleared;
        }

        _vm = e.NewValue as SimulatorViewModel;
        if (_vm != null)
        {
            _vm.ChartPointReceived += OnChartPointReceived;
            _vm.ChartCleared += OnChartCleared;
        }
    }

    private static void ApplyChineseFont(ScottPlot.WPF.WpfPlot wpfPlot, string title, string yLabel)
    {
        wpfPlot.Plot.Title(title);
        wpfPlot.Plot.YLabel(yLabel);

        string fontName = Fonts.Detect(title);
        string msjhPath = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "msjh.ttc");

        if (System.IO.File.Exists(msjhPath))
        {
            Fonts.AddFontFile("Microsoft JhengHei", msjhPath, bold: false, italic: false);
            Fonts.AddFontFile("Microsoft JhengHei", msjhPath, bold: true, italic: false);
            fontName = "Microsoft JhengHei";
        }

        wpfPlot.Plot.Axes.Title.Label.FontName = fontName;
        wpfPlot.Plot.Axes.Left.Label.FontName = fontName;
        wpfPlot.Plot.Legend.FontName = fontName;
    }

    private void InitializePlots()
    {
        ApplyChineseFont(PlotRpm, "怠速轉速閉環 (RPM)", "rpm");
        var sRpm = PlotRpm.Plot.Add.Scatter(_xs, _rpm);
        sRpm.LegendText = "nmot_w";
        sRpm.Color = Color.FromHex("#1565C0");
        sRpm.LineWidth = 2;
        sRpm.MarkerSize = 0;

        var sTarget = PlotRpm.Plot.Add.Scatter(_xs, _targetRpm);
        sTarget.LegendText = "nsol_dyn";
        sTarget.Color = Color.FromHex("#D32F2F");
        sTarget.LineWidth = 1.5f;
        sTarget.LinePattern = LinePattern.Dashed;
        sTarget.MarkerSize = 0;
        PlotRpm.Plot.ShowLegend(Alignment.UpperRight);

        ApplyChineseFont(PlotIgnition, "快速點火路徑 (IGA)", "deg BTDC");
        var sZw = PlotIgnition.Plot.Add.Scatter(_xs, _zwout);
        sZw.LegendText = "zwout";
        sZw.Color = Color.FromHex("#E65100");
        sZw.LineWidth = 2;
        sZw.MarkerSize = 0;
        PlotIgnition.Plot.ShowLegend(Alignment.UpperRight);

        ApplyChineseFont(PlotAir, "慢速空氣路徑 (ISC & Load)", "%");
        var sIsc = PlotAir.Plot.Add.Scatter(_xs, _iscDuty);
        sIsc.LegendText = "osllst_w";
        sIsc.Color = Color.FromHex("#2E7D32");
        sIsc.LineWidth = 2;
        sIsc.MarkerSize = 0;

        var sLoad = PlotAir.Plot.Add.Scatter(_xs, _loadRl);
        sLoad.LegendText = "rl_w";
        sLoad.Color = Color.FromHex("#6A1B9A");
        sLoad.LineWidth = 1.5f;
        sLoad.MarkerSize = 0;
        PlotAir.Plot.ShowLegend(Alignment.UpperRight);

        ApplyChineseFont(PlotO2, "含氧閉環 (O2 Voltage & fr_w)", "V / -");
        var sO2 = PlotO2.Plot.Add.Scatter(_xs, _o2Volt);
        sO2.LegendText = "usvkl_w (V)";
        sO2.Color = Color.FromHex("#AD1457");
        sO2.LineWidth = 2;
        sO2.MarkerSize = 0;

        var sFr = PlotO2.Plot.Add.Scatter(_xs, _o2Fr);
        sFr.LegendText = "fr_w";
        sFr.Color = Color.FromHex("#00838F");
        sFr.LineWidth = 2;
        sFr.MarkerSize = 0;
        PlotO2.Plot.ShowLegend(Alignment.UpperRight);
    }

    private void OnChartPointReceived(SimulationSnapshot s)
    {
        if (_vm == null || !_vm.IsSimulatorMode) return;

        _xs.Add(s.TimeSec);
        _rpm.Add(s.Rpm);
        _targetRpm.Add(s.TargetRpm);
        _zwout.Add(s.IgnitionDeg);
        _iscDuty.Add(s.IscDutyPct);
        _loadRl.Add(s.LoadRlPct);
        _o2Volt.Add(s.O2VoltageV);
        _o2Fr.Add(s.O2CorrectionFr);

        if (_xs.Count > MaxPoints)
        {
            _xs.RemoveAt(0);
            _rpm.RemoveAt(0);
            _targetRpm.RemoveAt(0);
            _zwout.RemoveAt(0);
            _iscDuty.RemoveAt(0);
            _loadRl.RemoveAt(0);
            _o2Volt.RemoveAt(0);
            _o2Fr.RemoveAt(0);
        }

        double xMax = Math.Max(WindowSpanSec, s.TimeSec);
        double xMin = xMax - WindowSpanSec;

        RefreshPlot(PlotRpm, xMin, xMax);
        RefreshPlot(PlotIgnition, xMin, xMax);
        RefreshPlot(PlotAir, xMin, xMax);
        RefreshPlot(PlotO2, xMin, xMax);
    }

    private static void RefreshPlot(ScottPlot.WPF.WpfPlot plot, double xMin, double xMax)
    {
        plot.Plot.Axes.AutoScale();
        plot.Plot.Axes.SetLimitsX(xMin, xMax);
        plot.Refresh();
    }

    private void OnChartCleared()
    {
        _xs.Clear();
        _rpm.Clear();
        _targetRpm.Clear();
        _zwout.Clear();
        _iscDuty.Clear();
        _loadRl.Clear();
        _o2Volt.Clear();
        _o2Fr.Clear();

        PlotRpm.Refresh();
        PlotIgnition.Refresh();
        PlotAir.Refresh();
        PlotO2.Refresh();
    }

    private void OnAutoGeneratingMapColumn(object sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        GridEditHelper.ApplyColumnCaption(sender, e);
    }

    private void OnBatchOpClick(object sender, RoutedEventArgs e)
    {
        if (_vm == null || sender is not Button btn || btn.Tag is not string op) return;
        GridEditHelper.ApplyBatchOperation(_vm, ParamDataGrid, BatchOperandBox.Text, op);
    }

    private void OnParamDataGridPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_vm == null) return;
        GridEditHelper.HandlePreviewKeyDown(_vm, ParamDataGrid, e);
    }

    private void OnCopyCellsClick(object sender, RoutedEventArgs e)
    {
        if (_vm != null) GridEditHelper.CopySelectedCells(_vm, ParamDataGrid);
    }

    private void OnPasteCellsClick(object sender, RoutedEventArgs e)
    {
        if (_vm != null) GridEditHelper.PasteToSelectedCells(_vm, ParamDataGrid);
    }
}
