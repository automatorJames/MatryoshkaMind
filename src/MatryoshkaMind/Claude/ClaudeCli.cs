using System.Diagnostics;
using System.Text;
using System.Text.Json;
using MatryoshkaMind.Code;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Claude;

public sealed class ClaudeRequest
{
    public required string Prompt { get; init; }
    public required string SystemPrompt { get; init; }
    public required string Model { get; init; }
    public string? Effort { get; init; }
    /// <summary>Give the run the library MCP tools (and web tools, if allowed).</summary>
    public bool LibraryTools { get; init; }
    /// <summary>Repos the run may read through the code MCP tools (none = no code tools).</summary>
    public IReadOnlyList<RepoRef> CodeRepos { get; init; } = [];
    public bool WebTools { get; init; }
    public string Purpose { get; init; } = "run";
    /// <summary>Save the conversation (a Claude Code transcript) so a later run can continue it.</summary>
    public bool Persist { get; init; }
    /// <summary>Continue this saved conversation. Always forked: the original stays an untouched snapshot.</summary>
    public string? ResumeSessionId { get; init; }
}

public abstract record ClaudeEvent;
public sealed record TextDelta(string Text) : ClaudeEvent;
public sealed record ThinkingStarted : ClaudeEvent;
public sealed record ToolActivity(string Name, string? Detail) : ClaudeEvent;

public sealed class ClaudeRunResult
{
    public string Text { get; set; } = "";
    public bool IsError { get; set; }
    public string? Error { get; set; }
    public string? Model { get; set; }
    public double WeightedTokens { get; set; }
    public long ContextTokens { get; set; }
    public long ContextWindow { get; set; }
    public double CostUsd { get; set; }
    public string? Warning { get; set; }
    /// <summary>The Claude Code session id of this run (a new id when forked from a resumed conversation).</summary>
    public string? SessionId { get; set; }
}

/// <summary>
/// Runs Claude Code headless (<c>claude -p --output-format stream-json</c>) on the user's subscription.
/// Each run is stateless: we own conversation history and pass it in the prompt, which makes
/// edit/regenerate trivial and lets expansions run as cheap, independent, parallel calls.
/// </summary>
public sealed class ClaudeCli(AppPaths paths, SettingsService settings, UsageService usage, McpEndpoint mcp, ILogger<ClaudeCli> log)
{
    public async Task<ClaudeRunResult> RunAsync(ClaudeRequest req, Action<ClaudeEvent>? onEvent, CancellationToken ct)
    {
        var result = new ClaudeRunResult();
        using var grant = req.CodeRepos.Count > 0 && mcp.IsReady ? mcp.Grant(req.CodeRepos) : null;
        var promptFile = Path.Combine(paths.PromptDir, $"{req.Purpose}-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(promptFile, req.SystemPrompt, ct);

        var psi = new ProcessStartInfo
        {
            FileName = ResolveExecutable(settings.Current.ClaudeExecutable),
            WorkingDirectory = paths.WorkDir,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false),
        };
        // If the app itself was launched from inside a Claude Code session, don't let the child think it's nested.
        psi.Environment.Remove("CLAUDECODE");
        psi.Environment.Remove("CLAUDE_CODE_ENTRYPOINT");

        foreach (var a in BuildArgs(req, promptFile, grant?.ConfigFile)) psi.ArgumentList.Add(a);

        using var proc = new Process { StartInfo = psi };
        var stderr = new StringBuilder();
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (stderr) stderr.AppendLine(e.Data); };

        try
        {
            proc.Start();
        }
        catch (Exception ex)
        {
            TryDelete(promptFile);
            result.IsError = true;
            result.Error = $"Couldn't start '{psi.FileName}': {ex.Message}. Is Claude Code installed and on PATH?";
            return result;
        }

        proc.BeginErrorReadLine();
        // Killing a process tree on Windows enumerates every process and can take a second or more,
        // so never do it on the cancelling thread (that thread is usually updating the UI).
        await using var reg = ct.Register(() => _ = Task.Run(() =>
        {
            try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { /* already gone */ }
        }));

