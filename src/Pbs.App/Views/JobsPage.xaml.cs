using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using Pbs.App.Helpers;
using Pbs.App.ViewModels;

namespace Pbs.App.Views;

public sealed partial class JobsPage : Page
{
    public ObservableCollection<JobCardViewModel> Jobs { get; } = [];

    public JobsPage() => InitializeComponent();

    private static App App => App.Current;

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        App.ReloadConfig();
        Refresh();
    }

    private void Refresh()
    {
        Jobs.Clear();
        foreach (var job in App.Config.Jobs)
        {
            var vm = new JobCardViewModel(job.Id);
            vm.Update(job, App.Config, App.Monitor.Status);
            Jobs.Add(vm);
        }
        Empty.Visibility = Jobs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private static Guid IdOf(object sender) => (Guid)((FrameworkElement)sender).Tag;

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (App.Config.Servers.Count == 0)
        {
            await Ui.MessageAsync("Add a server first", "A backup job needs a Proxmox Backup Server to store its data.");
            App.MainWindow!.Navigate("servers", "add");
            return;
        }
        App.MainWindow!.NavigateTo(typeof(JobEditorPage), null);
    }

    private void OnEdit(object sender, RoutedEventArgs e) => App.MainWindow!.NavigateTo(typeof(JobEditorPage), IdOf(sender));

    private async void OnRun(object sender, RoutedEventArgs e)
    {
        await App.RunJobAsync(IdOf(sender));
    }

    private async void OnDuplicate(object sender, RoutedEventArgs e)
    {
        var job = App.Config.FindJob(IdOf(sender));
        if (job is null) return;
        var copy = job.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name = job.Name + " (copy)";
        copy.Enabled = false;
        App.Config.Jobs.Add(copy);
        await SaveAsync();
    }

    private async void OnToggle(object sender, RoutedEventArgs e)
    {
        var job = App.Config.FindJob(IdOf(sender));
        if (job is null) return;
        job.Enabled = !job.Enabled;
        await SaveAsync();
    }

    private async void OnDelete(object sender, RoutedEventArgs e)
    {
        var job = App.Config.FindJob(IdOf(sender));
        if (job is null) return;
        if (!await Ui.ConfirmAsync($"Delete “{job.Name}”?", "The job stops running. Snapshots already on the server are kept and can still be restored.", "Delete", destructive: true))
            return;
        App.Config.Jobs.Remove(job);
        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        try { await App.SaveConfigAsync(); }
        catch (Exception ex) { await Ui.MessageAsync("Settings could not be saved", ex.Message); }
        Refresh();
    }
}
