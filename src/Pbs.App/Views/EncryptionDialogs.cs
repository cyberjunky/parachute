using System.Security.Cryptography;
using System.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;
using Pbs.App.Helpers;
using Pbs.Core.Config;
using Pbs.Core.Formats;

namespace Pbs.App.Views;

/// <summary>Creating, importing and saving encryption keys. The files are those of proxmox-backup-client.</summary>
internal static class EncryptionDialogs
{
    /// <summary>Asks for a first key. Returns its fingerprint, or null when the user did not choose one.</summary>
    public static async Task<string?> FirstKeyAsync()
    {
        var choice = await Ui.ShowDialogAsync(new ContentDialog
        {
            Title = "Encryption needs a key",
            PrimaryButtonText = "Create a key", SecondaryButtonText = "Import a key file", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            Content = Text("Create a new key, or import the key file you already use with Parachute on another computer or with proxmox-backup-client."),
        });
        return choice switch
        {
            ContentDialogResult.Primary => await CreateAsync(),
            ContentDialogResult.Secondary => await ImportAsync(),
            _ => null,
        };
    }

    /// <summary>
    /// Makes a new key. It is only used once a copy is saved to a file: without the key nobody can restore the
    /// backups, and the one in the data folder is lost with this computer.
    /// </summary>
    public static async Task<string?> CreateAsync()
    {
        string? password = await AskNewPasswordAsync("Create an encryption key",
            "The key is first saved to a file. Keep that file somewhere other than this computer, such as a USB stick or a password manager: "
            + "if this computer is lost, the file is the only way to restore your encrypted backups. Nobody can recover a lost key.");
        if (password is null) return null;
        var key = CryptKey.Generate();
        byte[] file = await Task.Run(() => KeyFile.Write(key, password));   // deriving from a password takes a moment on purpose
        if (!await SaveFileAsync(file, key.Fingerprint)) return null;
        KeyStore.Save(key);
        return key.Fingerprint;
    }

    /// <summary>Saves another copy of a stored key.</summary>
    public static async Task ExportAsync(string fingerprint)
    {
        string? password = await AskNewPasswordAsync("Save a copy of the key",
            "Anyone with this file (and its password, if you set one) can read your backups. proxmox-backup-client can use it too, with --keyfile.");
        if (password is null) return;
        byte[] file = await Task.Run(() => KeyStore.Export(fingerprint, password));
        if (await SaveFileAsync(file, fingerprint))
            App.Current.MainWindow!.ShowInfo(InfoBarSeverity.Success, "", "The key file was saved.");
    }

    /// <summary>Adds a key from a file. Returns its fingerprint, or null when cancelled.</summary>
    public static async Task<string?> ImportAsync()
    {
        var picker = new FileOpenPicker(App.Current.MainWindow!.AppWindow.Id) { CommitButtonText = "Import" };
        picker.FileTypeFilter.Add("*");   // proxmox-backup-client does not care about the extension
        if (await picker.PickSingleFileAsync() is not { Path: { Length: > 0 } path }) return null;
        if (new FileInfo(path).Length > 64 * 1024) throw new InvalidDataException("This is not a Proxmox Backup encryption key file.");
        byte[] file = await File.ReadAllBytesAsync(path);

        CryptKey? key = KeyFile.NeedsPassword(file) ? await UnlockAsync(file) : KeyFile.Read(file, null);
        if (key is null) return null;
        KeyStore.Save(key, KeyFile.Created(file));
        return key.Fingerprint;
    }

