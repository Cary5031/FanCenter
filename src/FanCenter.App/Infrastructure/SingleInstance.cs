namespace FanCenter.App.Infrastructure;

/// <summary>
/// 同一使用者只執行一個視窗程式：第二次啟動時通知第一個實例顯示視窗（或以 <c>--exit</c> 要求它正常結束）後離開。
/// Mutex 有執行緒親和性：請在 UI 執行緒建立與釋放。
/// </summary>
public sealed class SingleInstance : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _show;
    private readonly EventWaitHandle _exit;
    private RegisteredWaitHandle? _showRegistration;
    private RegisteredWaitHandle? _exitRegistration;
    private bool _disposed;

    private SingleInstance(Mutex mutex, EventWaitHandle show, EventWaitHandle exit)
    {
        _mutex = mutex;
        _show = show;
        _exit = exit;
    }

    /// <summary>
    /// 取得單一實例。已有實例在執行時，依 <paramref name="signal"/> 通知它後回傳 null。
    /// </summary>
    public static SingleInstance? TryCreate(string name, InstanceSignal signal = InstanceSignal.Show)
    {
        var mutex = new Mutex(true, $@"Local\{name}", out var created);
        if (!created)
        {
            mutex.Dispose();
            Notify(name, signal);
            return null;
        }

        return new SingleInstance(
            mutex,
            new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Show"),
            new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.Exit"));
    }

    /// <summary>通知執行中的實例。回傳是否找到它。</summary>
    public static bool Notify(string name, InstanceSignal signal)
    {
        try
        {
            using var existing = EventWaitHandle.OpenExisting($@"Local\{name}.{signal}");
            existing.Set();
            return true;
        }
        catch (Exception)
        {
            // 沒有實例，或第一個實例還在啟動中
            return false;
        }
    }

    /// <summary>其他實例要求顯示視窗時呼叫（在執行緒集區上）。</summary>
    public void ListenForShow(Action onShow) =>
        _showRegistration = ThreadPool.RegisterWaitForSingleObject(_show, (_, _) => onShow(), null, Timeout.Infinite, executeOnlyOnce: false);

    /// <summary>其他實例以 <c>--exit</c> 要求結束時呼叫（在執行緒集區上）。</summary>
    public void ListenForExit(Action onExit) =>
        _exitRegistration = ThreadPool.RegisterWaitForSingleObject(_exit, (_, _) => onExit(), null, Timeout.Infinite, executeOnlyOnce: true);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _showRegistration?.Unregister(null);
        _exitRegistration?.Unregister(null);
        _show.Dispose();
        _exit.Dispose();
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
        }

        _mutex.Dispose();
    }
}

public enum InstanceSignal
{
    Show,
    Exit,
}
