namespace BrowseDesk.App.Services;

/// <summary>
/// Finds the whole word around a position in text, for double-click selection: letters, digits and <c>_</c> belong
/// to a word, so "site" in <c>wp_site</c> gives <c>wp_site</c>.
/// </summary>
public static class WordRange
{
    public static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    /// <summary>The start and length of the word at <paramref name="index"/>, or null when there is no word there.
    /// A position just after a word (a click on the right half of its last character) counts as inside it.</summary>
    public static (int Start, int Length)? At(string text, int index)
    {
        if (index < 0 || index > text.Length)
            return null;
        if (index == text.Length || !IsWordChar(text[index]))
        {
            if (index > 0 && IsWordChar(text[index - 1]))
                index--;
            else
                return null;
        }

        var start = index;
        while (start > 0 && IsWordChar(text[start - 1]))
            start--;
        var end = index;
        while (end < text.Length && IsWordChar(text[end]))
            end++;
        return (start, end - start);
    }
}
