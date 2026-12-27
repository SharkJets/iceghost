using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Iceghost.Api.Data;
using Iceghost.Contracts;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Iceghost.Api.Endpoints;

public static class UiEndpoints
{
    public sealed record LoginBody(string? Password);
    public sealed record MessageBody(string? Text, string? Image = null, string? ImageType = null);
    public sealed record StartBody(long MachineId, string? Runtime, string? Cwd, string? Text, string? Permission = null, string? Image = null, string? ImageType = null);
    public sealed record AnswerBody(string? AskId, bool? Allow);
    public sealed record NameBody(string? Name);
    public sealed record MachineBody(string? Name);
    public sealed record NotifyBody(bool NeedsInput, bool Done);

    const int MaxImage = 3 * 1024 * 1024;

    /// <summary>Null when the text and optional screenshot can be sent.</summary>
    static IResult? MessageProblem(string text, string? image, string? imageType, out byte[]? img)
    {
        img = null;
        if (text.Length > 100_000) return Results.BadRequest();
        if (image is not null) return ImageOk(image, imageType, out img, out var why) ? null : Results.Json(new { error = why }, statusCode: 400);
        return string.IsNullOrWhiteSpace(text) ? Results.BadRequest() : null;
    }

    /// <summary>Allowlisted type, valid base64, size cap, and magic bytes that match the declared type.</summary>
    static bool ImageOk(string b64, string? type, out byte[]? bytes, out string why)
    {
        bytes = null; why = "";
        if (type is not ("image/png" or "image/jpeg" or "image/gif" or "image/webp")) { why = "unsupported image type"; return false; }
        if (b64.Length > MaxImage / 3 * 4 + 4) { why = "image too large (max 3 MB)"; return false; }
        Span<byte> buf = new byte[b64.Length / 4 * 3 + 3];
        if (!Convert.TryFromBase64String(b64, buf, out var n)) { why = "image is not valid base64"; return false; }
        if (n > MaxImage) { why = "image too large (max 3 MB)"; return false; }
        if (Attachment.Ext(type, buf[..n]) is null) { why = "image content does not match its type"; return false; }
        bytes = buf[..n].ToArray();
        return true;
    }

    /// <summary>Claim value binding a cookie to the current admin password (rotating it kills old cookies).</summary>
    public static string PasswordTag(string? password) =>
        Convert.ToHexString(SHA256.HashData([.. "iceghost-pwv:"u8, .. SHA256.HashData(Encoding.UTF8.GetBytes(password ?? ""))]), 0, 16);

    public static IEndpointRouteBuilder MapUiEndpoints(this IEndpointRouteBuilder app)
    {
        var password = app.ServiceProvider.GetRequiredService<IConfiguration>()["ICEGHOST_ADMIN_PASSWORD"];
        if (string.IsNullOrEmpty(password) || password.Length < 12)
            throw new InvalidOperationException("ICEGHOST_ADMIN_PASSWORD must be set (12+ chars)");
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(password));
        var scheme = CookieAuthenticationDefaults.AuthenticationScheme;

