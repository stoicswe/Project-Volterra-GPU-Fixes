using System.Windows;
using WpfUiMessageBox = Wpf.Ui.Controls.MessageBox;
using WpfUiMessageBoxResult = Wpf.Ui.Controls.MessageBoxResult;

namespace GameFixer.UI;

/// <summary>Windows 11 style dialogs (WPF-UI) in place of the old Win32 message box.</summary>
internal static class Dialogs
{
    /// <summary>Shows a question; true when the player picks <paramref name="yes"/>.</summary>
    public static async Task<bool> AskAsync(Window? owner, string text, string yes = "Continue", string no = "Cancel")
    {
        var box = Make(owner, text);
        box.PrimaryButtonText = yes;
        box.CloseButtonText = no;
        return await box.ShowDialogAsync() == WpfUiMessageBoxResult.Primary;
    }

    public static async Task TellAsync(Window? owner, string text)
    {
        var box = Make(owner, text);
        box.CloseButtonText = "OK";
        await box.ShowDialogAsync();
    }

    private static WpfUiMessageBox Make(Window? owner, string text)
    {
        var box = new WpfUiMessageBox
        {
            Title = "Game Fixer",
            Content = new System.Windows.Controls.TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = 440 },
            IsPrimaryButtonEnabled = true,
        };
        if (owner is { IsLoaded: true }) box.Owner = owner;
        return box;
    }
}
