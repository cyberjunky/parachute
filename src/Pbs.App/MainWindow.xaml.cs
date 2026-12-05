using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Services;
using Pbs.Core.Config;
using Pbs.App.Views;
using Windows.Graphics;

namespace Pbs.App;

public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<string, Type> Pages = new()
    {
        ["home"] = typeof(HomePage),
        ["jobs"] = typeof(JobsPage),
        ["restore"] = typeof(RestorePage),
        ["activity"] = typeof(ActivityPage),
        ["servers"] = typeof(ServersPage),
        ["settings"] = typeof(SettingsPage),
    };

    public MainWindow()
    {
        InitializeComponent();
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        AppWindow.TitleBar.PreferredHeightOption = TitleBarHeightOption.Tall;
        AppWindow.SetIcon(App.IconPath);
        SetInitialSize();

        if (!Elevation.IsElevated && Program.DemoDirectory is null)
            ShowInfo(InfoBarSeverity.Warning, "Running without administrator rights",
                "Settings cannot be saved and restores may fail. Restart the app as administrator.");

        Nav.SelectedItem = Nav.MenuItems[0];
    }

    public Frame Frame => ContentFrame;

    public void Navigate(string tag, object? parameter = null)
    {
        var item = Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item) && parameter is null)
        {
            Nav.SelectedItem = item;
            return;
        }
        NavigateTo(Pages[tag], parameter);
    }

    public void NavigateTo(Type? page, object? parameter = null, bool slide = true)
    {
        if (page is null) return;
        ContentFrame.Navigate(page, parameter, slide
            ? new SlideNavigationTransitionInfo { Effect = SlideNavigationTransitionEffect.FromRight }
            : new EntranceNavigationTransitionInfo());
    }

    private void OnNavigationSelectionChanged(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        string tag = args.IsSettingsSelected ? "settings" : (string)((NavigationViewItem)args.SelectedItem).Tag;
        var type = Pages[tag];
        if (ContentFrame.CurrentSourcePageType != type)
            ContentFrame.Navigate(type, null, new EntranceNavigationTransitionInfo());
    }

    private void OnFrameNavigated(object sender, NavigationEventArgs e)
    {
        // Keep the selection in sync when navigating back.
        string? tag = Pages.FirstOrDefault(p => p.Value == e.SourcePageType).Key;
        if (tag is null) return;
        object? item = tag == "settings" ? Nav.SettingsItem
            : Nav.MenuItems.OfType<NavigationViewItem>().FirstOrDefault(i => (string)i.Tag == tag);
        if (item is not null && !ReferenceEquals(Nav.SelectedItem, item)) Nav.SelectedItem = item;
    }

    private void OnBackRequested(TitleBar sender, object args)
    {
        if (ContentFrame.CanGoBack) ContentFrame.GoBack();
    }

    private void OnPaneToggleRequested(TitleBar sender, object args) => Nav.IsPaneOpen = !Nav.IsPaneOpen;

    public void ShowInfo(InfoBarSeverity severity, string title, string message)
    {
        GlobalInfo.Severity = severity;
        GlobalInfo.Title = title;
        GlobalInfo.Message = message;
        GlobalInfo.IsOpen = true;
    }

    public void ShowError(string title, string message) => ShowInfo(InfoBarSeverity.Error, title, message);

    public void ShowInfo(string message) => ShowInfo(InfoBarSeverity.Success, "", message);

    public void BringToFront()
    {
        var hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Native.User32.SetForegroundWindow(hwnd);
    }

    private RectInt32 _normalBounds;
    private bool _startMaximized;

    /// <summary>
    /// Restores the remembered placement, or uses the design size. AppWindow sizes are physical
    /// pixels: the design size (effective pixels) is scaled by the window's DPI, and every
    /// placement is kept within the work area of a monitor that is present now.
    /// </summary>
    private void SetInitialSize()
    {
        double scale = Native.User32.GetDpiForWindow(WinRT.Interop.WindowNative.GetWindowHandle(this)) / 96.0;
        if (scale <= 0) scale = 1;
        if (AppWindow.Presenter is OverlappedPresenter p)
        {
            p.PreferredMinimumWidth = (int)(760 * scale);
            p.PreferredMinimumHeight = (int)(560 * scale);
        }

        if (WindowPlacement.Load() is { } saved)
        {
            // The monitor may have been removed or rearranged: use the nearest one and clamp to it.
            var rect = new RectInt32(saved.X, saved.Y, saved.Width, saved.Height);
            var area = DisplayArea.GetFromRect(rect, DisplayAreaFallback.Nearest).WorkArea;
            int w = Math.Min(saved.Width, area.Width), h = Math.Min(saved.Height, area.Height);
            int x = Math.Clamp(saved.X, area.X, area.X + area.Width - w);
            int y = Math.Clamp(saved.Y, area.Y, area.Y + area.Height - h);
            AppWindow.MoveAndResize(new RectInt32(x, y, w, h));
            _startMaximized = saved.Maximized;
        }
        else
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
            AppWindow.Resize(new SizeInt32(
                Math.Min((int)(1180 * scale), (int)(area.Width * 0.92)),
                Math.Min((int)(820 * scale), (int)(area.Height * 0.92))));
            CenterOnScreen();
        }
        _normalBounds = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);

        // Track the restored bounds, so a maximized window still remembers where it goes back to.
        AppWindow.Changed += (sender, args) =>
        {
            if ((args.DidPositionChange || args.DidSizeChange) && sender.IsVisible
                && sender.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Restored })
                _normalBounds = new RectInt32(sender.Position.X, sender.Position.Y, sender.Size.Width, sender.Size.Height);
        };
    }

    /// <summary>Called once after the window is first shown.</summary>
    public void ApplyStartupState()
    {
        if (!_startMaximized) return;
        _startMaximized = false;
        // The first activation applies the normal show state; maximize after it has been processed.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (AppWindow.Presenter is OverlappedPresenter p) p.Maximize();
        });
    }

    public void SavePlacement() => WindowPlacement.Save(new WindowPlacementData(
        _normalBounds.X, _normalBounds.Y, _normalBounds.Width, _normalBounds.Height,
        AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Maximized }));

    private void CenterOnScreen()
    {
        var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Primary).WorkArea;
        var size = AppWindow.Size;
        AppWindow.Move(new PointInt32(area.X + (area.Width - size.Width) / 2, area.Y + (area.Height - size.Height) / 2));
    }

    // ------------------------------------------------------------ donation prompt

    private static readonly TimeSpan DonateWaitAfterOpen = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan DonateRetry = TimeSpan.FromSeconds(5);
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _donateTimer;

    /// <summary>
    /// Asks <see cref="DonatePrompt"/> 20 s after the window opens and shows the card when it says so, but not
    /// while the window is minimized or a dialog is open: then it tries again every 5 s.
    /// </summary>
    public void ScheduleDonatePrompt()
    {
        if (_donateTimer is not null || DonateCard.Visibility == Visibility.Visible) return;
        bool? due = null;
        _donateTimer = DispatcherQueue.CreateTimer();
        _donateTimer.IsRepeating = false;
        _donateTimer.Interval = DonateWaitAfterOpen;
        _donateTimer.Tick += async (timer, _) =>
        {
            if (!AppWindow.IsVisible) { _donateTimer = null; return; }   // closed to the tray: ask next time
            due ??= await Task.Run(() => DonatePrompt.Default.ShouldShow());
            if (due != true) { _donateTimer = null; return; }

            bool minimized = AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized };
            bool dialogOpen = Content.XamlRoot is { } root
                && Microsoft.UI.Xaml.Media.VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(p => p.Child is ContentDialog);
            if (minimized || dialogOpen)
            {
                timer.Interval = DonateRetry;
                timer.Start();
                return;
            }
            _donateTimer = null;
            DonateCard.Visibility = Visibility.Visible;
        };
        _donateTimer.Start();
    }

    private void FinishDonate(DonateAnswer answer)
    {
        DonateCard.Visibility = Visibility.Collapsed;
        _ = Task.Run(() => DonatePrompt.Default.Answer(answer));
    }

    private void OnDonatePayPal(object sender, RoutedEventArgs e)
    {
        Shell.Open("https://www.paypal.me/cyberjunkynl/");
        FinishDonate(DonateAnswer.Donated);
    }

    private void OnDonateGitHub(object sender, RoutedEventArgs e)
    {
        Shell.Open("https://github.com/sponsors/cyberjunky");
        FinishDonate(DonateAnswer.Donated);
    }

    private void OnDonateLater(object sender, RoutedEventArgs e) => FinishDonate(DonateAnswer.Later);
    private void OnDonateNever(object sender, RoutedEventArgs e) => FinishDonate(DonateAnswer.Never);
}
