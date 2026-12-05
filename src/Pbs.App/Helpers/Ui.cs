using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Pbs.Core.Backup;

namespace Pbs.App.Helpers;

public static class Ui
{
    public static string When(DateTime? t)
    {
        if (t is not { } v) return "Never";
        var today = DateTime.Today;
        string time = v.ToString("t");
        if (v.Date == today) return $"Today {time}";
        if (v.Date == today.AddDays(-1)) return $"Yesterday {time}";
        if (v.Date == today.AddDays(1)) return $"Tomorrow {time}";
        if (Math.Abs((v.Date - today).TotalDays) < 7) return $"{v:dddd} {time}";
        return v.ToString("g");
    }

    public static string Outcome(RunOutcome? o) => o switch
    {
        RunOutcome.Success => "Succeeded",
        RunOutcome.Warning => "Completed with warnings",
        RunOutcome.Failed => "Failed",
        RunOutcome.Cancelled => "Cancelled",
        _ => "Not run yet",
    };

    public static string OutcomeGlyph(RunOutcome? o) => o switch
    {
        RunOutcome.Success => "",     // CheckMark
        RunOutcome.Warning => "",     // Warning
        RunOutcome.Failed => "",      // ErrorBadge
        RunOutcome.Cancelled => "",   // Cancel
        _ => "",                      // Unknown
    };

    public static Brush OutcomeBrush(RunOutcome? o) => o switch
    {
        RunOutcome.Success => Res("SystemFillColorSuccessBrush"),
        RunOutcome.Warning => Res("SystemFillColorCautionBrush"),
        RunOutcome.Failed => Res("SystemFillColorCriticalBrush"),
        _ => Res("TextFillColorSecondaryBrush"),
    };

    public static Brush Res(string key) =>
        Application.Current.Resources.TryGetValue(key, out var v) && v is Brush b ? b : new SolidColorBrush(Colors.Gray);

    private static readonly SemaphoreSlim DialogGate = new(1, 1);

    /// <summary>
    /// The one way to show a ContentDialog. It waits until the main window's content is loaded (a
    /// dialog needs its XamlRoot), shows dialogs one at a time (WinUI allows only one open dialog),
    /// and reports failures instead of throwing. Returns None if the dialog could not be shown.
    /// </summary>
    public static async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
    {
        var window = App.Current.MainWindow;
        if (window is null) return ContentDialogResult.None;
        await DialogGate.WaitAsync();
        try
        {
            var root = await WaitForXamlRootAsync(window);
            if (root is null) return ContentDialogResult.None;
            dialog.XamlRoot = root;
            dialog.Style ??= Application.Current.Resources["DefaultContentDialogStyle"] as Style;
            return await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            Pbs.App.Services.CrashLog.Write("Dialog", ex);
            window.ShowError("A dialog could not be shown", ex.Message);
            return ContentDialogResult.None;
        }
        finally
        {
            DialogGate.Release();
        }
    }

    private static async Task<XamlRoot?> WaitForXamlRootAsync(Window window)
    {
        // Right after navigation or window creation the content may not be loaded yet.
        for (int i = 0; i < 100; i++)
        {
            if (window.Content is FrameworkElement { XamlRoot: { } root, IsLoaded: true }) return root;
            await Task.Delay(20);
        }
        return null;
    }

    public static async Task MessageAsync(string title, string message) =>
        await ShowDialogAsync(new ContentDialog
        {
            Title = title, CloseButtonText = "OK", DefaultButton = ContentDialogButton.Close,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
        });

    public static async Task<bool> ConfirmAsync(string title, string message, string primary, bool destructive = false) =>
        await ShowDialogAsync(new ContentDialog
        {
            Title = title, PrimaryButtonText = primary, CloseButtonText = "Cancel",
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
        }) == ContentDialogResult.Primary;

    public static nint WindowHandle => WinRT.Interop.WindowNative.GetWindowHandle(App.Current.MainWindow!);
}
