using System.Text.RegularExpressions;
using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;

namespace MatryoshkaMind.Library;

/// <summary>
/// Opt-in (off by default): slowly writes AI summaries for library documents under a daily
/// token budget, making them easier to find by meaning rather than exact words.
/// </summary>
public sealed partial class SummaryWorker(SettingsService settings, LibraryIndex index, ClaudeCli cli, ILogger<SummaryWorker> log) : BackgroundService
{
    public string Status { get; private set; } = "Off";
    public event Action? Changed;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await Task.Delay(TimeSpan.FromSeconds(20), stop);
        while (!stop.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(45);
            try
            {
                var s = settings.Current;
                if (!s.AiSummariesEnabled || !s.LibraryEnabled)
                {
                    SetStatus("Off");
                    delay = TimeSpan.FromMinutes(1);
                }
                else if (index.SpentToday() >= s.AiSummaryDailyTokenBudget)
                {
                    SetStatus($"Today's budget used ({index.SpentToday():N0} / {s.AiSummaryDailyTokenBudget:N0} tokens) — resumes tomorrow");
                    delay = TimeSpan.FromMinutes(10);
                }
                else if (index.NextToSummarize() is { } doc)
                {
                    SetStatus($"Summarizing {doc.Name}…");
                    await SummarizeAsync(doc, stop);
                }
                else
                {
                    SetStatus("All eligible documents summarized");
                    delay = TimeSpan.FromMinutes(10);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Summary worker error");
                SetStatus("Paused after an error: " + ex.Message);
                delay = TimeSpan.FromMinutes(5);
            }
            await Task.Delay(delay, stop);
        }
    }

    private async Task SummarizeAsync(LibraryDoc doc, CancellationToken ct)
    {
        var text = TextExtractor.Extract(doc.Path) ?? "";
        if (text.Length > 14_000) text = text[..14_000] + "\n[…truncated]";
        var r = await cli.RunAsync(new ClaudeRequest
        {
            Purpose = "summary",
            Model = settings.Current.UtilityModel,
            SystemPrompt = Prompts.SummarySystem,
            Prompt = $"File name: {doc.Name}\nModified: {doc.Modified:yyyy-MM-dd}\n\n{SecretRedactor.Redact(text)}",
        }, null, ct);
        index.AddSpend(Math.Max(r.WeightedTokens, 1));
        if (r.IsError) throw new InvalidOperationException(r.Error);

        var summary = SummaryLine().Match(r.Text) is { Success: true } m ? m.Groups[1].Value.Trim() : r.Text.Trim();
        var keywords = KeywordLine().Match(r.Text) is { Success: true } k ? k.Groups[1].Value.Trim() : null;
        await index.SetSummaryAsync(doc.Id, summary, keywords);
    }

    private void SetStatus(string s)
    {
        if (s == Status) return;
        Status = s;
        Changed?.Invoke();
    }

    [GeneratedRegex(@"SUMMARY:\s*(.+?)(?=\n\s*KEYWORDS:|$)", RegexOptions.Singleline)]
    private static partial Regex SummaryLine();

    [GeneratedRegex(@"KEYWORDS:\s*(.+)")]
    private static partial Regex KeywordLine();
}
