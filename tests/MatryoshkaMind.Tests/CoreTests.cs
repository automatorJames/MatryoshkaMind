using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;
using MatryoshkaMind.Library;
using MatryoshkaMind.Rendering;

namespace MatryoshkaMind.Tests;

public class MarkdownBlocksTests
{
    [Fact]
    public void Lists_are_split_into_one_insertion_point_per_item()
    {
        var blocks = MarkdownBlocks.Parse("Intro para.\n\n- one\n- two\n- three\n\nOutro.", streaming: false);
        Assert.Equal(5, blocks.Count);
        Assert.Equal(BlockKind.Normal, blocks[0].Kind);
        Assert.All(blocks.Skip(1).Take(3), b => Assert.Equal(BlockKind.ListItem, b.Kind));
        Assert.Equal(blocks[1].ListGroup, blocks[3].ListGroup);
        Assert.Equal([0, 1, 2, 3, 4], blocks.Select(b => b.Index));
    }

    [Fact]
    public void Ordered_list_keeps_its_start_number()
    {
        var blocks = MarkdownBlocks.Parse("3. c\n4. d", streaming: false);
        Assert.True(blocks[0].Ordered);
        Assert.Equal(3, blocks[0].ListStart);
    }

    [Fact]
    public void Illustration_fence_becomes_illustration_block_and_is_pending_while_streaming()
    {
        const string md = "Look:\n\n```illustration\n<svg></svg>\n";
        var streaming = MarkdownBlocks.Parse(md, streaming: true);
        Assert.Equal(BlockKind.Illustration, streaming[1].Kind);
        Assert.True(streaming[1].Pending);

        var done = MarkdownBlocks.Parse(md + "```\n", streaming: false);
        Assert.False(done[1].Pending);
        Assert.Contains("<svg>", done[1].Html);
    }

    [Fact]
    public void Gist_comment_is_hidden_even_when_partially_streamed()
    {
        Assert.Equal("Hello.", MarkdownBlocks.CleanForDisplay("Hello.\n<!--gist: a greeting-->"));
        Assert.Equal("Hello.", MarkdownBlocks.CleanForDisplay("Hello.\n<!--gist: a gre"));
        Assert.Equal("Hello.", MarkdownBlocks.CleanForDisplay("Hello.\n<!-"));
    }

    [Fact]
    public void Raw_html_is_not_rendered_and_doc_links_become_chips()
    {
        var b = MarkdownBlocks.Parse("<script>x</script> see [notes](mm-doc:42)", streaming: false);
        Assert.DoesNotContain("<script>", b[0].Html);
        Assert.Contains("class=\"mm-doc\" data-doc=\"42\"", b[0].Html);
    }

    [Fact]
    public void Illustrations_are_stripped_from_prompt_context()
    {
        var s = Prompts.StripIllustrations("a\n```illustration\n<svg/>\n```\nb");
        Assert.Equal("a\n[illustration]\nb", s);
    }
}

public class GlobMatcherTests
{
    [Theory]
    [InlineData("Pacer credential info.txt", true)]
    [InlineData("notes/My PASSWORDS.docx", true)]
    [InlineData("work/node_modules/readme.md", true)]
    [InlineData("PaaS migration notes.txt", false)]
    [InlineData("keys/server.key", true)]
    public void Default_style_patterns(string rel, bool excluded)
    {
        var m = new GlobMatcher(["*credential*", "*password*", "node_modules", "*.key"]);
        Assert.Equal(excluded, m.IsExcluded(rel));
    }

    [Fact]
    public void Patterns_with_slashes_match_whole_relative_paths()
    {
        var m = new GlobMatcher(["Archive/**/*.txt"]);
        Assert.True(m.IsExcluded(@"Archive\2019\old.txt"));
        Assert.True(m.IsExcluded("Archive/old.txt"));
        Assert.False(m.IsExcluded("Current/old.txt"));
    }
}

public class SecretRedactorTests
{
    [Theory]
    [InlineData("password: hunter22", "hunter22")]
    [InlineData("Server=db;User Id=sa;Password=S3cr3t!;", "S3cr3t!")]
    [InlineData("key AKIAABCDEFGHIJKLMNOP here", "AKIAABCDEFGHIJKLMNOP")]
    [InlineData("https://bob:pa55w0rd@example.com/x", "pa55w0rd")]
    public void Removes_secrets(string input, string secret) =>
        Assert.DoesNotContain(secret, SecretRedactor.Redact(input));

