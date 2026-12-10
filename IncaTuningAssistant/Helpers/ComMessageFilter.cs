using System;
using System.Runtime.InteropServices;

namespace Mse8EcuSimulator.Helpers;

/// <summary>
/// WPF STA 執行緒專用的 COM 訊息過濾器：
/// 當 INCA 正在關閉 Experiment、停止量測或顯示模態對話框 (如 Memory Pages) 時，
/// 避免跨行程 COM 呼叫無限期卡死 UI 主執行緒。
/// </summary>
public sealed class ComMessageFilter : IOleMessageFilter
{
    private const int SERVERCALL_ISHANDLED = 0;
    private const int SERVERCALL_RETRYLATER = 2;
    private const int PENDINGMSG_WAITDEFPROCESS = 2;

    [DllImport("Ole32.dll")]
    private static extern int CoRegisterMessageFilter(
        IOleMessageFilter? newFilter,
        out IOleMessageFilter? oldFilter);

    [ThreadStatic]
    private static bool _registered;

    public static void Register()
    {
        if (_registered) return;
        try
        {
            CoRegisterMessageFilter(new ComMessageFilter(), out _);
            _registered = true;
        }
        catch { }
    }

    int IOleMessageFilter.HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo)
        => SERVERCALL_ISHANDLED;

    int IOleMessageFilter.RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType)
    {
        // 若 INCA 忙碌或彈出模態視窗，最多短暫等待 150ms 後即取消本次 COM 呼叫（回傳 -1 拋出 RPC_E_CALL_REJECTED），絕不卡死 UI
        if (dwRejectType == SERVERCALL_RETRYLATER && dwTickCount < 150)
            return 50;
        return -1;
    }

    int IOleMessageFilter.MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType)
        => PENDINGMSG_WAITDEFPROCESS;
}

[ComImport]
[Guid("00000016-0000-0000-C000-000000000046")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IOleMessageFilter
{
    [PreserveSig]
    int HandleInComingCall(int dwCallType, IntPtr hTaskCaller, int dwTickCount, IntPtr lpInterfaceInfo);

    [PreserveSig]
    int RetryRejectedCall(IntPtr hTaskCallee, int dwTickCount, int dwRejectType);

    [PreserveSig]
    int MessagePending(IntPtr hTaskCallee, int dwTickCount, int dwPendingType);
}
