using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MatryoshkaMind.Code;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Claude;

/// <summary>
/// The in-process MCP server that exposes the user's library to spawned Claude runs.
/// Bound to localhost and guarded by a per-launch bearer token.
/// </summary>
public sealed class McpEndpoint(AppPaths paths)
{
    public const string ServerName = "library";
    public const string Route = "/mcp";

    public const string GrantHeader = "X-MM-Code-Grant";

    private readonly ConcurrentDictionary<string, IReadOnlyList<RepoRef>> _grants = new();

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public string? Url { get; private set; }
    public bool IsReady => Url is not null;

    public void Configure(string baseAddress)
    {
        var uri = new Uri(baseAddress.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost").Replace("+", "localhost").Replace("*", "localhost"));
        Url = new Uri(uri, Route).ToString();
        File.WriteAllText(paths.McpConfigFile, Config(null));
    }

    /// <summary>The repos a grant lets its run read; none for an unknown (or ended) grant.</summary>
    public IReadOnlyList<RepoRef> Granted(string? grant) =>
        !string.IsNullOrEmpty(grant) && _grants.TryGetValue(grant, out var repos) ? repos : [];

    /// <summary>Lets one run read these repos, through an MCP config file of its own, until disposed.</summary>
    public CodeGrant Grant(IReadOnlyList<RepoRef> repos)
    {
        var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        var file = Path.Combine(paths.PromptDir, $"mcp-{Guid.NewGuid():N}.json");
        File.WriteAllText(file, Config(id));
        _grants[id] = repos;
        return new CodeGrant(id, file, () => _grants.TryRemove(id, out _));
    }

    private string Config(string? grant)
    {
        var headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" };
        if (grant is not null) headers[GrantHeader] = grant;
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [ServerName] = new
                {
                    type = "http",
                    url = Url,
                    headers,
                },
            },
        };
        return JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
    }
}

public sealed class CodeGrant(string id, string configFile, Action end) : IDisposable
{
    public string Id => id;
    public string ConfigFile => configFile;

    public void Dispose()
    {
        end();
        try { File.Delete(configFile); } catch { /* best effort: the grant itself is already gone */ }
    }
}
