using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using MatryoshkaMind.Claude;
using Microsoft.AspNetCore.DataProtection;

namespace MatryoshkaMind.Core;

/// <summary>
/// Reaching MatryoshkaMind from elsewhere, through a Cloudflare Tunnel. The app serves two loopback ports: the usual
/// one (5217) is this computer's and needs nothing, and the remote one (5219) is where cloudflared connects. Every
/// request on the remote port must carry a sign-in cookie, got with the password set in Settings on this computer;
/// with remote access off or no password set, the remote port refuses everything. Which port a request came in on
/// is the whole test: headers can't make a remote request look local.
/// </summary>
public sealed class RemoteAccess
{
    public const string CookieName = "mm_remote";
    public const string SignInPath = "/signin";
    public const string SignOutPath = "/signout";
    public const int MinPasswordLength = 12;
    public static readonly TimeSpan SessionLength = TimeSpan.FromDays(30);

    private const int MaxFailures = 5;
    private static readonly TimeSpan FailureWindow = TimeSpan.FromMinutes(15);

    private readonly SettingsService _settings;
    private readonly IDataProtector _protector;
    private readonly ConcurrentDictionary<string, Failures> _failures = new();

    public RemoteAccess(SettingsService settings, IDataProtectionProvider protection, RemotePort port)
    {
        _settings = settings;
        _protector = protection.CreateProtector("MatryoshkaMind.RemoteSession.v1");
        Port = port.Value;
    }

    /// <summary>The loopback port cloudflared connects to.</summary>
    public int Port { get; }

    /// <summary>The remote port: MM_REMOTE_PORT, else 5219 (5220 for a development run, beside the service).</summary>
    public static int ResolvePort(bool development) =>
        int.TryParse(Environment.GetEnvironmentVariable("MM_REMOTE_PORT"), out var p) && p is > 0 and < 65536 ? p
        : development ? 5220 : 5219;

    public bool IsRemote(HttpContext ctx) => ctx.Connection.LocalPort == Port;

    /// <summary>Remote access is on and has a password: the remote port lets people sign in.</summary>
    public bool IsOpen => _settings.Current is { RemoteAccessEnabled: true, RemotePasswordHash.Length: > 0 };

    // ---- passwords -------------------------------------------------------------------------------------------

    private const int Iterations = 210_000;

