using System.Net;
using System.Reflection;
using System.Text.Json;
using FanCenter.Web;
using Microsoft.AspNetCore.ResponseCompression;
using Microsoft.Extensions.Logging.EventLog;

// FanCenter 狀態網頁：唯讀、有登入驗證。只綁定 127.0.0.1，對外由 Cloudflare Tunnel 等反向代理轉入。
try
{
    Console.OutputEncoding = System.Text.Encoding.UTF8; // 主控台執行時中文記錄不變亂碼；以服務執行時沒有主控台
}
catch (IOException)
{
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory, // 以服務執行時目前目錄是 System32
});

// 資料夾的 settings.json 蓋過 appsettings.json（更新時會被換掉），命令列參數仍然最優先
var dataDirectory = (builder.Configuration.GetSection(WebOptions.Section).Get<WebOptions>() ?? new WebOptions()).DataDirectory;
builder.Configuration
    .AddJsonFile(Path.Combine(Path.GetFullPath(dataDirectory), WebOptions.SettingsFileName), optional: true, reloadOnChange: false)
    .AddCommandLine(args);

var options = builder.Configuration.GetSection(WebOptions.Section).Get<WebOptions>() ?? new WebOptions();
builder.Services.AddSingleton(options);
builder.Services.AddWindowsService(o => o.ServiceName = "FanCenterWeb");
builder.Services.Configure<EventLogSettings>(s => s.SourceName = "FanCenterWeb");
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Listen(IPAddress.Loopback, options.Port);
});
builder.Services.AddResponseCompression(o =>
{
    o.EnableForHttps = true;
    o.Providers.Add<BrotliCompressionProvider>();
    o.Providers.Add<GzipCompressionProvider>();
});
builder.Services.AddSingleton<AccessGuard>();
builder.Services.AddSingleton<StatusStore>();
builder.Services.AddHostedService<StatusPoller>();

var app = builder.Build();
var service = new ServiceInfo(
    Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "?",
    string.IsNullOrWhiteSpace(options.Title) ? Environment.MachineName : options.Title.Trim(),
    DateTime.UtcNow,
    options.PollInterval.TotalSeconds);
var guard = app.Services.GetRequiredService<AccessGuard>();
var store = app.Services.GetRequiredService<StatusStore>();

app.Use(async (context, next) =>
{
    // 經由反向代理以 http 連入時轉到 https：金鑰不會以明文傳送，瀏覽器也才會保存 Secure Cookie
    var scheme = guard.ForwardedScheme(context);
    if (scheme == "http")
    {
        var request = context.Request;
        context.Response.Redirect($"https://{request.Host}{request.PathBase}{request.Path}{request.QueryString}", permanent: true, preserveMethod: true);
        return;
    }

    var headers = context.Response.Headers;
    if (scheme == "https")
    {
        headers.StrictTransportSecurity = "max-age=31536000";
    }

    headers["X-Content-Type-Options"] = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers["X-Frame-Options"] = "DENY";
    headers["Content-Security-Policy"] =
        "default-src 'self'; script-src 'self'; style-src 'self' 'unsafe-inline'; img-src 'self' data:; connect-src 'self'; "
        + "frame-ancestors 'none'; base-uri 'none'; form-action 'self'";
    await next();
});
app.UseResponseCompression();

// 首頁的 app.js／app.css 帶內容雜湊，更新後瀏覽器一定拿到新版（見 IndexPage）
var indexHtml = IndexPage.Load(app.Environment.WebRootPath);
if (indexHtml is not null)
{
    app.Use(async (context, next) =>
    {
        var request = context.Request;
        if ((request.Path.Value is "/" or "/index.html") && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)))
        {
            context.Response.ContentType = "text/html; charset=utf-8";
            context.Response.Headers.CacheControl = "no-cache";
            if (HttpMethods.IsGet(request.Method))
            {
                await context.Response.Body.WriteAsync(indexHtml);
            }

            return;
        }

        await next();
    });
}

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.CacheControl = "no-cache",
});

// 給外部監看服務用：不需登入，只回答服務與 FanCenter 是否正常，不含任何感測器數值
app.MapGet("/healthz", () => Results.Json(new { ok = true, fanCenter = store.State(DateTime.UtcNow) }));

app.MapPost("/api/login", async (HttpContext context) =>
{
    var now = DateTimeOffset.UtcNow;
    var client = guard.ClientAddress(context);
    if (guard.IsLockedOut(client, now))
    {
        return Results.Json(new { error = "嘗試次數過多，請 15 分鐘後再試" }, statusCode: StatusCodes.Status429TooManyRequests);
    }

    if (!context.Request.HasJsonContentType())
    {
        return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
    }

    LoginRequest? body;
    try
    {
        body = await context.Request.ReadFromJsonAsync<LoginRequest>(new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }
    catch (JsonException)
    {
        body = null;
    }

    if (body?.Key is null || !guard.CheckKey(body.Key))
    {
        guard.RecordFailure(client, now);
        app.Logger.LogWarning("登入失敗：{Client}", client);
        await Task.Delay(800);
        return Results.Json(new { error = "金鑰不正確" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    guard.RecordSuccess(client);
    context.Response.Cookies.Append(AccessGuard.CookieName, guard.IssueSession(now), guard.SessionCookie(now));
    app.Logger.LogInformation("登入成功：{Client}", client);
    return Results.NoContent();
});

app.MapPost("/api/logout", (HttpContext context) =>
{
    context.Response.Cookies.Delete(AccessGuard.CookieName, new CookieOptions { Path = "/", Secure = true, HttpOnly = true, SameSite = SameSiteMode.Lax });
    return Results.NoContent();
});

app.MapHandoff(options, guard);

var api = app.MapGroup("/api").AddEndpointFilter(async (ctx, next) =>
{
    if (!guard.IsAuthorized(ctx.HttpContext))
    {
        return Results.Json(new { error = "需要登入" }, statusCode: StatusCodes.Status401Unauthorized);
    }

    ctx.HttpContext.Response.Headers.CacheControl = "no-store";
    return await next(ctx);
});

api.MapGet("/status", () => Results.Bytes(store.StatusJson(service, DateTime.UtcNow), "application/json; charset=utf-8"));

api.MapGet("/history", (string? ids, int? seconds) =>
{
    var list = (ids ?? string.Empty)
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(id => id.Length <= 300)
        .Take(60)
        .ToList();
    return Results.Bytes(store.HistoryJson(list, seconds ?? 600, DateTime.UtcNow), "application/json; charset=utf-8");
});

app.Logger.LogInformation("FanCenter 狀態網頁 {Version}：http://127.0.0.1:{Port}/（存取金鑰：{KeyPath}）", service.Version, options.Port, guard.KeyPath);
app.Run();

internal sealed record LoginRequest(string? Key);
