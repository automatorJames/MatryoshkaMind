using MatryoshkaMind.Claude;
using MatryoshkaMind.Core;
using MatryoshkaMind.Data;

namespace MatryoshkaMind.Tests;

public class QuizTests
{
    [Fact]
    public void Older_turns_with_a_bare_flashcard_array_still_read()
    {
        var t = new Turn { QuizJson = """[{"Q":"Why?","A":"Because."}]""" };
        var s = QuizState.Read(t)!;
        Assert.Equal(QuizStyle.Flashcards, s.Style);
        Assert.Equal("Why?", Assert.Single(s.Cards!).Q);
        Assert.Single(Engine.ReadQuiz(t)); // export still finds them
    }

    [Fact]
    public void Quiz_state_round_trips_every_style()
    {
        var t = new Turn();
        new QuizState { Style = QuizStyle.ExplainBack, Chat = [new("tutor", "Explain it."), new("you", "It's like a queue.")], Solid = true }.WriteTo(t);
        var s = QuizState.Read(t)!;
        Assert.Equal(QuizStyle.ExplainBack, s.Style);
        Assert.True(s.Solid);
        Assert.Equal(["tutor", "you"], s.Chat!.Select(m => m.Role));
        Assert.Empty(Engine.ReadQuiz(t));                                   // no flashcards to export

        new QuizState { Style = QuizStyle.MultipleChoice, Html = "<p>q</p>" }.WriteTo(t);
        Assert.Equal("<p>q</p>", QuizState.Read(t)!.Html);
        Assert.Null(QuizState.Read(new Turn()));
        Assert.Null(QuizState.Read(new Turn { QuizJson = "not json" }));
    }

    [Fact]
    public void Tutor_marker_and_code_fences_are_stripped()
    {
        Assert.Equal(("Nicely put. Ponder this.", true), Prompts.ParseTutor("Nicely put. Ponder this. [[SOLID]]"));
        Assert.Equal(("Why does it?", false), Prompts.ParseTutor("  Why does it?  "));
        Assert.Equal("<div>x</div>", Prompts.StripFence("```html\n<div>x</div>\n```"));
        Assert.Equal("<div>x</div>", Prompts.StripFence("<div>x</div>"));
    }

    [Fact]
    public void Multiple_choice_prompt_carries_the_theme_colours()
    {
        var t = ThemePresets.All.Single(p => p.Name == "Gzhel Porcelain");
        var sys = Prompts.QuizHtmlSystem(t);
        Assert.Contains(t.Jade, sys);
        Assert.Contains(t.Surface, sys);
        Assert.Contains("NO network", sys);
    }
}
