using System.Text.Json;
using System.Text.Json.Serialization;
using MatryoshkaMind.Data;

namespace MatryoshkaMind.Core;

/// <summary>How "Quiz me" checks understanding.</summary>
public enum QuizStyle
{
    /// <summary>Three think-then-reveal cards, self-graded.</summary>
    Flashcards,
    /// <summary>An interactive multiple-choice page the model writes on the fly (sandboxed, like illustrations).</summary>
    MultipleChoice,
    /// <summary>Feynman-style: explain it in your own words; the tutor probes until it holds up (voice or typing).</summary>
    ExplainBack,
}

public sealed record QuizItem(string Q, string A);

/// <summary>One line of an explain-it-back conversation. Role is "tutor" or "you".</summary>
public sealed record QuizMessage(string Role, string Text)
{
    public bool IsTutor => Role == "tutor";
}

/// <summary>A turn's current quiz, whatever its style; stored as JSON in <see cref="Turn.QuizJson"/>.</summary>
public sealed class QuizState
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public QuizStyle Style { get; set; }
    public List<QuizItem>? Cards { get; set; }
    public string? Html { get; set; }
    public List<QuizMessage>? Chat { get; set; }
    /// <summary>Explain-it-back: the tutor judged the learner's explanation solid.</summary>
    public bool Solid { get; set; }

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Reads a turn's quiz; older turns stored a bare array of flashcards.</summary>
    public static QuizState? Read(Turn t)
    {
        if (string.IsNullOrWhiteSpace(t.QuizJson)) return null;
        try
        {
            var json = t.QuizJson.TrimStart();
            if (json.StartsWith('['))
                return new QuizState { Style = QuizStyle.Flashcards, Cards = JsonSerializer.Deserialize<List<QuizItem>>(json, Json) ?? [] };
            return JsonSerializer.Deserialize<QuizState>(json, Json);
        }
        catch (JsonException) { return null; }
    }

    public void WriteTo(Turn t) => t.QuizJson = JsonSerializer.Serialize(this);

    public static string Label(QuizStyle s) => s switch
    {
        QuizStyle.MultipleChoice => "Multiple choice",
        QuizStyle.ExplainBack => "Explain it back",
        _ => "Flashcards",
    };
}
