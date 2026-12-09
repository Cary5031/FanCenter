using System.Runtime.InteropServices;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Model;

namespace FanCenter.Core.Hardware.Windows;

/// <summary>
/// Windows 電源計畫的「處理器效能提升模式」（PERFBOOSTMODE）。
/// 停用 Turbo Boost 是不需要驅動程式就能大幅降低 CPU 功耗與溫度的方式。
/// 使用官方 powrprof API，同時寫入 AC 與 DC 值並重新套用目前電源計畫。
/// </summary>
public sealed class CpuBoostPolicyProvider : IHardwareProvider
{
    private readonly ILogSink _log;
    private BoostModeChannel? _channel;
    private string _status = "尚未啟動";

    public CpuBoostPolicyProvider(ILogSink log)
    {
        _log = log;
    }

    public string Name => "Windows 電源計畫";

    public string Status => _status;

    public bool IsActive => _channel is not null;

    public void Open(HardwareRegistry registry)
    {
        if (!PowerPolicy.TryReadBoostMode(out var ac, out _))
        {
            _status = "無法讀取處理器效能提升模式";
            return;
        }

        var cpu = registry.FirstOfKind(DeviceKind.Cpu) ?? registry.GetOrAdd("cpu:policy#0", "CPU", DeviceKind.Cpu);
        _channel = new BoostModeChannel(cpu, BoostModeChannel.KeyOf(ac));
        cpu.PowerModes.Add(_channel);
        registry.MarkChanged();
        _status = $"目前處理器效能提升模式：{_channel.Options.FirstOrDefault(o => o.Key == _channel.CurrentKey)?.Name ?? ac.ToString()}";
    }

    public void Update(DateTime nowUtc)
    {
        // 低頻讀取即可：使用者可能從其他地方修改
        _channel?.RefreshIfDue(nowUtc);
    }

    public void Dispose()
    {
    }

    private sealed class BoostModeChannel : IPowerModeChannel
    {
        private static readonly (string Key, uint Value, string Name, string Description)[] Modes =
        {
            ("disabled", 0, "停用加速", "關閉 Turbo Boost：功耗與溫度最低，效能下降"),
            ("efficient", 3, "高效率加速", "以能源效率優先的加速"),
            ("enabled", 1, "標準加速", "Windows 預設的加速行為"),
            ("aggressive", 2, "積極加速", "盡可能維持最高時脈"),
        };

        private DateTime _lastRefresh;

        public BoostModeChannel(Device device, string? startupKey)
        {
            Device = device;
            StartupKey = startupKey;
            CurrentKey = startupKey;
            Options = Modes.Select(m => new PowerModeOption(m.Key, m.Name, m.Description)).ToList();
        }

        public string Id => $"{Device.Id}/boost-mode";

        public string Name => "CPU 加速策略（Turbo Boost）";

        public string? Description => "Windows 電源計畫的處理器效能提升模式，適用所有 Intel／AMD 處理器";

        public Device Device { get; }

        public bool CanControl => true;

        public IReadOnlyList<PowerModeOption> Options { get; }

        public string? CurrentKey { get; private set; }

        public string? StartupKey { get; }

        public static string? KeyOf(uint value) => Modes.FirstOrDefault(m => m.Value == value).Key ?? (value is 4 or 5 or 6 ? "aggressive" : null);

        public void SetMode(string key)
        {
            var mode = Modes.FirstOrDefault(m => m.Key == key);
            if (mode.Key is null)
            {
                throw new ArgumentException($"未知的模式：{key}", nameof(key));
            }

            PowerPolicy.WriteBoostMode(mode.Value);
            CurrentKey = key;
        }

        public void RefreshIfDue(DateTime nowUtc)
        {
            if (nowUtc - _lastRefresh < TimeSpan.FromSeconds(10))
            {
                return;
            }

            _lastRefresh = nowUtc;
            if (PowerPolicy.TryReadBoostMode(out var ac, out _))
            {
                CurrentKey = KeyOf(ac);
            }
        }
    }
}

internal static class PowerPolicy
{
    private static Guid _subProcessor = new("54533251-82be-4824-96c1-47b60b740d00");
    private static Guid _perfBoostMode = new("be337238-0d82-4146-a960-4f3749d470c7");

    public static bool TryReadBoostMode(out uint ac, out uint dc)
    {
        ac = dc = 0;
        if (!TryGetActiveScheme(out var scheme))
        {
            return false;
        }

        return PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref _subProcessor, ref _perfBoostMode, out ac) == 0
               && PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref _subProcessor, ref _perfBoostMode, out dc) == 0;
    }

    public static void WriteBoostMode(uint value)
    {
        if (!TryGetActiveScheme(out var scheme))
        {
            throw new HardwareException("無法取得目前的電源計畫");
        }

        var r1 = PowerWriteACValueIndex(IntPtr.Zero, ref scheme, ref _subProcessor, ref _perfBoostMode, value);
        var r2 = PowerWriteDCValueIndex(IntPtr.Zero, ref scheme, ref _subProcessor, ref _perfBoostMode, value);
        if (r1 != 0 || r2 != 0)
        {
            throw new HardwareException($"寫入處理器效能提升模式失敗（{r1}/{r2}）");
        }

        var r3 = PowerSetActiveScheme(IntPtr.Zero, ref scheme);
        if (r3 != 0)
        {
            throw new HardwareException($"套用電源計畫失敗（{r3}）");
        }
    }

    private static bool TryGetActiveScheme(out Guid scheme)
    {
        scheme = Guid.Empty;
        if (PowerGetActiveScheme(IntPtr.Zero, out var ptr) != 0 || ptr == IntPtr.Zero)
        {
            return false;
        }

        try
        {
            scheme = Marshal.PtrToStructure<Guid>(ptr);
            return true;
        }
        finally
        {
            LocalFree(ptr);
        }
    }

    [DllImport("powrprof.dll")]
    private static extern uint PowerGetActiveScheme(IntPtr userRootPowerKey, out IntPtr activePolicyGuid);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, out uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerWriteDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subGroupGuid, ref Guid settingGuid, uint value);

    [DllImport("powrprof.dll")]
    private static extern uint PowerSetActiveScheme(IntPtr userRootPowerKey, ref Guid schemeGuid);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr handle);
}
