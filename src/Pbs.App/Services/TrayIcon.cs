using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Pbs.App.Native;
using static Pbs.App.Native.Shell32;
using static Pbs.App.Native.User32;

namespace Pbs.App.Services;

/// <summary>
/// Notification-area icon (Shell_NotifyIcon, version 4) on a message-only window owned by the UI thread.
/// Left click opens the window; right click / context key shows the menu.
/// </summary>
public sealed unsafe class TrayIcon : IDisposable
{
    private const uint CallbackMessage = WM_APP + 1;
    private const int CmdOpen = 1, CmdExit = 2, CmdJobBase = 100;

    private static readonly Dictionary<nint, TrayIcon> Instances = [];

    private readonly string _className = "PbsTrayWindow_" + Environment.ProcessId;
    private readonly nint _hwnd;
    private readonly uint _taskbarCreated;
    private readonly nint _icon;
    private readonly Guid _id = new("6E7C3B4A-1F0D-4C55-9C1E-8B0C2A7D5E91");
    private string _tooltip = "Parachute";
    private bool _added;

    public event Action? OpenRequested;
    public event Action? ExitRequested;
    public event Action<Guid>? RunJobRequested;

    /// <summary>Supplies (id, name, enabled) for the "Back up now" submenu.</summary>
    public Func<IReadOnlyList<(Guid Id, string Name, bool Enabled)>>? JobsProvider { get; set; }

    public TrayIcon(string iconPath)
    {
        nint instance = GetModuleHandle(null);
        fixed (char* cls = _className)
        {
            var wc = new WNDCLASSEXW
            {
                cbSize = (uint)sizeof(WNDCLASSEXW),
                lpfnWndProc = &StaticWndProc,
                hInstance = instance,
                lpszClassName = cls,
            };
            RegisterClassEx(wc);
        }
        _hwnd = CreateWindowEx(0, _className, "", 0, 0, 0, 0, 0, HWND_MESSAGE, 0, instance, 0);
        Instances[_hwnd] = this;
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        _icon = LoadImage(0, iconPath, IMAGE_ICON, GetSystemMetrics(SM_CXSMICON), GetSystemMetrics(SM_CYSMICON), LR_LOADFROMFILE);
        Add();
    }

    public void SetTooltip(string text)
    {
        text = text.Length > 120 ? text[..120] : text;
        if (text == _tooltip) return;
        _tooltip = text;
        if (_added) Shell_NotifyIcon(NIM_MODIFY, Data());
    }

    private void Add()
    {
        _added = Shell_NotifyIcon(NIM_ADD, Data());
        if (!_added)
        {
            // A stale icon with our GUID (e.g. after a crash) blocks NIM_ADD: remove it and retry.
            Shell_NotifyIcon(NIM_DELETE, Data());
            _added = Shell_NotifyIcon(NIM_ADD, Data());
        }
        if (_added)
        {
            var data = Data();
            data.uVersion = NOTIFYICON_VERSION_4;
            Shell_NotifyIcon(NIM_SETVERSION, data);
        }
    }

    private NOTIFYICONDATAW Data()
    {
        var data = new NOTIFYICONDATAW
        {
            cbSize = (uint)sizeof(NOTIFYICONDATAW),
            hWnd = _hwnd,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_GUID | NIF_SHOWTIP,
            uCallbackMessage = CallbackMessage,
            hIcon = _icon,
            guidItem = _id,
        };
        data.SetTip(_tooltip);
        return data;
    }

    [UnmanagedCallersOnly]
    private static nint StaticWndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        try
        {
            if (Instances.TryGetValue(hwnd, out var tray)) return tray.WndProc(hwnd, msg, wParam, lParam);
        }
        catch (Exception) { /* never let an exception cross the native boundary */ }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == CallbackMessage)
        {
            // NOTIFYICON_VERSION_4: the event is in LOWORD(lParam).
            switch ((uint)(lParam & 0xFFFF))
            {
                case NIN_SELECT or NIN_KEYSELECT:   // a click also sends WM_LBUTTONUP: handling both would open the window twice
                    OpenRequested?.Invoke();
                    break;
                case WM_CONTEXTMENU or WM_RBUTTONUP:
                    ShowMenu();
                    break;
            }
            return 0;
        }
        if (msg == _taskbarCreated && _taskbarCreated != 0)
        {
            // Explorer restarted: the icon must be added again.
            _added = false;
            Add();
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowMenu()
    {
        nint menu = CreatePopupMenu();
        nint jobsMenu = CreatePopupMenu();
        try
        {
            AppendMenu(menu, MF_STRING | MF_DEFAULT, CmdOpen, "&Open Parachute");

            var jobs = JobsProvider?.Invoke() ?? [];
            for (int i = 0; i < jobs.Count; i++)
                AppendMenu(jobsMenu, MF_STRING | (jobs[i].Enabled ? 0 : MF_GRAYED), (nuint)(CmdJobBase + i), jobs[i].Name.Replace("&", "&&"));
            AppendMenu(menu, MF_POPUP | (jobs.Count == 0 ? MF_GRAYED : 0), (nuint)jobsMenu, "&Back up now");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CmdExit, "E&xit");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);   // so the menu closes when clicking elsewhere
            int cmd = TrackPopupMenuEx(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, pt.X, pt.Y, _hwnd, 0);
            PostMessage(_hwnd, WM_NULL, 0, 0);

            if (cmd == CmdOpen) OpenRequested?.Invoke();
            else if (cmd == CmdExit) ExitRequested?.Invoke();
            else if (cmd >= CmdJobBase && cmd - CmdJobBase < jobs.Count) RunJobRequested?.Invoke(jobs[cmd - CmdJobBase].Id);
        }
        finally
        {
            DestroyMenu(menu);   // destroys the attached submenu too
        }
    }

    public void Dispose()
    {
        if (_added) Shell_NotifyIcon(NIM_DELETE, Data());
        _added = false;
        Instances.Remove(_hwnd);
        DestroyWindow(_hwnd);
        UnregisterClass(_className, GetModuleHandle(null));
        if (_icon != 0) DestroyIcon(_icon);
    }
}