        try
        {
            await proc.StandardInput.WriteAsync(req.Prompt);
            proc.StandardInput.Close();

            var parser = new StreamParser(result, onEvent, usage);
            while (await proc.StandardOutput.ReadLineAsync(CancellationToken.None) is { } line)
            {
                if (line.Length == 0) continue;
                try { parser.Handle(line); }
                catch (Exception ex) { log.LogDebug(ex, "Unparseable stream line: {Line}", line); }
            }
            await proc.WaitForExitAsync(CancellationToken.None);
            parser.Finish();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            result.IsError = true;
            result.Error = ex.Message;
        }
        finally
        {
            TryDelete(promptFile);
        }

        ct.ThrowIfCancellationRequested();

        var err = stderr.ToString().Trim();
        if (err.Contains("sign-in", StringComparison.OrdinalIgnoreCase) || err.Contains("auth", StringComparison.OrdinalIgnoreCase))
        {
            result.Warning = err.Split('\n')[0];
            usage.ReportWarning(result.Warning);
        }
        if (proc.ExitCode != 0 && !result.IsError && string.IsNullOrEmpty(result.Text))
        {
            result.IsError = true;
            result.Error = string.IsNullOrEmpty(err) ? $"claude exited with code {proc.ExitCode}" : err;
        }
        if (result.IsError) log.LogWarning("Claude {Purpose} failed: {Error}", req.Purpose, result.Error);
        return result;
    }

    /// <summary>
    /// "claude" as typed in Settings → a full path. A service doesn't get the user's own PATH (only the
    /// machine's), so also look where the native installer and npm put it.
    /// </summary>
    public static string ResolveExecutable(string configured)
    {
        if (string.IsNullOrWhiteSpace(configured)) configured = "claude";
        if (Path.IsPathRooted(configured)) return configured;

        var names = Path.HasExtension(configured) ? [configured] : new[] { configured + ".exe", configured + ".cmd", configured };
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.Add(Path.Combine(home, ".local", "bin"));
        dirs.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "npm"));
        foreach (var dir in dirs)
            foreach (var name in names)
            {
                try
                {
                    var candidate = Path.Combine(dir.Trim('"'), name);
                    if (File.Exists(candidate)) return candidate;
                }
                catch (ArgumentException) { /* malformed PATH entry */ }
            }
        return configured; // let Process.Start report it
    }

    private IEnumerable<string> BuildArgs(ClaudeRequest req, string promptFile, string? codeConfig)
    {
        yield return "-p";
        yield return "--output-format"; yield return "stream-json";
        yield return "--verbose";
        yield return "--include-partial-messages";
        yield return "--model"; yield return req.Model;
        if (!string.IsNullOrWhiteSpace(req.Effort)) { yield return "--effort"; yield return req.Effort; }
        yield return "--system-prompt-file"; yield return promptFile;
        // Isolation: no user/project settings, hooks, CLAUDE.md-driven config, MCP servers or slash commands.
        yield return "--setting-sources"; yield return "";
        yield return "--strict-mcp-config";
        if (req.Persist)
        {
            // Render the system prompt fresh on every request (default is to freeze the first one per conversation),
            // so profile/settings changes apply to continued conversations. Unchanged text still hits the cache.
            yield return "--system-prompt-snapshot"; yield return "off";
        }
        else
        {
            yield return "--no-session-persistence";
        }
        if (!string.IsNullOrEmpty(req.ResumeSessionId))
        {
            yield return "--resume"; yield return req.ResumeSessionId;
            yield return "--fork-session";
        }
        yield return "--disable-slash-commands";
        yield return "--permission-prompts"; yield return "none";

        var builtIn = new List<string>();
        var allowed = new List<string>();
        if (req.WebTools) { builtIn.Add("WebSearch"); builtIn.Add("WebFetch"); allowed.AddRange(["WebSearch", "WebFetch"]); }
        yield return "--tools"; yield return string.Join(",", builtIn);

        // One MCP server has both tool families; a family the run wasn't given is removed from its sight.
        var library = req.LibraryTools && mcp.IsReady;
        if (library || codeConfig is not null)
        {
            const string prefix = "mcp__" + McpEndpoint.ServerName;
            yield return "--mcp-config"; yield return codeConfig ?? paths.McpConfigFile;
            allowed.Add(prefix);
            if (!library || codeConfig is null)
            {
                yield return "--disallowedTools";
                yield return string.Join(",", (library ? CodeTools.Names : MatryoshkaMind.Library.LibraryTools.Names).Select(n => $"{prefix}__{n}"));
            }
        }
        if (allowed.Count > 0) { yield return "--allowedTools"; yield return string.Join(",", allowed); }
    }

    private static void TryDelete(string f)
    {
        try { File.Delete(f); } catch { /* best effort */ }
    }

    /// <summary>Turns stream-json lines into events and the final result.</summary>
    internal sealed class StreamParser(ClaudeRunResult result, Action<ClaudeEvent>? onEvent, UsageService? usage)
    {
        private readonly StringBuilder _text = new();
        // This run's own API requests (message id -> usage). A resumed conversation's final summary counts the
        // whole conversation, earlier turns included, so per-run cost is summed from the stream instead.
        private readonly Dictionary<string, (long input, long cacheWrite, long cacheRead, long output)> _requests = [];
        private string? _currentRequest;
        private readonly Dictionary<int, (string name, StringBuilder input)> _tools = [];
        private long _lastContext;
        private bool _sawResult;

        public void Handle(string line)
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            switch (Str(root, "type"))
            {
                case "system" when Str(root, "subtype") == "init":
                    result.Model = Str(root, "model");
                    result.SessionId = Str(root, "session_id") ?? result.SessionId;
                    break;

                case "stream_event":
                    HandleStreamEvent(root.GetProperty("event"));
                    break;

                case "assistant":
                    if (root.TryGetProperty("message", out var msg) && msg.TryGetProperty("usage", out var u))
                        _lastContext = Long(u, "input_tokens") + Long(u, "cache_read_input_tokens") + Long(u, "cache_creation_input_tokens");
                    break;

                case "rate_limit_event":
                    if (root.TryGetProperty("rate_limit_info", out var info)) usage?.ReportRateLimits(info);
                    break;

                case "result":
                    _sawResult = true;
                    HandleResult(root);
                    break;
            }
        }

        private void HandleStreamEvent(JsonElement ev)
        {
            switch (Str(ev, "type"))
            {
                case "message_start":
                    // A new API request inside the agent loop: separate its prose from earlier prose.
                    if (_text.Length > 0 && !_text.ToString().EndsWith("\n\n"))
                        Emit("\n\n");
                    if (ev.TryGetProperty("message", out var started))
                    {
                        _currentRequest = Str(started, "id") ?? Guid.NewGuid().ToString();
                        var su = started.TryGetProperty("usage", out var x) ? x : default;
                        _requests[_currentRequest] = (Long(su, "input_tokens"), Long(su, "cache_creation_input_tokens"),
                            Long(su, "cache_read_input_tokens"), Long(su, "output_tokens"));
                    }
                    break;
                case "message_delta":
                    // output_tokens here is the request's running total; input-side counts may be restated too.
                    if (_currentRequest is not null && ev.TryGetProperty("usage", out var du) && _requests.TryGetValue(_currentRequest, out var cur))
                    {
                        _requests[_currentRequest] = (
                            Math.Max(cur.input, Long(du, "input_tokens")),
                            Math.Max(cur.cacheWrite, Long(du, "cache_creation_input_tokens")),
                            Math.Max(cur.cacheRead, Long(du, "cache_read_input_tokens")),
                            Math.Max(cur.output, Long(du, "output_tokens")));
                    }
                    break;
                case "content_block_start":
                {
                    var block = ev.GetProperty("content_block");
                    var idx = ev.TryGetProperty("index", out var i) ? i.GetInt32() : 0;
                    var kind = Str(block, "type");
                    if (kind is "tool_use" or "server_tool_use" or "mcp_tool_use")
                        _tools[idx] = (Str(block, "name") ?? "tool", new StringBuilder());
                    else if (kind is "thinking" or "redacted_thinking")
                        onEvent?.Invoke(new ThinkingStarted());
                    break;
                }
                case "content_block_delta":
                {
                    var delta = ev.GetProperty("delta");
                    var idx = ev.TryGetProperty("index", out var i) ? i.GetInt32() : 0;
                    switch (Str(delta, "type"))
                    {
                        case "text_delta":
                            Emit(Str(delta, "text") ?? "");
                            break;
                        case "input_json_delta" when _tools.TryGetValue(idx, out var t):
                            t.input.Append(Str(delta, "partial_json"));
                            break;
                    }
                    break;
                }
                case "content_block_stop":
                {
                    var idx = ev.TryGetProperty("index", out var i) ? i.GetInt32() : 0;
                    if (_tools.Remove(idx, out var t))
                        onEvent?.Invoke(new ToolActivity(t.name, SummarizeToolInput(t.input.ToString())));
                    break;
                }
            }
        }

        private void Emit(string s)
        {
            if (s.Length == 0) return;
            _text.Append(s);
            onEvent?.Invoke(new TextDelta(s));
        }

        private void HandleResult(JsonElement root)
        {
            result.SessionId = Str(root, "session_id") ?? result.SessionId;
            result.IsError = root.TryGetProperty("is_error", out var e) && e.ValueKind == JsonValueKind.True;
            if (result.IsError) result.Error = Str(root, "result") ?? Str(root, "subtype") ?? "Claude reported an error";
            if (root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number) result.CostUsd = c.GetDouble();

            if (root.TryGetProperty("modelUsage", out var mu) && mu.ValueKind == JsonValueKind.Object)
            {
                foreach (var m in mu.EnumerateObject())
                {
                    var v = m.Value;
                    result.WeightedTokens += UsageService.Weighted(
                        Long(v, "inputTokens"), Long(v, "cacheCreationInputTokens"), Long(v, "cacheReadInputTokens"), Long(v, "outputTokens"));
                    var window = Long(v, "contextWindow");
                    if (window > 0 && (result.Model is null || m.Name.StartsWith(result.Model, StringComparison.OrdinalIgnoreCase) || result.ContextWindow == 0))
                        result.ContextWindow = window;
                }
            }
            else if (root.TryGetProperty("usage", out var u))
            {
                result.WeightedTokens = UsageService.Weighted(
                    Long(u, "input_tokens"), Long(u, "cache_creation_input_tokens"), Long(u, "cache_read_input_tokens"), Long(u, "output_tokens"));
            }

            // Prefer this run's own requests over the summary, which is cumulative for resumed conversations.
            if (_requests.Count > 0)
                result.WeightedTokens = _requests.Values.Sum(r => UsageService.Weighted(r.input, r.cacheWrite, r.cacheRead, r.output));

            // Context size of the final request (what the next turn will build on).
            if (root.TryGetProperty("usage", out var usageEl) && usageEl.TryGetProperty("iterations", out var its)
                && its.ValueKind == JsonValueKind.Array && its.GetArrayLength() > 0)
            {
                var last = its[its.GetArrayLength() - 1];
                _lastContext = Long(last, "input_tokens") + Long(last, "cache_read_input_tokens")
                    + Long(last, "cache_creation_input_tokens") + Long(last, "output_tokens");
            }
        }

        public void Finish()
        {
            result.Text = _text.ToString().Trim();
            result.ContextTokens = _lastContext;
            if (!_sawResult && !result.IsError && result.Text.Length == 0)
            {
                result.IsError = true;
                result.Error ??= "Claude ended without a result.";
            }
        }

        private static string? SummarizeToolInput(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                using var d = JsonDocument.Parse(json);
                foreach (var key in new[] { "query", "pattern", "path", "url", "doc_id", "title", "name_contains", "folder", "glob" })
                    if (d.RootElement.TryGetProperty(key, out var v))
                        return v.ValueKind == JsonValueKind.String ? v.GetString() : v.GetRawText();
            }
            catch { /* partial or odd input */ }
            return null;
        }

        private static string? Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

        private static long Long(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : 0;
    }
}
