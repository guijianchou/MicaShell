using System.Runtime.InteropServices;

namespace TerminalSsh.App;

/// <summary>
/// A Win32 notification icon owned by an existing UI window. Construct and dispose
/// on that window's thread. The caller controls hiding/restoring its window.
/// </summary>
internal sealed class TrayIconService : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 0x513;
    private const uint WmNcDestroy = 0x0082, WmLeftDoubleClick = 0x0203, WmRightUp = 0x0205, WmContextMenu = 0x007b;
    private const uint NinKeySelect = 0x0401;
    private static int _nextId;
    private readonly SubclassProc _callback;
    private readonly Func<string, string, string> _localize;
    private readonly uint _threadId;
    private readonly nuint _subclassId;
    private readonly uint _taskbarCreated;
    private nint _owner;
    private nint _icon;
    private bool _ownsIcon, _subclassed, _version4, _disposed;
    private NotifyIconData _data;

    public bool IsAvailable { get; private set; }
    public event Action? RestoreRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayIconService(nint owner, string iconPath, Func<string, string, string> localize)
    {
        ArgumentNullException.ThrowIfNull(localize);
        _localize = localize;
        _owner = owner;
        _threadId = GetCurrentThreadId();
        _callback = WindowCallback;
        _subclassId = (nuint)(uint)Interlocked.Increment(ref _nextId);
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        if (owner == 0 || GetWindowThreadProcessId(owner, out _) != _threadId) return;

        _icon = LoadImage(0, iconPath, 1, GetSystemMetrics(49), GetSystemMetrics(50), 0x0010); // IMAGE_ICON, LR_LOADFROMFILE
        _ownsIcon = _icon != 0;
        if (_icon == 0) _icon = LoadIcon(0, (nint)32512); // shared IDI_APPLICATION fallback
        if (_icon == 0) return;
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(), Window = owner, Id = (uint)_subclassId,
            Flags = 0x01 | 0x02 | 0x04 | 0x80, CallbackMessage = CallbackMessage, Icon = _icon,
            Tip = "Terminal SSH", Info = "", InfoTitle = ""
        };
        _subclassed = SetWindowSubclass(owner, _callback, _subclassId, 0);
        if (!_subclassed) { ReleaseIcon(); return; }
        AddIcon();
    }

    private void AddIcon()
    {
        _data.TimeoutOrVersion = 0;
        IsAvailable = ShellNotifyIcon(0, ref _data); // NIM_ADD
        _version4 = false;
        if (IsAvailable)
        {
            _data.TimeoutOrVersion = 4;
            _version4 = ShellNotifyIcon(4, ref _data); // NIM_SETVERSION
        }
    }

    private nint WindowCallback(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data)
    {
        try
        {
            if (message == WmNcDestroy)
            {
                DisposeCore();
                return DefSubclassProc(window, message, wParam, lParam);
            }
            if (!_disposed && _taskbarCreated != 0 && message == _taskbarCreated)
            {
                AddIcon();
                // Explorer recreation must not strand a previously hidden window.
                if (!IsAvailable) InvokeSafely(RestoreRequested);
            }
            if (!_disposed && message == CallbackMessage)
            {
                var notification = _version4 ? (uint)((long)lParam & 0xffff) : (uint)lParam;
                var iconId = _version4 ? (uint)(((long)lParam >> 16) & 0xffff) : (uint)wParam;
                if (iconId != (_data.Id & 0xffff)) return DefSubclassProc(window, message, wParam, lParam);
                if (notification is WmLeftDoubleClick or NinKeySelect) InvokeSafely(RestoreRequested);
                else if ((_version4 && notification == WmContextMenu) || (!_version4 && notification == WmRightUp))
                    ShowMenu();
                return 0;
            }
        }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Tray callback failed: {ex}"); }
        return DefSubclassProc(window, message, wParam, lParam);
    }

    private void ShowMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == 0) return;
        uint selected;
        try
        {
            AppendMenu(menu, 0, 1, _localize("Restore", "恢复窗口"));
            AppendMenu(menu, 0, 2, _localize("Settings", "设置"));
            AppendMenu(menu, 0x0800, 0, null);
            AppendMenu(menu, 0, 3, _localize("Exit", "退出"));
            if (!GetCursorPos(out var position)) return;
            SetForegroundWindow(_owner);
            selected = TrackPopupMenu(menu, 0x0100 | 0x0080 | 0x0002, position.X, position.Y, 0, _owner, 0);
        }
        finally
        {
            DestroyMenu(menu);
            if (_owner != 0) PostMessage(_owner, 0, 0, 0);
        }
        if (selected == 1) InvokeSafely(RestoreRequested);
        else if (selected == 2) InvokeSafely(SettingsRequested);
        else if (selected == 3) InvokeSafely(ExitRequested);
    }

    private static void InvokeSafely(Action? callback)
    {
        try { callback?.Invoke(); }
        catch (Exception ex) { System.Diagnostics.Trace.WriteLine($"Tray action failed: {ex}"); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (GetCurrentThreadId() != _threadId)
            throw new InvalidOperationException("Dispose the notification icon on its owning window thread.");
        DisposeCore();
    }

    private void DisposeCore()
    {
        if (_disposed) return;
        _disposed = true;
        if (_subclassed)
        {
            ShellNotifyIcon(2, ref _data); // NIM_DELETE, also safe after Explorer restart
            RemoveWindowSubclass(_owner, _callback, _subclassId);
            _subclassed = false;
        }
        IsAvailable = false;
        ReleaseIcon();
        _owner = 0;
        RestoreRequested = SettingsRequested = ExitRequested = null;
    }

    private void ReleaseIcon()
    {
        if (_icon != 0 && _ownsIcon) DestroyIcon(_icon);
        _icon = 0;
        _ownsIcon = false;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate nint SubclassProc(nint window, uint message, nuint wParam, nint lParam, nuint id, nuint data);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(nint window, SubclassProc callback, nuint id, nuint data);
    [DllImport("comctl32.dll")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(nint window, SubclassProc callback, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
    [DllImport("user32.dll", EntryPoint = "RegisterWindowMessageW", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)]
    private static extern nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [DllImport("user32.dll", EntryPoint = "LoadIconW")] private static extern nint LoadIcon(nint instance, nint name);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", EntryPoint = "AppendMenuW", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SetForegroundWindow(nint window);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint owner, nint rectangle);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
}
