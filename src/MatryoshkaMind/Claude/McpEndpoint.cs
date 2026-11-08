using System.Security.Cryptography;
using System.Text.Json;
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

    public string Token { get; } = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
    public string? Url { get; private set; }
    public bool IsReady => Url is not null;

    public void Configure(string baseAddress)
    {
        var uri = new Uri(baseAddress.Replace("0.0.0.0", "localhost").Replace("[::]", "localhost").Replace("+", "localhost").Replace("*", "localhost"));
        Url = new Uri(uri, Route).ToString();
        var config = new
        {
            mcpServers = new Dictionary<string, object>
            {
                [ServerName] = new
                {
                    type = "http",
                    url = Url,
                    headers = new Dictionary<string, string> { ["Authorization"] = $"Bearer {Token}" },
                },
            },
        };
        File.WriteAllText(paths.McpConfigFile, JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true }));
    }
}