    [Fact]
    public void Leaves_ordinary_prose_alone()
    {
        const string s = "The token bucket algorithm is a rate limiter; the password policy changed last year.";
        Assert.Equal(s, SecretRedactor.Redact(s));
    }
}

public class StreamParserTests
{
    [Fact]
    public void Parses_text_usage_and_context()
    {
        var result = new ClaudeRunResult();
        var texts = new List<string>();
        var p = new ClaudeCli.StreamParser(result, e => { if (e is TextDelta t) texts.Add(t.Text); }, null);
        p.Handle("""{"type":"system","subtype":"init","model":"claude-haiku-5-5"}""");
        p.Handle("""{"type":"stream_event","event":{"type":"message_start"}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Hel"}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"lo"}}}""");
        p.Handle("""{"type":"result","is_error":false,"usage":{"iterations":[{"input_tokens":2,"output_tokens":4,"cache_read_input_tokens":0,"cache_creation_input_tokens":676}]},"modelUsage":{"claude-haiku-5-5":{"inputTokens":2,"outputTokens":4,"cacheReadInputTokens":0,"cacheCreationInputTokens":676,"contextWindow":1000000}}}""");
        p.Finish();

        Assert.Equal("Hello", result.Text);
        Assert.Equal(["Hel", "lo"], texts);
        Assert.Equal("claude-haiku-5-5", result.Model);
        Assert.Equal(1_000_000, result.ContextWindow);
        Assert.Equal(2 + 4 + 1.25 * 676, result.WeightedTokens, 3);
        Assert.Equal(682, result.ContextTokens);
        Assert.False(result.IsError);
    }

    [Fact]
    public void Separates_prose_from_successive_requests_and_reports_tools()
    {
        var result = new ClaudeRunResult();
        var tools = new List<ToolActivity>();
        var p = new ClaudeCli.StreamParser(result, e => { if (e is ToolActivity t) tools.Add(t); }, null);
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"First."}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_start","index":1,"content_block":{"type":"tool_use","name":"mcp__library__search_library"}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":1,"delta":{"type":"input_json_delta","partial_json":"{\"query\":\"paas\"}"}}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_stop","index":1}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"message_start"}}""");
        p.Handle("""{"type":"stream_event","event":{"type":"content_block_delta","index":0,"delta":{"type":"text_delta","text":"Second."}}}""");
        p.Handle("""{"type":"result","is_error":false}""");
        p.Finish();

        Assert.Equal("First.\n\nSecond.", result.Text);
        var tool = Assert.Single(tools);
        Assert.Equal("paas", tool.Detail);
    }
}

public class LibraryHelpersTests
{
    [Fact]
    public void Fts_query_drops_stopwords_and_quotes_terms()
    {
        Assert.Equal("\"paas\"* OR \"iaas\"* OR \"migration\"*", LibraryIndex.ToFtsQuery("the PaaS to IaaS migration"));
        Assert.Null(LibraryIndex.ToFtsQuery("the of and"));
        Assert.Equal("\"fw\"* AND \"cleanup\"*", LibraryIndex.ToFtsQuery("fw cleanup", allTerms: true));
    }

    [Fact]
    public void Chunking_covers_all_text()
    {
        var text = string.Join("\n", Enumerable.Range(0, 300).Select(i => $"line {i} with some words in it"));
        var chunks = LibraryIndex.Chunk(text).ToList();
        Assert.True(chunks.Count > 3);
        Assert.Equal(text.Replace("\n", ""), string.Concat(chunks).Replace("\n", ""));
    }

    [Fact]
    public void Glossary_candidates_are_short_phrases()
    {
        Assert.True(GlossaryService.IsGlossaryCandidate("eventual consistency"));
        Assert.False(GlossaryService.IsGlossaryCandidate("a whole sentence that goes on and on about things"));
        Assert.Equal("eventual consistency", GlossaryService.KeyOf("  Eventual   Consistency, "));
    }

    [Fact]
    public void Mode_chords_parse_into_flags()
    {
        Assert.Equal(ExpandMode.Illustrate | ExpandMode.Example, Engine.ParseModes(["Illustrate", "Example"]));
        Assert.Equal(ExpandMode.Explain, Engine.ParseModes([]));
        Assert.Equal("Picture + Example", ExpandModes.Label(ExpandMode.Illustrate | ExpandMode.Example));
    }
}