    public static string HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2-sha256${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(hash)}";
    }

    public static bool VerifyPassword(string password, string stored)
    {
        var parts = stored.Split('$');
        if (parts.Length != 4 || parts[0] != "pbkdf2-sha256" || !int.TryParse(parts[1], out var iterations)) return false;
        try
        {
            var salt = Convert.FromBase64String(parts[2]);
            var expected = Convert.FromBase64String(parts[3]);
            var actual = Rfc2898DeriveBytes.Pbkdf2(password, salt, iterations, HashAlgorithmName.SHA256, expected.Length);
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        catch (FormatException)
        {
            return false;
        }
    }

    /// <summary>Sets the password (and signs every remote session out). Returns an error, or null.</summary>
    public string? SetPassword(string password, string confirm)
    {
        if (password.Length < MinPasswordLength) return $"Use at least {MinPasswordLength} characters.";
        if (password != confirm) return "The two passwords differ.";
        var hash = HashPassword(password);
        _settings.Update(s => { s.RemotePasswordHash = hash; s.RemoteSessionEpoch++; });
        return null;
    }

    /// <summary>Every remote sign-in so far stops working; open tabs keep their live connection until reloaded.</summary>
    public void SignOutEverywhere() => _settings.Update(s => s.RemoteSessionEpoch++);

    // ---- sessions ----------------------------------------------------------------------------------------------

    public bool IsSignedIn(HttpContext ctx)
    {
        if (!ctx.Request.Cookies.TryGetValue(CookieName, out var cookie) || string.IsNullOrEmpty(cookie)) return false;
        try
        {
            var parts = _protector.Unprotect(cookie).Split('|');
            return parts.Length == 2
                && int.TryParse(parts[0], out var epoch) && epoch == _settings.Current.RemoteSessionEpoch
                && long.TryParse(parts[1], out var expires) && DateTime.UtcNow.Ticks < expires;
        }
        catch (CryptographicException)
        {
            return false;
        }
    }

    private void IssueCookie(HttpContext ctx)
    {
        var expires = DateTime.UtcNow + SessionLength;
        var value = _protector.Protect($"{_settings.Current.RemoteSessionEpoch}|{expires.Ticks}");
        ctx.Response.Cookies.Append(CookieName, value, new CookieOptions
        {
            HttpOnly = true,
            Secure = true, // the browser sees https (Cloudflare's edge); cloudflared talks plain http to us on loopback
            SameSite = SameSiteMode.Lax,
            Path = "/",
            Expires = expires,
            IsEssential = true,
        });
    }

    /// <summary>The visitor's address as Cloudflare saw it (every remote request arrives from cloudflared on loopback).</summary>
    private static string ClientKey(HttpContext ctx) =>
        ctx.Request.Headers["CF-Connecting-IP"].ToString() is { Length: > 0 } ip ? ip : ctx.Connection.RemoteIpAddress?.ToString() ?? "?";

    private sealed class Failures
    {
        public int Count;
        public DateTime First;
    }

    private bool LockedOut(string key) =>
        _failures.TryGetValue(key, out var f) && f.Count >= MaxFailures && DateTime.UtcNow - f.First < FailureWindow;

    private void RecordFailure(string key) =>
        _failures.AddOrUpdate(key, _ => new Failures { Count = 1, First = DateTime.UtcNow }, (_, f) =>
        {
            if (DateTime.UtcNow - f.First >= FailureWindow) { f.Count = 0; f.First = DateTime.UtcNow; }
            f.Count++;
            return f;
        });

    // ---- the gate ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Middleware: passes local requests straight through; on the remote port, serves sign-in and sign-out and lets
    /// only signed-in requests on.
    /// </summary>
    public async Task GateAsync(HttpContext ctx, Func<Task> next)
    {
        if (!IsRemote(ctx))
        {
            // The local port answers only to localhost names, so a web page can't reach it by pointing a domain of
            // its own at 127.0.0.1 (DNS rebinding). The remote port takes the tunnel's public hostname instead, and
            // the sign-in guards it.
            if (!IsLocalHostName(ctx.Request.Host.Host))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("Bad Request - Invalid Hostname");
                return;
            }
            await next();
            return;
        }

        ctx.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        ctx.Response.Headers["Referrer-Policy"] = "same-origin";
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        var path = ctx.Request.Path;

        // Our own Claude processes' tools are never reachable from outside, signed in or not.
        if (path.StartsWithSegments(McpEndpoint.Route)) { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return; }

        if (!IsOpen)
        {
            ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await Page(ctx, "Remote access is off",
                "<p>Turn it on, and set its password, in <b>Settings → Remote access</b> on the computer MatryoshkaMind runs on.</p>");
            return;
        }

        if (path.Equals(SignOutPath, StringComparison.OrdinalIgnoreCase))
        {
            ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Path = "/", Secure = true, SameSite = SameSiteMode.Lax });
            ctx.Response.Redirect(SignInPath);
            return;
        }

        if (path.Equals(SignInPath, StringComparison.OrdinalIgnoreCase))
        {
            await SignInAsync(ctx);
            return;
        }

        if (IsSignedIn(ctx) || path.Equals("/favicon.svg", StringComparison.OrdinalIgnoreCase)) { await next(); return; }

        if (HttpMethods.IsGet(ctx.Request.Method) && !path.StartsWithSegments("/_blazor") && !path.StartsWithSegments("/_framework"))
        {
            var back = ctx.Request.Path + ctx.Request.QueryString;
            ctx.Response.Redirect($"{SignInPath}?r={Uri.EscapeDataString(back)}");
            return;
        }
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
    }

    private async Task SignInAsync(HttpContext ctx)
    {
        var back = SafeReturn(ctx.Request.Query["r"].ToString());
        if (HttpMethods.IsGet(ctx.Request.Method))
        {
            if (IsSignedIn(ctx)) { ctx.Response.Redirect(back); return; }
            await SignInPage(ctx, back, null);
            return;
        }
        if (!HttpMethods.IsPost(ctx.Request.Method) || !ctx.Request.HasFormContentType)
        {
            ctx.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            return;
        }

        var key = ClientKey(ctx);
        if (LockedOut(key))
        {
            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            await SignInPage(ctx, back, "Too many wrong passwords. Try again in a quarter of an hour.");
            return;
        }
        var form = await ctx.Request.ReadFormAsync();
        back = SafeReturn(form["r"].ToString());
        var password = form["password"].ToString();
        if (password.Length > 0 && VerifyPassword(password, _settings.Current.RemotePasswordHash))
        {
            _failures.TryRemove(key, out _);
            IssueCookie(ctx);
            ctx.Response.Redirect(back);
            return;
        }
        RecordFailure(key);
        await Task.Delay(TimeSpan.FromMilliseconds(600)); // a guess costs time
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await SignInPage(ctx, back, "That isn't the password.");
    }

    internal static bool IsLocalHostName(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host is "127.0.0.1" or "[::1]" or "::1";

    /// <summary>Only a path on this site: never somewhere else (an open redirect).</summary>
    internal static string SafeReturn(string? r) =>
        r is { Length: > 0 } && r[0] == '/' && !r.StartsWith("//") && !r.StartsWith("/\\") && !r.Contains("://") ? r : "/";

    private static Task SignInPage(HttpContext ctx, string back, string? error) =>
        Page(ctx, "Sign in", $"""
            <form method="post" action="{SignInPath}">
              <input type="hidden" name="r" value="{WebUtility.HtmlEncode(back)}" />
              <input type="password" name="password" placeholder="Password" autocomplete="current-password" autofocus required />
              <button type="submit">Sign in</button>
              {(error is null ? "" : $"<p class=\"err\">{WebUtility.HtmlEncode(error)}</p>")}
            </form>
            """);

    private static async Task Page(HttpContext ctx, string title, string body)
    {
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync($$"""
            <!DOCTYPE html>
            <html lang="en"><head><meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1" />
            <title>{{title}} · MatryoshkaMind</title>
            <link rel="icon" href="/favicon.svg" />
            <style>
              html, body { margin: 0; min-height: 100%; background: #16100e; color: #f3e6d4; font: 16px/1.5 system-ui, sans-serif; }
              main { max-width: 340px; margin: 18vh auto 0; padding: 0 20px; }
              h1 { font: 500 1.6rem Georgia, serif; margin: 0 0 18px; }
              h1 em { color: #d9a441; }
              form { display: flex; flex-direction: column; gap: 10px; }
              input, button { font: inherit; padding: .7rem .9rem; border-radius: 10px; border: 1px solid #4a3a30; background: #221915; color: inherit; }
              button { background: #c8402e; border-color: #c8402e; color: #fff; font-weight: 600; cursor: pointer; }
              .err { color: #f08a6e; margin: 4px 0 0; }
              p { color: #c9b8a3; }
            </style></head>
            <body><main><h1>Matryoshka<em>Mind</em></h1>{{body}}</main></body></html>
            """);
    }
}

/// <summary>The remote port, settled before the host is built (Kestrel needs it for its addresses).</summary>
public sealed record RemotePort(int Value);
