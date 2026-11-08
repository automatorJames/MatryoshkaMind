using System.Text;
using MatryoshkaMind.Data;
using MatryoshkaMind.Library;
using MatryoshkaMind.Rendering;

namespace MatryoshkaMind.Core;

/// <summary>Turns explanation trees into Markdown study notes (download or save into the library).</summary>
public sealed class ExportService(NotesService notes)
{
    public string TurnMarkdown(SessionGraph g, Turn t, bool standalone = true)
    {
        var sb = new StringBuilder();
        if (standalone)
        {
            sb.AppendLine($"# {t.Question.ReplaceLineEndings(" ")}");
            sb.AppendLine();
            sb.AppendLine($"_From MatryoshkaMind session “{g.Session.Title}”, {t.CreatedUtc.ToLocalTime():yyyy-MM-dd}_");
        }
        else
        {
            sb.AppendLine($"## {t.Question.ReplaceLineEndings(" ")}");
        }
        sb.AppendLine();

        var showRefold = t.ShowRefold && t.RefoldPassageId is Guid r && g.Passages.ContainsKey(r);
        var main = g.Passages.GetValueOrDefault(showRefold ? t.RefoldPassageId!.Value : t.AnswerPassageId);
        sb.AppendLine(MarkdownBlocks.CleanForDisplay(main?.Markdown ?? ""));
        sb.AppendLine();

        var explorations = new StringBuilder();
        Walk(g, t.AnswerPassageId, standalone ? 3 : 4, explorations);
        if (t.RefoldPassageId is Guid rid) Walk(g, rid, standalone ? 3 : 4, explorations);
        if (explorations.Length > 0)
        {
            sb.AppendLine(standalone ? "## Unpacked along the way" : "### Unpacked along the way");
            sb.AppendLine();
            sb.Append(explorations);
        }

        var quiz = Engine.ReadQuiz(t);
        if (quiz.Count > 0)
        {
            sb.AppendLine(standalone ? "## Check yourself" : "### Check yourself");
            sb.AppendLine();
            foreach (var q in quiz)
            {
                sb.AppendLine($"- **Q:** {q.Q}");
                sb.AppendLine($"  <details><summary>Answer</summary>{q.A}</details>");
            }
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public string SessionMarkdown(SessionGraph g)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {g.Session.Title}");
        sb.AppendLine();
        sb.AppendLine($"_MatryoshkaMind session, {g.Session.CreatedUtc.ToLocalTime():yyyy-MM-dd}_");
        sb.AppendLine();
        foreach (var t in g.Turns.OrderBy(t => t.Ordinal))
        {
            sb.AppendLine(TurnMarkdown(g, t, standalone: false));
            sb.AppendLine("---");
            sb.AppendLine();
        }
        return sb.ToString();
    }

    public Task<string> SaveToLibraryAsync(string title, string markdown) => notes.SaveAsync(title, markdown, "exports");

    private static void Walk(SessionGraph g, Guid passageId, int level, StringBuilder sb)
    {
        foreach (var a in g.AnchorsOf(passageId))
        {
            var tabs = g.TabsOf(a.Id).Where(p => p.Status == PassageStatus.Done).ToList();
            if (tabs.Count == 0) continue;
            var heading = $"“{a.Text}”{(a.Understood ? " ✓" : "")}";
            sb.AppendLine(level <= 6 ? $"{new string('#', level)} {heading}" : $"**{heading}**");
            sb.AppendLine();
            foreach (var tab in tabs)
            {
                if (tabs.Count > 1 || tab.Modes != ExpandMode.Explain || tab.AskText is not null)
                    sb.AppendLine($"_{tab.TabLabel}_").AppendLine();
                sb.AppendLine(MarkdownBlocks.CleanForDisplay(tab.Markdown));
                sb.AppendLine();
                Walk(g, tab.Id, level + 1, sb);
            }
        }
    }
}
