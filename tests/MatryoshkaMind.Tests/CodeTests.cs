using MatryoshkaMind.Claude;
using MatryoshkaMind.Code;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;
using MatryoshkaMind.Library;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatryoshkaMind.Tests;

public sealed class CodeTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("mm-code-");
    private readonly string _root;
    private readonly AppPaths _paths;
    private readonly SettingsService _settings;
    private readonly CodeReader _reader;

    public CodeTests()
    {
        _root = Path.Combine(_dir.FullName, "repos");
        var old = Environment.GetEnvironmentVariable("MM_DATA_DIR");
        Environment.SetEnvironmentVariable("MM_DATA_DIR", Path.Combine(_dir.FullName, "data"));
        try { _paths = new AppPaths(true); }
        finally { Environment.SetEnvironmentVariable("MM_DATA_DIR", old); }
        _settings = new SettingsService(_paths);
        Directory.CreateDirectory(_root);
        _settings.Update(s => s.CodeDirectory = _root);
        _reader = new CodeReader(_settings, NullLogger<CodeReader>.Instance);
    }

    public void Dispose()
    {
        _paths.Dispose();
        try { _dir.Delete(true); } catch { /* temp */ }
    }

    private string Put(string rel, string text)
    {
        var f = Path.Combine(_root, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(f)!);
        File.WriteAllText(f, text);
        return f;
    }

    private CodeTools Tools(McpEndpoint mcp, string? grant)
    {
        var ctx = new DefaultHttpContext();
        if (grant is not null) ctx.Request.Headers[McpEndpoint.GrantHeader] = grant;
        return new CodeTools(mcp, _reader, new HttpContextAccessor { HttpContext = ctx });
    }

    [Fact]
    public void Catalog_lists_repos_looks_inside_groups_and_optionally_plain_folders()
    {
        Put("App/.git/HEAD", "ref: refs/heads/feature/x\n");
        Put("Group/Inner/.git/HEAD", "ref: refs/heads/main\n");
        Put("Tree/.git", "gitdir: ../App/.git\n"); // a worktree's .git is a file
        Put("Plain/a.cs", "x");
        var catalog = new RepoCatalog(_settings);
        Assert.Equal(["App", "Group/Inner", "Plain", "Tree"], catalog.List().Select(r => r.Name).Order());
        Assert.Equal("feature/x", catalog.List().Single(r => r.Name == "App").Branch);
        Assert.Equal("feature/x", catalog.List().Single(r => r.Name == "Tree").Branch);
        _settings.Update(s => s.CodeIncludeNonGit = false);
        Assert.Equal(["App", "Group/Inner", "Tree"], catalog.List().Select(r => r.Name).Order());
    }

    [Fact]
    public void Only_folders_under_the_root_are_available()
    {
        Put("App/a.cs", "x");
        Directory.CreateDirectory(_root + "-other");
        var catalog = new RepoCatalog(_settings);
        Assert.True(catalog.IsAvailable(new("App", Path.Combine(_root, "App"))));
        Assert.False(catalog.IsAvailable(new("x", _root + "-other")));
        Assert.False(catalog.IsAvailable(new("x", Path.Combine(_root, "..", "data"))));
        Assert.False(catalog.IsAvailable(new("gone", Path.Combine(_root, "Gone"))));
        _settings.Update(s => s.CodeEnabled = false);
        Assert.False(catalog.IsAvailable(new("App", Path.Combine(_root, "App"))));
    }

    [Fact]
    public void Reading_stays_inside_the_listing()
    {
        Put("App/src/a.cs", "one\r\ntwo\r\nthree");
        Put("App/.env", "X=1");
        Put("App/bin/a.txt", "built");
        var outside = Put("outside.txt", "no");
        var repo = Path.Combine(_root, "App");
        var tools = Tools(new McpEndpoint(_paths), null);
        Assert.Equal(["src/a.cs"], _reader.Files(repo));
        Assert.Contains("2\ttwo", tools.ReadFrom(repo, "./src/a.cs", 1, 10));
        Assert.Contains("start_line=3", tools.ReadFrom(repo, @"src\a.cs", 2, 1));
        foreach (var bad in new[] { "../outside.txt", "src/../../outside.txt", outside, ".env", "bin/a.txt" })
            Assert.Contains("isn't a readable file", tools.ReadFrom(repo, bad, 1, 10));
    }

    [Fact]
    public void Git_repos_honour_gitignore()
    {
        Put("App/a.cs", "x");
        Put("App/local.json", "x");
        Put("App/.gitignore", "local.json\n");
        var repo = Path.Combine(_root, "App");
        using (var p = System.Diagnostics.Process.Start("git", ["init", "-q", repo])) p.WaitForExit();
        Assert.Equal([".gitignore", "a.cs"], _reader.Files(repo));
    }

    [Fact]
    public void Search_finds_lines_and_survives_bad_patterns()
    {
        Put("App/a.cs", "class Foo\n{\n    void Bar() {}\n}");
        Put("App/b.txt", "bar");
        Put("App/c.dat", "bar\0");
        var repo = Path.Combine(_root, "App");
        var tools = Tools(new McpEndpoint(_paths), null);
        Assert.Equal(["a.cs:3: void Bar() {}", "b.txt:1: bar"],
            tools.SearchIn(repo, "bar", null, null, false, 80).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        Assert.DoesNotContain("b.txt", tools.SearchIn(repo, "bar", null, "*.cs", false, 80));
        Assert.Contains("a.cs:3", tools.SearchIn(repo, "Bar(", null, null, true, 80));
    }

    [Fact]
    public void A_run_reads_only_the_repos_it_was_granted_and_only_while_it_lasts()
    {
        Put("App/a.cs", "x");
        Put("Other/b.cs", "x");
        var mcp = new McpEndpoint(_paths);
        mcp.Configure("http://localhost:1");
        var grant = mcp.Grant([new("App", Path.Combine(_root, "App"))]);
        Assert.Contains(grant.Id, File.ReadAllText(grant.ConfigFile));
        var tools = Tools(mcp, grant.Id);
        Assert.Contains("a.cs", tools.ListFiles("app"));
        Assert.Contains("isn't pinned", tools.ListFiles("Other"));
        Assert.Contains("No repo is pinned", Tools(mcp, null).ListFiles("App"));
        tools = Tools(mcp, grant.Id);
        grant.Dispose();
        Assert.Contains("No repo is pinned", tools.ListFiles("App"));
        Assert.False(File.Exists(grant.ConfigFile));
    }

    [Fact]
    public void Big_listings_collapse_to_folders()
    {
        var files = Enumerable.Range(0, 500).Select(i => $"src/Core/Deep/f{i}.cs").Append("src/top.cs").ToList();
        var listing = CodeTools.Outline(files, "src");
        Assert.Contains("src/Core/Deep/ (500)", listing);
        Assert.Contains("src/top.cs", listing);
        Assert.DoesNotContain("f12.cs", listing);
    }

    [Theory]
    [InlineData("var token = cancellationToken;")]
    [InlineData("if (password == \"admin\") return;")]
    [InlineData("string Password { get; set; }")]
    [InlineData("password = Read(args);")]
    public void Code_redaction_leaves_logic_alone(string code) => Assert.Equal(code, SecretRedactor.RedactCode(code));

    [Theory]
    [InlineData("var apiKey = \"hunter2hunter2\";")]
    [InlineData("\"DbPassword\": \"hunter2hunter2\"")]
    [InlineData("\"Server=db;Password=hunter2hunter2;\"")]
    [InlineData("DB_PASSWORD=hunter2hunter2")]
    public void Code_redaction_masks_literals(string code) => Assert.DoesNotContain("hunter2", SecretRedactor.RedactCode(code));

    [Fact]
    public void Redacting_a_key_block_keeps_line_numbers()
    {
        var text = "a\n-----BEGIN PRIVATE KEY-----\nabc\n-----END PRIVATE KEY-----\nb";
        var clean = SecretRedactor.RedactCode(text);
        Assert.DoesNotContain("abc", clean);
        Assert.Equal("b", clean.Split('\n')[4]);
    }

    [Fact]
    public void Pinned_repos_direct_the_model_to_the_code_until_unpinned()
    {
        var app = new RepoRef("App", @"C:\r\App");
        var g = new SessionGraph(new Session());
        var first = new Turn { Ordinal = 1, Question = "How does it start?", CodeReposJson = RepoRef.Write([app]) };
        var second = new Turn { Ordinal = 2, Question = "And stop?" };
        g.Turns.AddRange([first, second]);

        foreach (var msg in new[] { Prompts.RootUserMessage(g, first, null, [], [app]), Prompts.RootFollowUpMessage(g, second, null, [], [app]) })
        {
            Assert.Contains("- App", msg);
            Assert.Contains("read_code_file", msg);
            Assert.Contains("fenced code block", msg);
            Assert.DoesNotContain("No longer pinned", msg);
        }
        var after = Prompts.RootFollowUpMessage(g, second, null, [], []);
        Assert.DoesNotContain("<pinned_repos>", after);
        Assert.Contains("No longer pinned", after);
    }
}