        app.MapPost("/api/login", async (HttpContext ctx, LoginBody? body) =>
        {
            var given = SHA256.HashData(Encoding.UTF8.GetBytes(body?.Password ?? ""));
            if (!CryptographicOperations.FixedTimeEquals(given, expected)) return Results.Unauthorized();
            var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, "admin"), new Claim("pwv", PasswordTag(password))], scheme));
            await ctx.SignInAsync(scheme, user, new AuthenticationProperties { IsPersistent = true });
            return Results.NoContent();
        }).RequireRateLimiting("login");

        var api = app.MapGroup("/api").RequireAuthorization();
        static IResult Json(object? v, int status = 200) => Results.Json(v, IceJson.Options, statusCode: status);

        api.MapPost("/logout", async (HttpContext ctx) =>
        {
            await ctx.SignOutAsync(scheme);
            return Results.NoContent();
        });

        api.MapGet("/sessions", (IceStore s) => Json(s.ListSessions(DateTimeOffset.UtcNow)));
        api.MapGet("/sessions/{machineId:long}/{sessionId}", (IceStore s, long machineId, string sessionId) =>
            s.GetSession(machineId, sessionId, DateTimeOffset.UtcNow) is { } d ? Json(d) : Results.NotFound());
        api.MapPost("/sessions/{machineId:long}/{sessionId}/messages", (IceStore s, long machineId, string sessionId, MessageBody? body) =>
        {
            var text = body?.Text ?? "";
            if (MessageProblem(text, body?.Image, body?.ImageType, out var img) is { } bad) return bad;
            try
            {
                return s.Enqueue(machineId, sessionId, text, DateTimeOffset.UtcNow, img, body?.ImageType) is { } id
                    ? Json(new { id }, 202) : Results.NotFound();
            }
            catch (MachineOfflineException e) { return Json(new { error = e.Message }, 409); }
        });

        api.MapPost("/sessions", (IceStore s, StartBody? body) =>
        {
            var text = body?.Text ?? "";
            if (MessageProblem(text, body?.Image, body?.ImageType, out var img) is { } bad) return bad;
            Runtime? rt = body!.Runtime switch { "claude" => Runtime.Claude, "codex" => Runtime.Codex, "pi" => Runtime.Pi, _ => null };
            if (rt is null || string.IsNullOrEmpty(body.Cwd)) return Results.BadRequest();
            try
            {
                return s.StartSession(body.MachineId, rt.Value, body.Cwd, text, string.IsNullOrEmpty(body.Permission) ? null : body.Permission, DateTimeOffset.UtcNow, img, body.ImageType) is { } id
                    ? Json(new { sessionId = id }, 202) : Results.NotFound();
            }
            catch (Exception e) when (e is MachineOfflineException or RefusedException) { return Json(new { error = e.Message }, 409); }
        });

        api.MapPost("/sessions/{machineId:long}/{sessionId}/answer", (IceStore s, long machineId, string sessionId, AnswerBody? body) =>
        {
            if (string.IsNullOrEmpty(body?.AskId) || body.Allow is not { } allow) return Results.BadRequest();
            try { return s.Answer(machineId, sessionId, body.AskId, allow, DateTimeOffset.UtcNow) ? Results.StatusCode(202) : Results.NotFound(); }
            catch (Exception e) when (e is MachineOfflineException or RefusedException) { return Json(new { error = e.Message }, 409); }
        });

        api.MapPut("/sessions/{machineId:long}/{sessionId}/name", (IceStore s, long machineId, string sessionId, NameBody? body) =>
        {
            var name = body?.Name?.Trim();
            if (name is { Length: > 100 }) return Results.BadRequest();
            return s.RenameSession(machineId, sessionId, name) ? Results.NoContent() : Results.NotFound();
        });

        api.MapPost("/sessions/{machineId:long}/{sessionId}/commands/{id:long}/dismiss", (IceStore s, long machineId, string sessionId, long id) =>
            s.Dismiss(machineId, sessionId, id) ? Results.NoContent() : Results.NotFound());

        api.MapGet("/machines",(IceStore s) => Json(s.ListMachines()));
        api.MapPost("/machines", (IceStore s, MachineBody? body) =>
        {
            var name = body?.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 100) return Results.BadRequest();
            var (id, token) = s.CreateMachine(name);
            return Json(new { id, token }, 201);
        });
        api.MapPut("/machines/{id:long}/notify", (IceStore s, long id, NotifyBody? body) =>
            body is null ? Results.BadRequest() : s.SetNotify(id, body.NeedsInput, body.Done) ? Results.NoContent() : Results.NotFound());
        api.MapGet("/config", (TelegramNotifier tg) => Json(new { telegram = tg.Enabled }));
        api.MapDelete("/machines/{id:long}", (IceStore s, long id) =>
            s.DeleteMachine(id) ? Results.NoContent() : Results.NotFound());

        return app;
    }
}
