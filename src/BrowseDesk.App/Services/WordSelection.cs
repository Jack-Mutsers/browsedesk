using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;


namespace BrowseDesk.App.Services;

/// <summary>
/// Double-clicking a word in any text box or rich text box selects the whole word, underscores included:
/// double-clicking "site" in <c>wp_site</c> selects <c>wp_site</c> (see <see cref="WordRange"/>). WPF stops at the
/// underscore. Double-clicking anything else (spaces, punctuation) keeps the normal behaviour. The AvalonEdit
/// editors already treat underscores as part of a word.
/// </summary>
public static class WordSelection
{
    public static void Register()
    {
        EventManager.RegisterClassHandler(typeof(TextBox), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnTextBoxMouseDown));
        EventManager.RegisterClassHandler(typeof(RichTextBox), UIElement.PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(OnRichTextBoxMouseDown));
    }

    private static void OnTextBoxMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is TextBox box && SelectWordAt(box, box.GetCharacterIndexFromPoint(e.GetPosition(box), snapToText: true)))
            e.Handled = true;
    }

    private static void OnRichTextBoxMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2 && sender is RichTextBox box && box.GetPositionFromPoint(e.GetPosition(box), snapToText: true) is { } position
            && SelectWordAt(box, position))
            e.Handled = true;
    }

    /// <summary>Selects the word at character <paramref name="index"/>; false when there is none there.</summary>
    public static bool SelectWordAt(TextBox box, int index)
    {
        if (index < 0 || WordRange.At(box.Text, index) is not { } word)
            return false;
        box.Focus();
        box.Select(word.Start, word.Length);
        return true;
    }

    /// <summary>Selects the word at <paramref name="position"/>; false when there is none there.</summary>
    public static bool SelectWordAt(RichTextBox box, TextPointer position)
    {
        // The word within the run of text under the mouse (a word never spans formatting changes in our views).
        var before = position.GetTextInRun(LogicalDirection.Backward);
        var after = position.GetTextInRun(LogicalDirection.Forward);
        if (WordRange.At(before + after, before.Length) is not { } word)
            return false;
        box.Focus();
        box.Selection.Select(position.GetPositionAtOffset(word.Start - before.Length), position.GetPositionAtOffset(word.Start + word.Length - before.Length));
        return true;
    }
}
