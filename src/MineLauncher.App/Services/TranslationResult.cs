namespace MineLauncher.App.Services;

/// <summary>Why a description could not be translated.</summary>
public enum TranslationFailure
{
    /// <summary>Nothing to translate.</summary>
    Empty,

    /// <summary>The endpoint did not answer (offline, blocked, deadline).</summary>
    NoAnswer,

    /// <summary>The answer came back but lost its Markdown: images, links or code fences were broken.</summary>
    MarkupBroken,
}

/// <summary>
/// Outcome of a description translation: either a Russian body, or no body and a reason the page can report.
/// The markup failure is separated from a network one, because it means "the original is still perfectly fine,
/// the translation is what was rejected".
/// </summary>
public sealed record TranslationResult(string? Text, TranslationFailure? Failure)
{
    public bool IsSuccess => Text is not null;

    public static TranslationResult Success(string text) => new(text, null);

    public static TranslationResult Failed(TranslationFailure failure) => new(null, failure);
}
