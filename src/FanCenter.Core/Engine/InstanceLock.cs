namespace FanCenter.Core.Engine;

/// <summary>
/// 跨行程的獨占鎖：同一時間只能有一個程式控制硬體（GUI 或命令列），
/// 避免兩個控制迴圈互相搶風扇。Mutex 有執行緒親和性，請在同一執行緒取得與釋放。
/// </summary>
public sealed class InstanceLock : IDisposable
{
    public const string HardwareControlName = @"Global\FanCenter.HardwareControl";
    private readonly Mutex _mutex;
    private bool _released;

    private InstanceLock(Mutex mutex)
    {
        _mutex = mutex;
    }

    public static InstanceLock? TryAcquire(string name = HardwareControlName)
    {
        var mutex = new Mutex(false, name);
        try
        {
            if (mutex.WaitOne(0))
            {
                return new InstanceLock(mutex);
            }
        }
        catch (AbandonedMutexException)
        {
            // 前一個持有者異常結束：仍視為取得
            return new InstanceLock(mutex);
        }

        mutex.Dispose();
        return null;
    }

    public void Dispose()
    {
        if (_released)
        {
            return;
        }

        _released = true;
        try
        {
            _mutex.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 非持有執行緒釋放：忽略（行程結束時系統會釋放）
        }

        _mutex.Dispose();
    }
}
