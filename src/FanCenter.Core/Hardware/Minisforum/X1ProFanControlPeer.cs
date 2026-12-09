namespace FanCenter.Core.Hardware.Minisforum;

/// <summary>
/// 與 X1Pro-FanControl（同一台機器上的另一套溫控程式，管副風扇、主風扇與 CPU 功耗上限）協調。
/// 它執行期間持有單一執行個體鎖 <c>Global\X1Pro-FanControl</c>，啟動時發現鎖已存在就自行結束。所以：
/// <list type="bullet">
/// <item>它在執行時，FanCenter 只監看：EC 風扇與 CPU 功耗上限都不寫，以免兩邊互相覆蓋。</item>
/// <item>FanCenter 改寫這些設定期間也持有同一個鎖，它就不會在這段期間啟動來搶；全部交還後才放開。</item>
/// </list>
/// 由 EC 與 SMU 兩個 provider 共用，只在控制執行緒使用（Mutex 有執行緒親和性）。
/// </summary>
public sealed class X1ProFanControlPeer
{
    public const string MutexName = @"Global\X1Pro-FanControl";

    private readonly Func<bool>? _probe;
    private readonly HashSet<object> _owners = new(ReferenceEqualityComparer.Instance);
    private Mutex? _held;

    public X1ProFanControlPeer()
    {
    }

    /// <summary>測試用：以 <paramref name="probe"/>（「它是否在執行」）代替真正的系統鎖。</summary>
    internal X1ProFanControlPeer(Func<bool> probe)
    {
        _probe = probe;
    }

    /// <summary>FanCenter 目前持有它的鎖（這時它不可能在執行）。</summary>
    public bool HeldByUs => _owners.Count > 0;

    /// <summary>X1Pro-FanControl 是否正在執行。</summary>
    public bool IsRunning()
    {
        if (_owners.Count > 0)
        {
            return false;
        }

        if (_probe is not null)
        {
            return _probe();
        }

        try
        {
            if (Mutex.TryOpenExisting(MutexName, out var existing))
            {
                existing.Dispose();
                return true;
            }

            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return true; // 鎖存在但權限不足：一樣代表它在執行
        }
    }

    /// <summary>
    /// FanCenter 要開始改寫 <paramref name="owner"/> 管的設定：取得它的鎖。它正在執行（鎖已存在）時回傳 false。
    /// </summary>
    public bool TryAcquire(object owner)
    {
        if (_owners.Contains(owner))
        {
            return true;
        }

        if (_owners.Count == 0)
        {
            if (_probe is not null)
            {
                if (_probe())
                {
                    return false;
                }
            }
            else
            {
                Mutex mutex;
                bool created;
                try
                {
                    mutex = new Mutex(true, MutexName, out created);
                }
                catch (UnauthorizedAccessException)
                {
                    return false;
                }

                if (!created)
                {
                    mutex.Dispose();
                    return false;
                }

                _held = mutex;
            }
        }

        _owners.Add(owner);
        return true;
    }

    /// <summary><paramref name="owner"/> 已交還它管的設定；全部交還後放開鎖。</summary>
    public void Release(object owner)
    {
        if (!_owners.Remove(owner) || _owners.Count > 0 || _held is null)
        {
            return;
        }

        try
        {
            _held.ReleaseMutex();
        }
        catch (ApplicationException)
        {
            // 不是在取得的執行緒上放開（例如程式結束時從 UI 執行緒）：關閉控制代碼後系統會回收
        }

        _held.Dispose();
        _held = null;
    }
}
