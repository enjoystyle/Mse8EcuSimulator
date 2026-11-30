using System;
using System.Collections.Generic;
using Mse8EcuSimulator.Models;
using Mse8EcuSimulator.Targets;

namespace Mse8EcuSimulator.Services;

public sealed class CalibrationUndoRedoService
{
    private sealed record EditRecord(
        string ParamName,
        DcmBlockKind Kind,
        double BeforeScalar, double AfterScalar,
        double[]? Before1D, double[]? After1D,
        double[,]? Before2D, double[,]? After2D,
        string Description);

    private readonly Stack<EditRecord> _undoStack = new();
    private readonly Stack<EditRecord> _redoStack = new();
    private const int MaxHistory = 50;

    public bool CanUndo => _undoStack.Count > 0;
    public bool CanRedo => _redoStack.Count > 0;

    public void RecordScalarChange(string name, double before, double after, string desc = "修改標量")
    {
        if (Math.Abs(before - after) < 1e-9) return;
        PushRecord(new EditRecord(name, DcmBlockKind.Festwert, before, after, null, null, null, null, desc));
    }

    public void Record1DChange(string name, DcmBlockKind kind, double[] before, double[] after, string desc = "修改曲線")
    {
        PushRecord(new EditRecord(name, kind, 0, 0, (double[])before.Clone(), (double[])after.Clone(), null, null, desc));
    }

    public void Record2DChange(string name, DcmBlockKind kind, double[,] before, double[,] after, string desc = "修改 MAP")
    {
        PushRecord(new EditRecord(name, kind, 0, 0, null, null, (double[,])before.Clone(), (double[,])after.Clone(), desc));
    }

    private void PushRecord(EditRecord rec)
    {
        _undoStack.Push(rec);
        _redoStack.Clear();
        if (_undoStack.Count > MaxHistory)
        {
            var arr = _undoStack.ToArray();
            _undoStack.Clear();
            for (int i = MaxHistory - 1; i >= 0; i--) _undoStack.Push(arr[i]);
        }
    }

    public bool Undo(ICalibrationTarget target, out string? affectedParam, out string statusMsg)
    {
        affectedParam = null;
        statusMsg = "無可復原的操作";
        if (_undoStack.Count == 0) return false;

        var rec = _undoStack.Pop();
        ApplySnapshot(target, rec, useAfter: false);
        _redoStack.Push(rec);

        affectedParam = rec.ParamName;
        statusMsg = $"↩ 已復原 (Ctrl+Z)：{rec.ParamName} - {rec.Description}（已同步寫回目標）";
        return true;
    }

    public bool Redo(ICalibrationTarget target, out string? affectedParam, out string statusMsg)
    {
        affectedParam = null;
        statusMsg = "無可重做的操作";
        if (_redoStack.Count == 0) return false;

        var rec = _redoStack.Pop();
        ApplySnapshot(target, rec, useAfter: true);
        _undoStack.Push(rec);

        affectedParam = rec.ParamName;
        statusMsg = $"↪ 已重做 (Ctrl+Y)：{rec.ParamName} - {rec.Description}（已同步寫回目標）";
        return true;
    }

    private static void ApplySnapshot(ICalibrationTarget target, EditRecord rec, bool useAfter)
    {
        if (rec.Kind == DcmBlockKind.Festwert)
            target.WriteScalar(rec.ParamName, useAfter ? rec.AfterScalar : rec.BeforeScalar);
        else if (rec.Before1D != null && rec.After1D != null)
            target.WriteCurve1D(rec.ParamName, useAfter ? rec.After1D : rec.Before1D);
        else if (rec.Before2D != null && rec.After2D != null)
            target.WriteMap2D(rec.ParamName, useAfter ? rec.After2D : rec.Before2D);
    }
}
