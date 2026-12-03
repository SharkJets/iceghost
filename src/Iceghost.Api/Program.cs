using System.Threading.RateLimiting;
using Iceghost.Api.Data;
using Iceghost.Api.Endpoints;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;

Iceghost.Api.DotEnv.Load();
var builder = WebApplication.CreateBuilder(args);
var dev = Environment.GetEnvironmentVariable("ICEGHOST_DEV") == "1";

builder.WebHost.ConfigureKestrel(k => k.Limits.MaxRequestBodySize = 8 * 1024 * 1024);

var dataDir = Environment.GetEnvironmentVariable("ICEGHOST_DATA") ?? "./data";
Directory.CreateDirectory(dataDir);
builder.Services.AddSingleton(new IceStore(Path.Combine(dataDir, "iceghost.db")));
builder.Services.AddHttpClient("telegram").RemoveAllLoggers(); // the default logger prints request URLs, which carry the bot token
builder.Services.AddSingleton<Iceghost.Api.TelegramNotifier>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Iceghost.Api.TelegramNotifier>());
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")))
    .SetApplicationName("iceghost");

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(o =>
    {
        o.Cookie.Name = "ig_auth";
        o.Cookie.HttpOnly = true;
        o.Cookie.SecurePolicy = dev ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.SlidingExpiration = true;
        o.Events.OnValidatePrincipal = async ctx =>
        {
            var cur = UiEndpoints.PasswordTag(ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>()["ICEGHOST_ADMIN_PASSWORD"]);
            if (ctx.Principal?.FindFirst("pwv")?.Value != cur)
            {
                ctx.RejectPrincipal();
                await ctx.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            }
        };
        o.Events.OnRedirectToLogin = ctx =>
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return Task.CompletedTask;
        };
    });
builder.Services.AddAuthorization();

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // 5 tries a minute per client, so one caller can no longer lock the admin out. Behind ingress-nginx the client is
    // X-Real-IP (nginx sets it from CF-Connecting-IP); without a proxy, the socket address. Anyone who can reach the app
    // directly can forge X-Real-IP to dodge their own bucket, so a shared cap still bounds the total.
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(LoginClient(ctx),
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 5, Window = TimeSpan.FromMinutes(1) }));
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        ctx.Request.Path.StartsWithSegments("/api/login")
            ? RateLimitPartition.GetFixedWindowLimiter("login-all", _ => new FixedWindowRateLimiterOptions { PermitLimit = 60, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter(""));
});

var app = builder.Build();

// CSRF defence in depth on top of SameSite=Lax: reject cross-site browser mutations of /api.
app.Use(async (ctx, next) =>
{
    var r = ctx.Request;
    if (!HttpMethods.IsGet(r.Method) && !HttpMethods.IsHead(r.Method) && !HttpMethods.IsOptions(r.Method)
        && r.Path.StartsWithSegments("/api")
        && r.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin" && site != "none")
    {
        ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
        return;
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();
app.UseAuthentication();
app.UseAuthorization();
app.UseRateLimiter();

app.MapGet("/healthz", () => Results.Text("ok"));
app.MapRunnerEndpoints();
app.MapUiEndpoints();
app.MapFallbackToFile("index.html");

app.Run();

public partial class Program
{
    static string LoginClient(HttpContext ctx) =>
        ctx.Request.Headers["X-Real-IP"].FirstOrDefault() is { Length: > 0 and <= 64 } ip ? ip : ctx.Connection.RemoteIpAddress?.ToString() ?? "";
}