    /// <summary>Asks which key to delete. Returns its fingerprint, or null when cancelled.</summary>
    public static async Task<string?> ChooseKeyToDeleteAsync(IReadOnlyList<string> fingerprints)
    {
        var keys = new ComboBox
        {
            Header = "Key to delete", MinWidth = 280, PlaceholderText = "Choose a key",
            ItemsSource = fingerprints.Select(CryptKey.ShortFingerprint).ToList(),
            SelectedIndex = fingerprints.Count == 1 ? 0 : -1,
        };
        var confirmed = new CheckBox { Content = Text("I have a copy of the key file, or I no longer need these backups") };
        var dialog = new ContentDialog
        {
            Title = "Delete an encryption key", PrimaryButtonText = "Delete key", CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close, IsPrimaryButtonEnabled = false,
            Content = new StackPanel
            {
                Spacing = 12, MinWidth = 440,
                Children =
                {
                    Text("Backups made with this key can then no longer be restored on this computer, unless you import the key file again. "
                        + "Without a copy of the key file they are lost for good. Key files you saved are not deleted."),
                    keys, confirmed,
                },
            },
        };
        void Sync() => dialog.IsPrimaryButtonEnabled = keys.SelectedIndex >= 0 && confirmed.IsChecked == true;
        // The confirmation is about one key: ask again when another one is chosen.
        keys.SelectionChanged += (_, _) => { confirmed.IsChecked = false; Sync(); };
        confirmed.Checked += (_, _) => Sync();
        confirmed.Unchecked += (_, _) => Sync();
        return await Ui.ShowDialogAsync(dialog) == ContentDialogResult.Primary ? fingerprints[keys.SelectedIndex] : null;
    }

    private static async Task<CryptKey?> UnlockAsync(byte[] file)
    {
        string? error = null;
        while (true)
        {
            var box = new PasswordBox { Header = "Password of the key file" };
            var dialog = new ContentDialog
            {
                Title = "Import encryption key", PrimaryButtonText = "Import", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
                Content = new StackPanel { Spacing = 12, MinWidth = 400, Children = { box, Error(error) } },
            };
            if (await Ui.ShowDialogAsync(dialog) != ContentDialogResult.Primary) return null;
            string password = box.Password;
            try { return await Task.Run(() => KeyFile.Read(file, password)); }
            catch (CryptographicException ex) { error = ex.Message; }
        }
    }

    /// <summary>The password for a key file: "" for none, null when cancelled.</summary>
    private static async Task<string?> AskNewPasswordAsync(string title, string explanation)
    {
        var first = new PasswordBox { Header = "Password for the key file (optional)" };
        var second = new PasswordBox { Header = "Repeat the password" };
        var error = Error(null);
        var dialog = new ContentDialog
        {
            Title = title, PrimaryButtonText = "Save key file…", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
            Content = new StackPanel { Spacing = 12, MinWidth = 440, Children = { Text(explanation), first, second, error } },
        };
        dialog.PrimaryButtonClick += (_, args) =>
        {
            string? problem = first.Password != second.Password ? "The passwords are not the same."
                : first.Password.Length > 0 && Encoding.UTF8.GetByteCount(first.Password) < KeyFile.MinPasswordLength
                    ? $"The password needs at least {KeyFile.MinPasswordLength} characters." : null;
            if (problem is null) return;
            args.Cancel = true;
            error.Message = problem;
            error.IsOpen = true;
        };
        return await Ui.ShowDialogAsync(dialog) == ContentDialogResult.Primary ? first.Password : null;
    }

    private static async Task<bool> SaveFileAsync(byte[] file, string fingerprint)
    {
        var picker = new FileSavePicker(App.Current.MainWindow!.AppWindow.Id)
        {
            SuggestedFileName = $"parachute-key-{fingerprint[..11].Replace(":", "")}", DefaultFileExtension = ".json",
        };
        picker.FileTypeChoices.Add("Encryption key", [".json"]);
        if (await picker.PickSaveFileAsync() is not { Path: { Length: > 0 } path }) return false;
        await File.WriteAllBytesAsync(path, file);
        return true;
    }

    private static TextBlock Text(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    private static InfoBar Error(string? message) =>
        new() { Severity = InfoBarSeverity.Error, IsClosable = false, Message = message ?? "", IsOpen = message is not null };
}
