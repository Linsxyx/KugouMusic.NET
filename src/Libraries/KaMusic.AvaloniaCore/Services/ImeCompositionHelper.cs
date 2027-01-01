using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Input;
using Avalonia.VisualTree;

namespace KugouAvaloniaPlayer.Services;

/// <summary>
/// Detects active IME composition (e.g. uncommitted CJK pinyin preedit) using public Avalonia APIs
/// so Enter/shortcut handlers do not prematurely submit or swallow composition keys.
/// </summary>
public static class ImeCompositionHelper
{
    public static bool IsComposing(TextBox? textBox)
    {
        if (textBox is null)
            return false;

        var presenter = FindTextPresenter(textBox, textBox);
        return presenter is not null && !string.IsNullOrEmpty(presenter.PreeditText);
    }

    public static bool IsComposing(KeyEventArgs e, TopLevel? topLevel = null)
    {
        if (e.Key is Key.ImeProcessed or Key.DeadCharProcessed)
            return true;

        if (e.Source is Visual sourceVisual && IsVisualComposing(sourceVisual))
            return true;

        if (topLevel?.FocusManager?.GetFocusedElement() is Visual focusedVisual &&
            !ReferenceEquals(focusedVisual, e.Source) &&
            IsVisualComposing(focusedVisual))
        {
            return true;
        }

        return false;
    }

    private static bool IsVisualComposing(Visual visual)
    {
        if (visual is TextPresenter presenter)
            return !string.IsNullOrEmpty(presenter.PreeditText);

        var textBox = visual as TextBox ?? visual.FindAncestorOfType<TextBox>();
        return IsComposing(textBox);
    }

    private static TextPresenter? FindTextPresenter(Visual current, TextBox owner)
    {
        foreach (var child in current.GetVisualChildren())
        {
            if (child is TextPresenter presenter && ReferenceEquals(presenter.TemplatedParent, owner))
                return presenter;

            if (child is TextBox)
                continue;

            var found = FindTextPresenter(child, owner);
            if (found is not null)
                return found;
        }

        return null;
    }
}
