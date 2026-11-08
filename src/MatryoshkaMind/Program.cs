using MatryoshkaMind.Claude;
using MatryoshkaMind.Components;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;
using MatryoshkaMind.Library;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Local, single-user app: listen on loopback only.
var port = Environment.GetEnvironmentVariable("MM_PORT") is { Length: > 0 } p ? p : "5217";
builder.WebHost.UseUrls($"http://localhost:{port}");

builder.Services.AddRazorComponents()
    .AddInteractiveServerComponents(o => o.DetailedErrors = builder.Environment.IsDevelopment());

builder.Services.AddSingleton<AppPaths>();
builder.Services.AddSingleton<SettingsService>();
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

builder.Services.AddMcpServer(o => o.ServerInfo = new() { Name = "matryoshka-library", Version = "1.0" })
    .WithHttpTransport(o => o.Stateless = true)
    .WithTools<LibraryTools>();

var app = builder.Build();

await app.Services.GetRequiredService<SessionStore>().InitializeAsync();

if (!app.Environment.IsDevelopment())
    app.UseExceptionHandler("/Error", createScopeForErrors: true);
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
app.MapRazorComponents<App>().AddInteractiveServerRenderMode();

app.Lifetime.ApplicationStarted.Register(() =>
{
    var addresses = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()?.Addresses;
    var address = addresses?.FirstOrDefault() ?? $"http://localhost:{port}";
    app.Services.GetRequiredService<McpEndpoint>().Configure(address);
});

app.Run();
