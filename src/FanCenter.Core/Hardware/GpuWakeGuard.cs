namespace FanCenter.Core.Hardware;

/// <summary>
/// 決定一張 GPU 這個週期要不要輪詢，避免監控程式反覆喚醒休眠中的筆電獨顯
/// （執行期 D3／RTD3：每次被查詢就得重新上電，實測一次要 0.5 秒以上，還會持續耗電發熱）。
/// <list type="bullet">
/// <item>D3 休眠中：一律不輪詢——任何查詢都會叫醒它，而休眠中的卡溫度與功耗本來就不重要。</item>
/// <item>有 FanCenter 可控通道（風扇、功耗上限）的卡：醒著就每週期輪詢，控制需要即時資料。</item>
/// <item>只供監控的卡、醒著且忙碌：每週期輪詢。</item>
/// <item>只供監控的卡、醒著但閒置：不主動輪詢，讓它回到休眠；只有在它「自己」持續醒著
/// （有別的程式在用）時才再讀一次確認負載，間隔逐次加倍，最長 <see cref="MaxIdleGap"/>。</item>
/// </list>
/// 狀態讀不到（null）時視為醒著、每週期輪詢，行為與沒有這個保護時相同。
/// </summary>
public sealed class GpuWakeGuard
{
    /// <summary>醒著超過這麼久（且距離我們上次讀取也超過）才算「不是被我們叫醒的」。</summary>
    public static readonly TimeSpan SustainedWake = TimeSpan.FromSeconds(3);

    /// <summary>閒置時確認負載的最長間隔。</summary>
    public static readonly TimeSpan MaxIdleGap = TimeSpan.FromSeconds(12);

    /// <summary>GPU 使用率不高於此值視為閒置（%）。</summary>
    public const double IdleUtilization = 5;

    private DateTime? _awakeSince;
    private DateTime _lastPoll = DateTime.MinValue;
    private TimeSpan _idleGap = SustainedWake;

    /// <summary>最近一次讀到的狀態是 D3。</summary>
    public bool Sleeping { get; private set; }

    /// <summary>最近一次輪詢時 GPU 閒置。</summary>
    public bool Idle { get; private set; }

    /// <param name="dState">目前的 D 狀態：0＝D0（運作）… 3＝D3（休眠）；null＝無法判斷。</param>
    /// <param name="controlled">這張卡有 FanCenter 可控的通道，控制需要即時資料。</param>
    /// <param name="now">目前時間。</param>
    public bool ShouldPoll(int? dState, bool controlled, DateTime now)
    {
        if (dState == 3)
        {
            Sleeping = true;
            _awakeSince = null;
            _idleGap = SustainedWake;
            return false;
        }

        Sleeping = false;
        _awakeSince ??= now;
        if (controlled || !Idle || dState is null)
        {
            return true;
        }

        return now - _awakeSince.Value >= SustainedWake && now - _lastPoll >= _idleGap;
    }

    /// <summary>輪詢完成後回報 GPU 使用率（%）；null＝讀不到，視為忙碌以免漏看負載。</summary>
    public void Polled(double? utilization, DateTime now)
    {
        var wasIdle = Idle;
        _lastPoll = now;
        Idle = utilization is double u && u <= IdleUtilization;
        _idleGap = Idle && wasIdle
            ? TimeSpan.FromTicks(Math.Min(_idleGap.Ticks * 2, MaxIdleGap.Ticks))
            : SustainedWake;
    }
}
