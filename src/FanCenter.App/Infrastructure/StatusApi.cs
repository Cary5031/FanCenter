using System.Net;
using System.Text;
using FanCenter.Core.Config;
using FanCenter.Core.Diagnostics;
using FanCenter.Core.Engine;

namespace FanCenter.App.Infrastructure;

/// <summary>
/// 本機狀態 API：在 <c>http://127.0.0.1:埠/</c> 回應唯讀查詢，給狀態網頁（FanCenter.Web）等程式讀取。
/// <list type="bullet">
/// <item><c>GET /api/status</c>：<see cref="StatusReport"/> 的 JSON（硬體結構、感測器、風扇、功耗上限、警示）</item>
/// </list>
/// <para>
/// 安全性：只綁定 127.0.0.1，其他電腦連不到；Host 標頭必須是 <c>127.0.0.1:埠</c> 或 <c>localhost:埠</c>，
/// 否則回 421（http.sys 不會替明確位址的前置詞檢查 Host，要自己擋，網頁才無法用 DNS rebinding 讀到）；
/// 沒有 CORS 標頭，其他網站的指令碼也讀不到回應；只有 GET／HEAD，不能修改任何設定。
/// 讀的是引擎已發佈的不可變快照，不碰硬體、不經過控制執行緒；同一份快照的 JSON 只產生一次。
/// </para>
/// </summary>
public sealed class StatusApi : IDisposable
{
    private static readonly byte[] IndexJson = Encoding.UTF8.GetBytes("{\"name\":\"FanCenter\",\"endpoints\":[\"/api/status\"]}");
    private static readonly byte[] NotFoundJson = Encoding.UTF8.GetBytes("{\"error\":\"not found\"}");

    private readonly ControlEngine _engine;
    private readonly ILogSink _log;
    private readonly StatusAppInfo _app;
    private readonly object _gate = new();
    private readonly object _cacheGate = new();
    private HttpListener? _listener;
    private int _port;
    private Cached? _cache;
    private bool _disposed;

    public StatusApi(ControlEngine engine, ILogSink log, StatusAppInfo app)
    {
        _engine = engine;
        _log = log;
        _app = app;
    }

    /// <summary>給設定頁顯示的狀態。</summary>
    public string StateText { get; private set; } = "未啟用";

    public bool Listening
    {
        get
        {
            lock (_gate)
            {
                return _listener is { IsListening: true };
            }
        }
    }

    /// <summary>
    /// 依引擎目前發佈的設定啟動、改連接埠或停止（任何執行緒皆可呼叫）。
    /// 設定在鎖內讀取，多個呼叫同時進行時，最後一個一定套用最新的設定。
    /// </summary>
    public void Refresh()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }

            var config = _engine.Config;
            ApplyLocked(config.StatusApiEnabled, config.StatusApiPort);
        }
    }

    private void ApplyLocked(bool enabled, int port)
    {
        var valid = port is >= 1024 and <= 65535;
        if (enabled && valid && _listener is not null && _port == port)
        {
            return;
        }

        var wasListening = _listener is not null;
        StopLocked();
        if (!enabled)
        {
            StateText = "未啟用";
            if (wasListening)
            {
                _log.Info("本機狀態 API 已停止");
            }

            return;
        }

        if (!valid)
        {
            StateText = $"連接埠 {port} 無效（要在 1024–65535 之間）";
            _log.Warn($"本機狀態 API 未啟動：連接埠 {port} 無效");
            return;
        }

        var listener = new HttpListener { IgnoreWriteExceptions = true };
        listener.Prefixes.Add($"http://127.0.0.1:{port}/");
        try
        {
            listener.Start();
        }
        catch (HttpListenerException ex)
        {
            listener.Close();
            StateText = $"無法使用連接埠 {port}：{ex.Message}";
            _log.Warn($"本機狀態 API 無法啟動（連接埠 {port} 可能被其他程式使用）", ex);
            return;
        }

        _listener = listener;
        _port = port;
        StateText = $"提供中：http://127.0.0.1:{port}/api/status";
        _log.Info($"本機狀態 API 已啟動：http://127.0.0.1:{port}/api/status（只接受本機連線、唯讀）");
        _ = Task.Run(() => AcceptLoopAsync(listener, port));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            StopLocked();
        }
    }

    private void StopLocked()
    {
        var listener = _listener;
        _listener = null;
        if (listener is null)
        {
            return;
        }

        try
        {
            listener.Stop();
            listener.Close();
        }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
        {
        }
    }

    private async Task AcceptLoopAsync(HttpListener listener, int port)
    {
        while (listener.IsListening)
        {
            HttpListenerContext context;
            try
            {
                context = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (!listener.IsListening)
            {
                return; // 已停止
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (HttpListenerException ex)
            {
                _log.Warn("本機狀態 API 接收連線失敗", ex);
                await Task.Delay(1000).ConfigureAwait(false);
                continue;
            }

            _ = Task.Run(() => Handle(context, port));
        }
    }

    private void Handle(HttpListenerContext context, int port)
    {
        var response = context.Response;
        try
        {
            var method = context.Request.HttpMethod;
            response.Headers["Cache-Control"] = "no-store";
            response.Headers["X-Content-Type-Options"] = "nosniff";
            if (method is not ("GET" or "HEAD"))
            {
                response.StatusCode = (int)HttpStatusCode.MethodNotAllowed;
                response.Headers["Allow"] = "GET, HEAD";
                response.Close();
                return;
            }

            if (!IsLocalHost(context.Request.Headers["Host"], port))
            {
                response.StatusCode = (int)HttpStatusCode.MisdirectedRequest;
                response.Close();
                return;
            }

            var path = (context.Request.Url?.AbsolutePath ?? "/").TrimEnd('/');
            byte[] body;
            switch (path)
            {
                case "/api/status":
                    body = ReportJson();
                    break;
                case "":
                    body = IndexJson;
                    break;
                default:
                    response.StatusCode = (int)HttpStatusCode.NotFound;
                    body = NotFoundJson;
                    break;
            }

            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = body.Length;
            if (method == "GET")
            {
                response.OutputStream.Write(body);
            }

            response.Close();
        }
        catch (Exception ex)
        {
            _log.Debug($"本機狀態 API 回應失敗：{ex.Message}");
            try
            {
                response.Abort();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <summary>只接受指向本機的 Host（擋 DNS rebinding：惡意網域解析到 127.0.0.1 時，Host 會是那個網域）。</summary>
    internal static bool IsLocalHost(string? host, int port) =>
        string.Equals(host, $"127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase)
        || string.Equals(host, $"localhost:{port}", StringComparison.OrdinalIgnoreCase);

    private byte[] ReportJson()
    {
        var snapshot = _engine.LastSnapshot;
        var layout = _engine.Layout;
        var config = _engine.Config;
        lock (_cacheGate)
        {
            if (_cache is { } c && ReferenceEquals(c.Snapshot, snapshot) && ReferenceEquals(c.Layout, layout) && ReferenceEquals(c.Config, config))
            {
                return c.Json;
            }
        }

        var json = StatusReport.Build(layout, snapshot, config, _app).ToUtf8Json();
        lock (_cacheGate)
        {
            _cache = new Cached(snapshot, layout, config, json);
        }

        return json;
    }

    private sealed record Cached(EngineSnapshot? Snapshot, HardwareLayout Layout, AppConfig Config, byte[] Json);
}
