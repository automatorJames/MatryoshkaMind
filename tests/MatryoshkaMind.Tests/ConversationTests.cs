using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;

namespace MatryoshkaMind.Tests;

public class ConversationTests
{
    private static (SessionGraph g, Turn first, Turn second) TwoTurns()
    {
        var g = new SessionGraph(new Session());
        var first = new Turn { Ordinal = 1, Question = "What is ridge regression?" };
        var answer = new Passage { TurnId = first.Id, Markdown = "Ridge regression adds a penalty…", Status = PassageStatus.Done };
        first.AnswerPassageId = answer.Id;
        var second = new Turn { Ordinal = 2, Question = "How does it compare to lasso?" };
        g.Turns.AddRange([first, second]);
        g.Passages[answer.Id] = answer;
        var anchor = new Anchor { TurnId = first.Id, ParentPassageId = answer.Id, Text = "penalty", Understood = true };
        g.Anchors[anchor.Id] = anchor;
        var tab = new Passage { TurnId = first.Id, AnchorId = anchor.Id, Gist = "a cost for large coefficients", Status = PassageStatus.Done };
        g.Passages[tab.Id] = tab;
        return (g, first, second);
    }

    [Fact]
    public void Follow_up_carries_explorations_and_question_but_not_a_replay()
    {
        var (g, _, second) = TwoTurns();
        var msg = Prompts.RootFollowUpMessage(g, second, null, ["eventual consistency"]);
        Assert.DoesNotContain("<conversation_so_far>", msg);
        Assert.Contains("unpacked \"penalty\"", msg);
        Assert.Contains("a cost for large coefficients", msg);
        Assert.Contains("[marked understood]", msg);
        Assert.Contains("eventual consistency", msg);
        Assert.EndsWith("How does it compare to lasso?", msg.TrimEnd());
    }

    [Fact]
    public void Fallback_replays_earlier_turns_as_text()
    {
        var (g, _, second) = TwoTurns();
        var msg = Prompts.RootUserMessage(g, second, "- Poem.docx (doc_id 7)", []);
        Assert.Contains("<conversation_so_far>", msg);
        Assert.Contains("Ridge regression adds a penalty", msg);
        Assert.Contains("doc_id 7", msg);
    }

    [Fact]
    public void Root_system_prompt_is_stable_as_the_glossary_grows()
    {
        // Known terms live in messages, so the system prompt (and the conversation's prompt cache) doesn't churn.
        var a = Prompts.RootSystem("I write poems.", true, true, "MatryoshkaMind", ThemePresets.Default);
        var b = Prompts.RootSystem("I write poems.", true, true, "MatryoshkaMind", ThemePresets.Default);
        Assert.Equal(a, b);
        Assert.DoesNotContain("terms_user_has_already_learned", a);
    }

    [Fact]
    public void Session_id_comes_from_the_stream()
    {
        var result = new ClaudeRunResult();
        var p = new ClaudeCli.StreamParser(result, null, null);
        p.Handle("""{"type":"system","subtype":"init","model":"m","session_id":"aaaa-1"}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"hi"}}}""");
        p.Handle("""{"type":"result","is_error":false,"session_id":"aaaa-1"}""");
        p.Finish();
        Assert.Equal("aaaa-1", result.SessionId);
    }

