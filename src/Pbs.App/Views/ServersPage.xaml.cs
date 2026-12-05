using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Helpers;
using Pbs.Core.Config;
using Pbs.Core.Protocol;

namespace Pbs.App.Views;

public sealed record ServerItem(Guid Id, string Name, string Address, string Details);

public sealed partial class ServersPage : Page
{
    public ServersPage() => InitializeComponent();

    private static App App => App.Current;

    protected override async void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        Refresh();
        // Opened from Home's "Add server": wait until this page is on screen before showing the dialog.
        if (e.Parameter as string == "add")
        {
            if (!IsLoaded)
            {
                var loaded = new TaskCompletionSource();
                void OnLoaded(object s, RoutedEventArgs a) { Loaded -= OnLoaded; loaded.TrySetResult(); }
                Loaded += OnLoaded;
                await loaded.Task;
            }
            await EditAsync(null);
        }
    }

    private void Refresh()
    {
        var items = App.Config.Servers.Select(s => new ServerItem(
            s.Id, s.DisplayName, $"{s.Host}:{s.Port}",
            $"Token {s.TokenId} · " + (s.Fingerprint is { } f ? $"certificate pinned ({PbsTls.FormatFingerprint(f)[..23]}…)" : "certificate trusted by Windows")
            + (SecretStore.Exists(s.Id) ? "" : " · secret missing"))).ToList();
        List.ItemsSource = items;
        Empty.Visibility = items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void OnAdd(object sender, RoutedEventArgs e) => await EditAsync(null);

    private async void OnEdit(object sender, RoutedEventArgs e) =>
        await EditAsync(App.Config.FindServer((Guid)((Button)sender).Tag));

    private async Task EditAsync(ServerConfig? existing)
    {
        var dialog = new ServerDialog(existing);
        if (await Ui.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return;
        if (existing is null) App.Config.Servers.Add(dialog.Server);
        await SaveAsync();
    }

    private async void OnRemove(object sender, RoutedEventArgs e)
    {
        var server = App.Config.FindServer((Guid)((Button)sender).Tag);
        if (server is null) return;
        var users = App.Config.Jobs.Where(j => j.ServerId == server.Id).Select(j => j.Name).ToList();
        if (users.Count > 0)
        {
            await Ui.MessageAsync("Server in use", $"Remove or change these jobs first: {string.Join(", ", users)}.");
            return;
        }
        if (!await Ui.ConfirmAsync($"Remove {server.DisplayName}?", "The stored API token secret is deleted from this computer. Backups on the server are not affected.", "Remove", destructive: true))
            return;
        App.Config.Servers.Remove(server);
        SecretStore.Delete(server.Id);
        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        try
        {
            await App.SaveConfigAsync();
        }
        catch (Exception ex)
        {
            await Ui.MessageAsync("Settings could not be saved", ex.Message);
        }
        Refresh();
    }
}
