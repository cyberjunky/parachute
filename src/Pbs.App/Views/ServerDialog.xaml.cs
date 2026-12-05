using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pbs.Core.Config;
using Pbs.Core.Protocol;

namespace Pbs.App.Views;

public sealed partial class ServerDialog : ContentDialog
{
    private readonly ServerConfig _server;
    private readonly bool _isNew;
    private ServerCertificateInfo? _cert;
    private bool _verified;
    private string? _fingerprint;

    public ServerDialog(ServerConfig? existing)
    {
        InitializeComponent();
        _isNew = existing is null;
        _server = existing ?? new ServerConfig();
        Title = _isNew ? "Add backup server" : "Edit backup server";
        NameBox.Text = _server.Name;
        HostBox.Text = _server.Host;
        PortBox.Value = _server.Port;
        TokenBox.Text = _server.TokenId;
        SecretBox.PlaceholderText = _isNew ? "" : "Unchanged";
        foreach (var box in new Control[] { HostBox, PortBox, TokenBox, SecretBox })
            box.LostFocus += (_, _) => _verified = false;
    }

    public ServerConfig Server => _server;

    private string Host => HostBox.Text.Trim().Replace("https://", "", StringComparison.OrdinalIgnoreCase).TrimEnd('/');
    private int Port => double.IsNaN(PortBox.Value) ? PbsEndpoint.DefaultPort : (int)PortBox.Value;

    private string? Secret => SecretBox.Password.Length > 0 ? SecretBox.Password.Trim()
        : _isNew ? null : SecretStore.Load(_server.Id);

    private async void OnTest(object sender, RoutedEventArgs e) => await TestAsync();

    private async Task<bool> TestAsync()
    {
        Result.IsOpen = false;
        if (string.IsNullOrWhiteSpace(Host) || string.IsNullOrWhiteSpace(TokenBox.Text) || Secret is null)
        {
            Show(InfoBarSeverity.Warning, "Fill in the server address, token ID and secret.");
            return false;
        }
        if (!TokenBox.Text.Contains('!'))
        {
            Show(InfoBarSeverity.Warning, "A token ID looks like user@realm!tokenname.");
            return false;
        }

        Busy.IsActive = true;
        TestButton.IsEnabled = false;
        try
        {
            // 1. Certificate.
            _cert = await PbsTls.ProbeAsync(Host, Port);
            string? pinned = PbsTls.NormalizeFingerprint(_server.Fingerprint);
            bool pinnedMatches = pinned == _cert.Fingerprint;
            CertPanel.Visibility = Visibility.Visible;
            CertSubject.Text = $"{_cert.Subject} · valid until {_cert.NotAfter:d}";
            CertFingerprint.Text = _cert.DisplayFingerprint;
            if (pinned is not null && !pinnedMatches)
            {
                CertTitle.Text = "⚠ The server certificate has changed since it was trusted";
                TrustBox.IsChecked = false;
                TrustBox.Visibility = Visibility.Visible;
            }
            else if (pinnedMatches)
            {
                CertTitle.Text = "Trusted certificate (pinned)";
                TrustBox.IsChecked = true;
                TrustBox.Visibility = Visibility.Collapsed;
            }
            else if (_cert.TrustedBySystem)
            {
                CertTitle.Text = "Certificate trusted by Windows";
                TrustBox.Visibility = Visibility.Collapsed;
            }
            else
            {
                CertTitle.Text = "Self-signed certificate — verify the fingerprint";
                TrustBox.Visibility = Visibility.Visible;
            }

            string? fingerprint = TrustBox.Visibility == Visibility.Visible
                ? (TrustBox.IsChecked == true ? _cert.Fingerprint : null)
                : pinnedMatches ? pinned : null;
            if (TrustBox.Visibility == Visibility.Visible && TrustBox.IsChecked != true)
            {
                Show(InfoBarSeverity.Informational, "Compare the fingerprint with the PBS dashboard, tick the box and test again.");
                return false;
            }

            // 2. API access with that trust decision.
            var ep = new PbsEndpoint(Host, Port, TokenBox.Text.Trim(), Secret, "", null, fingerprint);
            using var api = new PbsApiClient(ep, TimeSpan.FromSeconds(20));
            var version = await api.GetVersionAsync();
            var stores = await api.ListDatastoresAsync();
            _fingerprint = fingerprint;
            Show(InfoBarSeverity.Success, stores.Count == 0
                ? $"Connected to Proxmox Backup Server {version.Version}, but the token cannot see any datastore. Give both the user and the API token the DatastoreBackup role on /datastore/<name> (Configuration → Access Control → Permissions)."
                : $"Connected to Proxmox Backup Server {version.Version}. Datastores: {string.Join(", ", stores.Select(s => s.Store))}.");
            _verified = true;
            return true;
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, ex.Message);
            return false;
        }
        finally
        {
            Busy.IsActive = false;
            TestButton.IsEnabled = true;
        }
    }

    private void Show(InfoBarSeverity severity, string message)
    {
        Result.Severity = severity;
        Result.Message = message;
        Result.IsOpen = true;
    }

    private async void OnSave(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        var deferral = args.GetDeferral();
        try
        {
            if (!_verified && !await TestAsync())
            {
                args.Cancel = true;
                return;
            }
            _server.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? Host : NameBox.Text.Trim();
            _server.Host = Host;
            _server.Port = Port;
            _server.TokenId = TokenBox.Text.Trim();
            _server.Fingerprint = _fingerprint;
            if (SecretBox.Password.Length > 0) SecretStore.Save(_server.Id, SecretBox.Password.Trim());
        }
        catch (Exception ex)
        {
            Show(InfoBarSeverity.Error, ex.Message);
            args.Cancel = true;
        }
        finally
        {
            deferral.Complete();
        }
    }
}