    [Fact]
    public void A_continued_conversation_is_charged_only_for_its_own_requests()
    {
        // Turn 8 of the Soul Grammar test: the summary's modelUsage covered the whole conversation (~44.7k
        // weighted), but this run's one request was 28,331 cache reads + 892 cache writes + 4 input + 206 output.
        var result = new ClaudeRunResult();
        var p = new ClaudeCli.StreamParser(result, null, null);
        p.Handle("""{"type":"stream_event","event":{"type":"message_start","message":{"id":"msg_8","usage":{"input_tokens":4,"cache_creation_input_tokens":892,"cache_read_input_tokens":28331,"output_tokens":1}}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"No character speaks it."}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"message_delta","usage":{"output_tokens":206}}}""");
        p.Handle("""{"type":"result","is_error":false,"modelUsage":{"claude-opus-5-5":{"inputTokens":14,"outputTokens":1806,"cacheReadInputTokens":63518,"cacheCreationInputTokens":29223,"contextWindow":1000000}}}""");
        p.Finish();
        Assert.Equal(4 + 1.25 * 892 + 0.1 * 28331 + 206, result.WeightedTokens, 3);
        Assert.Equal(1_000_000, result.ContextWindow);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("..\evil")]
    [InlineData("a/b")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Transcript_lookup_is_safe_and_quiet(string? id)
    {
        Assert.Null(ClaudeTranscripts.Find(id));
        ClaudeTranscripts.Delete(id); // never throws
    }

    // A question asked two levels down: root answer → "asked about noise" → highlight inside that reply.
    private static (SessionGraph g, Anchor inner) NestedQuestion()
    {
        var g = new SessionGraph(new Session());
        var turn = new Turn { Ordinal = 1, Question = "Explain loss curves" };
        var answer = new Passage { TurnId = turn.Id, Markdown = "The model predicts the noise that was added.", Status = PassageStatus.Done };
        turn.AnswerPassageId = answer.Id;
        g.Turns.Add(turn);
        g.Passages[answer.Id] = answer;
        var outer = new Anchor { TurnId = turn.Id, ParentPassageId = answer.Id, Text = "predicts the noise" };
        g.Anchors[outer.Id] = outer;
        var reply = new Passage
        {
            TurnId = turn.Id, AnchorId = outer.Id, Status = PassageStatus.Done,
            AskText = "Is it predicting noise or the image?", Markdown = "Both: they're the same information.",
        };
        g.Passages[reply.Id] = reply;
        outer.ActivePassageId = reply.Id;
        var inner = new Anchor { TurnId = turn.Id, ParentPassageId = reply.Id, Text = "the same information", Context = "Both: they're ⟦the same information⟧." };
        g.Anchors[inner.Id] = inner;
        return (g, inner);
    }

    [Fact]
    public void A_typed_question_is_the_task_not_a_tweak_to_unpacking()
    {
        var (g, inner) = NestedQuestion();
        const string q = "Is that a hard mathematical constraint?";
        var msg = Prompts.ExpansionUserMessage(g, inner, q);
        Assert.DoesNotContain("Unpack the highlighted phrase now.", msg);
        Assert.Contains($"<question>{q}</question>", msg);
        Assert.True(msg.LastIndexOf(q, StringComparison.Ordinal) > msg.IndexOf("<highlight>", StringComparison.Ordinal)); // the question comes last
        // The thread of earlier questions is visible, so a follow-up ("Focus: I'm not asking about…") makes sense.
        Assert.Contains("<user_asked>Is it predicting noise or the image?</user_asked>", msg);

        var system = Prompts.ExpansionSystem([], q, null, [], ThemePresets.Default);
        Assert.DoesNotContain("Unpack ONLY the highlighted phrase", system);
        Assert.Contains("lead with the answer", system);
        Assert.Contains("the answer to their question in one plain line", system); // gist summarises the answer, not the phrase
    }

    [Fact]
    public void Highlights_may_read_pinned_repos_and_are_told_when_they_cannot()
    {
        var (g, inner) = NestedQuestion();
        var app = new MatryoshkaMind.Code.RepoRef("App", @"C:\r\App");
        Assert.DoesNotContain("read_code_file", Prompts.ExpansionUserMessage(g, inner));
        g.Turns[0].CodeReposJson = MatryoshkaMind.Code.RepoRef.Write([app]);

        var plain = Prompts.ExpansionUserMessage(g, inner, null, [app]);
        Assert.Contains("read_code_file", plain);
        Assert.Contains("fenced code block", plain);
        Assert.DoesNotContain("no longer pinned", plain);
        Assert.EndsWith("Unpack the highlighted phrase now.", plain.TrimEnd()); // the task still comes last
        Assert.Contains("read_code_file", Prompts.ExpansionUserMessage(g, inner, "Why?", [app]));

        var closed = Prompts.ExpansionUserMessage(g, inner, "Why?", []);
        Assert.DoesNotContain("read_code_file", closed);
        Assert.Contains("no longer pinned", closed);
    }

    [Fact]
    public void Plain_unpack_still_ends_with_the_unpack_instruction()
    {
        var (g, inner) = NestedQuestion();
        var msg = Prompts.ExpansionUserMessage(g, inner);
        Assert.EndsWith("Unpack the highlighted phrase now.", msg.TrimEnd());
        Assert.DoesNotContain("<question>", msg);
        Assert.Contains("Unpack ONLY the highlighted phrase", Prompts.ExpansionSystem([], null, null, [], ThemePresets.Default));
    }
}
