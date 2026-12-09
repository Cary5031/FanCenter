using System.Runtime.InteropServices;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>主控台螢幕的電源狀態。</summary>
public enum DisplayPowerState
{
    Off = 0,
    On = 1,
    Dimmed = 2,
}

/// <summary>
/// 監看主控台螢幕是否關閉（GUID_CONSOLE_DISPLAY_STATE）。以 PowerSettingRegisterNotification 的回呼方式註冊，
/// 不需要視窗，註冊時系統會立即送出目前狀態。回呼在系統執行緒上執行，這裡只更新一個欄位。
/// 筆電螢幕關閉或鎖定後，內顯等元件會進入深度省電，此時讀取它們的感測器要先喚醒、耗時大增。
/// </summary>
public sealed class DisplayStateMonitor : IDisposable
{
    private const uint DeviceNotifyCallbackFlag = 2;
    private const uint PbtPowerSettingChange = 0x8013;
    private static readonly Guid ConsoleDisplayState = new("6FE69556-704A-47A0-8F24-C28D936FDA47");

    private readonly DeviceNotifyCallback _callback;
    private IntPtr _recipient;
    private IntPtr _registration;
    private volatile int _state = -1;

    public DisplayStateMonitor()
    {
        _callback = OnNotify; // 保留參考，避免委派被回收
        try
        {
            _recipient = Marshal.AllocHGlobal(Marshal.SizeOf<DeviceNotifySubscribeParameters>());
            Marshal.StructureToPtr(new DeviceNotifySubscribeParameters { Callback = Marshal.GetFunctionPointerForDelegate(_callback), Context = IntPtr.Zero }, _recipient, false);
            var guid = ConsoleDisplayState;
            if (PowerSettingRegisterNotification(ref guid, DeviceNotifyCallbackFlag, _recipient, out _registration) != 0)
            {
                _registration = IntPtr.Zero;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            _registration = IntPtr.Zero;
        }
    }

    /// <summary>目前狀態；無法註冊或尚未收到通知時為 null（視為開啟）。</summary>
    public DisplayPowerState? State => _state is >= 0 and <= 2 ? (DisplayPowerState)_state : null;

    public bool IsOff => _state == (int)DisplayPowerState.Off;

    private uint OnNotify(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtPowerSettingChange && setting != IntPtr.Zero && Marshal.PtrToStructure<Guid>(setting) == ConsoleDisplayState)
        {
            // POWERBROADCAST_SETTING：GUID（16 位元組）、DataLength（4 位元組）、Data
            _state = Marshal.ReadInt32(setting, 20);
        }

        return 0;
    }

    public void Dispose()
    {
        if (_registration != IntPtr.Zero)
        {
            PowerSettingUnregisterNotification(_registration);
            _registration = IntPtr.Zero;
        }

        if (_recipient != IntPtr.Zero)
        {
            Marshal.FreeHGlobal(_recipient);
            _recipient = IntPtr.Zero;
        }
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate uint DeviceNotifyCallback(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingRegisterNotification(ref Guid settingGuid, uint flags, IntPtr recipient, out IntPtr registrationHandle);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSettingUnregisterNotification(IntPtr registrationHandle);
}
