using System.Net.Sockets;

namespace FanCenter.Web;

/// <summary>
/// 定期讀取 FanCenter 的本機狀態 API，更新 <see cref="StatusStore"/>；每 30 分鐘與結束時把歷史資料存檔。
/// 只在狀態改變時寫記錄（讀不到 ↔ 恢復），不會每次失敗都寫。
/// </summary>
public sealed class StatusPoller : BackgroundService
{
    private static readonly TimeSpan SaveInterval = TimeSpan.FromMinutes(30);

    private readonly WebOptions _options;
    private readonly StatusStore _store;
    private readonly ILogger<StatusPoller> _log;
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, ConnectTimeout = TimeSpan.FromSeconds(2) })
    {
        Timeout = TimeSpan.FromSeconds(5),
    };

    private DateTime _lastSave = DateTime.UtcNow;

    public StatusPoller(WebOptions options, StatusStore store, ILogger<StatusPoller> log)
    {
        _options = options;
        _store = store;
        _log = log;
    }

    public string HistoryPath => Path.Combine(_options.DataDirectory, "history.json.gz");

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            var loaded = _store.Load(HistoryPath, DateTime.UtcNow);
            if (loaded > 0)
            {
                _log.LogInformation("已載入 {Count} 個序列的歷史資料", loaded);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "歷史資料讀取失敗，從頭開始記錄：{Path}", HistoryPath);
        }

        return base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        SaveHistory();
    }

    public override void Dispose()
    {
        _http.Dispose();
        base.Dispose();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _log.LogInformation("開始讀取 FanCenter：{Url}，每 {Seconds} 秒", _options.FanCenterUrl, _options.PollInterval.TotalSeconds);
        using var timer = new PeriodicTimer(_options.PollInterval);
        var failing = false;
        do
        {
            try
            {
                var json = await _http.GetByteArrayAsync(_options.FanCenterUrl, stoppingToken);
                _store.Update(json, DateTime.UtcNow);
                if (failing)
                {
                    failing = false;
                    _log.LogInformation("FanCenter 恢復回應");
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                var message = Describe(ex);
                if (_store.Fail(message, DateTime.UtcNow) || !failing)
                {
                    _log.LogWarning("讀不到 FanCenter：{Message}", message);
                }

                failing = true;
            }

            if (DateTime.UtcNow - _lastSave >= SaveInterval)
            {
                SaveHistory();
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }

    private void SaveHistory()
    {
        _lastSave = DateTime.UtcNow;
        try
        {
            _store.Save(HistoryPath);
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "歷史資料存檔失敗：{Path}", HistoryPath);
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        HttpRequestException { InnerException: SocketException } => "連不上本機狀態 API（FanCenter 沒有執行，或設定頁沒有開啟「提供本機狀態 API」）",
        HttpRequestException { StatusCode: not null } http => $"本機狀態 API 回應 HTTP {(int)http.StatusCode.Value}",
        TaskCanceledException or TimeoutException => "本機狀態 API 逾時沒有回應",
        System.Text.Json.JsonException => "本機狀態 API 回傳的資料無法解析",
        _ => ex.Message,
    };
}
