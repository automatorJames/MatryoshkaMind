using MatryoshkaMind.Claude;
using MatryoshkaMind.Code;
using MatryoshkaMind.Components;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;
using MatryoshkaMind.Library;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting.WindowsServices;

// As a Windows service the working directory is System32: content (wwwroot, the static-asset manifest)
// must be found beside the exe instead.
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : null,
});
builder.Services.AddWindowsService(o => o.ServiceName = "MatryoshkaMind"); // no-op when not a service; logs to the event log when it is
// Open browser tabs hold live (SignalR) connections that the server would otherwise wait the default 30 s for;
// `net stop` and hotkeys give up around 20 s. Running Claude jobs get the first few seconds to save (below).
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(10));

// Local, single-user app: loopback only. The service passes --urls; a dev run gets launchSettings' URL;
// otherwise MM_PORT or 5217. A second loopback port is for the Cloudflare tunnel, behind a sign-in (RemoteAccess).
var port = Environment.GetEnvironmentVariable("MM_PORT") is { Length: > 0 } p ? p : "5217";
var localUrls = builder.Configuration["urls"] is { Length: > 0 } configured ? configured : $"http://localhost:{port}";
var remotePort = RemoteAccess.ResolvePort(builder.Environment.IsDevelopment());
builder.WebHost.UseUrls($"{localUrls};http://localhost:{remotePort}");
builder.Services.AddSingleton(new RemotePort(remotePort));

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(o => o.DetailedErrors = builder.Environment.IsDevelopment());

var paths = new AppPaths(builder.Environment.IsDevelopment());
paths.AcquireInstanceLock();
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton<SettingsService>();
// Kept with the app's data, so remote sign-ins survive restarts and publishes.
builder.Services.AddDataProtection()
    .SetApplicationName("MatryoshkaMind")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(paths.Root, "keys")));
builder.Services.AddSingleton<RemoteAccess>();
builder.Services.AddDbContextFactory<MmDb>((sp, o) =>
    o.UseSqlite($"Data Source={sp.GetRequiredService<AppPaths>().AppDb}"));

builder.Services.AddSingleton<SessionStore>();
builder.Services.AddSingleton<UsageService>();
builder.Services.AddSingleton<McpEndpoint>();
builder.Services.AddSingleton<ClaudeCli>();
builder.Services.AddSingleton<GlossaryService>();
builder.Services.AddSingleton<Engine>();
builder.Services.AddSingleton<ExportService>();

builder.Services.AddSingleton<LibraryIndex>();
builder.Services.AddSingleton<LibraryIndexer>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LibraryIndexer>());
builder.Services.AddSingleton<SummaryWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<SummaryWorker>());
builder.Services.AddSingleton<NotesService>();
builder.Services.AddSingleton<ProfileService>();

builder.Services.AddSingleton<RepoCatalog>();
builder.Services.AddSingleton<CodeReader>();
builder.Services.AddScoped<ChatPins>(); // one per browser tab (circuit)
builder.Services.AddHttpContextAccessor(); // the code tools read their run's grant from the request

builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "matryoshka-library", Version = "1.0" })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<LibraryTools>()
    .WithTools<CodeTools>();

var app = builder.Build();

await app.Services.GetRequiredService<SessionStore>().InitializeAsync();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
// Requests through the tunnel (the remote port) must be signed in; local ones pass straight through.
var remote = app.Services.GetRequiredService<RemoteAccess>();
app.Use((ctx, next) => remote.GateAsync(ctx, () => next(ctx)));
app.UseStatusCodePagesWithReExecute("/not-found", createScopeForStatusCodePages: true);

// The MCP endpoint is for our own spawned Claude processes only.
app.Use(async (ctx, next) =>
{
    if (ctx.Request.Path.StartsWithSegments(McpEndpoint.Route))
    {
        var expected = "Bearer " + ctx.RequestServices.GetRequiredService<McpEndpoint>().Token;
        if (!string.Equals(ctx.Request.Headers.Authorization, expected, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
    }
    await next();
});

app.UseAntiforgery();
app.MapStaticAssets();
app.MapMcp(McpEndpoint.Route);

// Library documents, opened in the browser. A service can't open Word on the user's desktop (it would start
// invisibly in session 0), so document chips go through here instead. Only indexed documents are served, so
// excluded files (credentials etc.) stay unreachable.
app.MapGet("/library/doc/{id:long}", (long id, LibraryIndex index) =>
{
    var doc = index.Get(id);
    if (doc is null || !File.Exists(doc.Path)) return Results.NotFound();
    var ext = Path.GetExtension(doc.Path).ToLowerInvariant();
    if (ext == ".pdf")
        return Results.File(doc.Path, "application/pdf", enableRangeProcessing: true);
    if (ext is ".docx" or ".doc")
    {
        var type = ext == ".docx" ? "application/vnd.openxmlformats-officedocument.wordprocessingml.document" : "application/msword";
        return Results.File(doc.Path, type, fileDownloadName: doc.Name);
    }
    // Plain text, decoded the same way the index reads it, shown as UTF-8.
    var text = TextExtractor.PlainText(doc.Path) ?? "";
    return Results.Text(text, "text/plain; charset=utf-8");
});

app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
    // Our Claude processes reach the MCP endpoint on the local port; the remote one refuses it.
    var address = addresses?.FirstOrDefault(a => !a.EndsWith($":{remotePort}")) ?? $"http://localhost:{port}";
    app.Services.GetRequiredService<McpEndpoint>().Configure(address);
});

// A stop is graceful: running Claude jobs are stopped and their passages saved as "Stopped".
app.Lifetime.ApplicationStopping.Register(() =>
    app.Services.GetRequiredService<Engine>().ShutdownAsync(TimeSpan.FromSeconds(6)).GetAwaiter().GetResult());

app.Run();
