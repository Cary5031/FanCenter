using System.Buffers.Text;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http.Features;

namespace FanCenter.Web;

/// <summary>入口網站登入的端點：GET 回傳公鑰，POST 收加密的存取金鑰、建立登入後轉到首頁。沒有設定時不建立端點（404）。</summary>
public static class HandoffEndpoint
{
    public const string KeyFileName = "handoff-key.bin";

    private const long MaxBodySize = 16 * 1024;
    private const string FormField = "handoff";
    private static readonly TimeSpan FailureLogInterval = TimeSpan.FromSeconds(10);

    /// <param name="started">服務啟動的時間（測試用）；null 是現在。在這之前可能用過的內容一律不收。</param>
    public static void MapHandoff(this WebApplication app, WebOptions web, AccessGuard guard, DateTimeOffset? started = null)
    {
        var options = web.Handoff;
        if (!options.IsConfigured)
        {
            return;
        }

        if (options.Validate() is { } problem)
        {
            app.Logger.LogError("入口網站登入沒有啟用，設定有問題：{Problem}", problem);
            return;
        }

        if (!HandoffKey.IsSupported)
        {
            app.Logger.LogError("入口網站登入沒有啟用：這個版本的 Windows 不支援 ML-KEM 或 SHA-3");
            return;
        }

        HandoffKey key;
        try
        {
            key = HandoffKey.LoadOrCreate(Path.Combine(web.DataDirectory, KeyFileName));
        }
        catch (Exception ex)
        {
            // 這個功能壞掉時，網頁與原本的登入照常運作
            app.Logger.LogError(ex, "入口網站登入沒有啟用：無法讀取或建立私鑰");
            return;
        }

        app.Lifetime.ApplicationStopped.Register(key.Dispose);
        var verifier = new HandoffVerifier(options, key, guard.CheckKey, started ?? DateTimeOffset.UtcNow);
        var document = new Dictionary<string, object>
        {
            ["v"] = 1,
            ["suite"] = HandoffKey.Suite,
            ["kid"] = key.Kid,
            ["public_key"] = Base64Url.EncodeToString(key.PublicKey),
        };
        var failurePage = FailurePage(options.Portal + options.PortalPage);
        var nextFailureLog = DateTimeOffset.MinValue;

        app.MapGet(options.Path, (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            return Results.Json(document);
        });

        app.MapPost(options.Path, async (HttpContext context) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            var client = guard.ClientAddress(context);
            var failure = Results.Content(failurePage, "text/html", Encoding.UTF8, StatusCodes.Status400BadRequest);
            if (guard.IsLockedOut(client, DateTimeOffset.UtcNow))
            {
                return failure;
            }

            var origin = context.Request.Headers.Origin is [var single] ? single : null;
            var token = origin == options.Portal ? await ReadTokenAsync(context) : null;
            var now = DateTimeOffset.UtcNow;
            var result = verifier.Redeem(origin, token, now);
            if (result == HandoffResult.Key)
            {
                // 這裡也能用來猜金鑰，所以和登入頁共用失敗次數與延遲
                guard.RecordFailure(client, now);
                app.Logger.LogWarning("從入口網站登入失敗（金鑰不正確）：{Client}", client);
                await Task.Delay(800);
                return failure;
            }

            if (result != HandoffResult.Ok)
            {
                // 任何人都能送這種請求，限制記錄的頻率
                if (now >= nextFailureLog)
                {
                    nextFailureLog = now + FailureLogInterval;
                    app.Logger.LogWarning("從入口網站登入失敗（{Reason}）：{Client}", result, client);
                }

                return failure;
            }

            guard.RecordSuccess(client);

            // 瀏覽器原本的登入還能用更久時就保留，不要縮短
            var lifetime = options.SessionLifetime;
            if (!guard.ValidateSession(context.Request.Cookies[AccessGuard.CookieName], now + lifetime))
            {
                context.Response.Cookies.Append(AccessGuard.CookieName, guard.IssueSession(now, lifetime), guard.SessionCookie(now, lifetime));
            }

            app.Logger.LogInformation("從入口網站登入成功：{Client}", client);
            context.Response.Headers.Location = "/";
            return Results.StatusCode(StatusCodes.Status303SeeOther);
        });

        app.Logger.LogInformation("已啟用入口網站登入：{Portal} → {Path}（kid {Kid}）", options.Portal, options.Path, key.Kid);
    }

    /// <summary>讀出表單欄位；格式不對或太大時回傳 null。</summary>
    private static async Task<string?> ReadTokenAsync(HttpContext context)
    {
        var type = context.Request.ContentType?.Split(';')[0].Trim();
        if (!string.Equals(type, "application/x-www-form-urlencoded", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        {
            limit.MaxRequestBodySize = MaxBodySize;
        }

        try
        {
            var form = await context.Request.ReadFormAsync(context.RequestAborted);
            return form[FormField] is [var token] ? token : null;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or BadHttpRequestException)
        {
            return null;
        }
    }

    private static string FailurePage(string portalUrl) =>
        $$"""
        <!doctype html>
        <html lang="zh-Hant">
        <head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><title>無法登入</title>
        <style>body{margin:0;min-height:100vh;display:grid;place-items:center;background:#070b14;color:#dbe7f5;font:16px/1.7 "Segoe UI","Microsoft JhengHei UI",sans-serif;text-align:center}a{color:#3fd8ff}</style></head>
        <body><main><p>連結無效或已過期，請回服務中心重新開啟。</p><p><a href="{{WebUtility.HtmlEncode(portalUrl)}}">回到服務中心</a></p></main></body>
        </html>
        """;
}
