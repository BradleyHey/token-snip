using System.Runtime.InteropServices;
using TokenSnip.Core.Abstractions;

namespace TokenSnip.Platform.Windows;

/// <summary>
/// Registers the global Windows shortcut Alt+Shift+S via Win32 RegisterHotKey on a dedicated
/// lightweight message-pump thread (works system-wide even when TokenSnip is minimized or hidden).
/// </summary>
public sealed class WindowsGlobalHotkeyService : IGlobalHotkeyService
{
    public string ShortcutDisplay => "Alt+Shift+S";
    public bool IsRegistered { get; private set; }
    public string? StatusNote { get; private set; }

#if !WINDOWS
#pragma warning disable CS0067
#endif
    public event EventHandler? HotkeyPressed;
#if !WINDOWS
#pragma warning restore CS0067
#endif

#if WINDOWS
    private const int HotKeyId = 0x5453; // "TS"
    private const uint ModAlt = 0x0001;
    private const uint ModShift = 0x0004;
    private const uint ModNoRepeat = 0x4000;
    private const uint VkS = 0x53;
    private const uint WmHotKey = 0x0312;
    private const uint WmQuit = 0x0012;

    private Thread? _pumpThread;
    private uint _pumpThreadId;
    private bool _disposed;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMsg
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int ptX;
        public int ptY;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll")]
    private static extern int GetMessage(out NativeMsg lpMsg, IntPtr hWnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    public bool TryRegister()
    {
        if (_disposed)
            return false;

        if (IsRegistered)
            return true;

        using var ready = new ManualResetEventSlim(false);
        var registered = false;
        var errorCode = 0;

        _pumpThread = new Thread(() =>
        {
            _pumpThreadId = GetCurrentThreadId();
            registered = RegisterHotKey(IntPtr.Zero, HotKeyId, ModAlt | ModShift | ModNoRepeat, VkS);
            if (!registered)
            {
                errorCode = Marshal.GetLastWin32Error();
                ready.Set();
                return;
            }

            ready.Set();

            try
            {
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
                {
                    if (msg.message == WmHotKey && msg.wParam.ToInt32() == HotKeyId)
                    {
                        HotkeyPressed?.Invoke(this, EventArgs.Empty);
                    }
                }
            }
            finally
            {
                UnregisterHotKey(IntPtr.Zero, HotKeyId);
            }
        })
        {
            IsBackground = true,
            Name = "TokenSnip-Win32HotkeyPump"
        };

        _pumpThread.Start();
        ready.Wait(TimeSpan.FromSeconds(2));

        IsRegistered = registered;
        StatusNote = registered
            ? $"Global hotkey {ShortcutDisplay} active"
            : $"Could not register {ShortcutDisplay} (Win32 error {errorCode} — shortcut may be in use)";

        return registered;
    }

    public void Unregister()
    {
        if (!IsRegistered)
            return;

        if (_pumpThreadId != 0)
        {
            PostThreadMessage(_pumpThreadId, WmQuit, IntPtr.Zero, IntPtr.Zero);
        }

        _pumpThread?.Join(TimeSpan.FromMilliseconds(500));
        _pumpThread = null;
        _pumpThreadId = 0;
        IsRegistered = false;
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Unregister();
    }
#else
    public bool TryRegister()
    {
        StatusNote = "Windows global hotkey is only available on Windows.";
        return false;
    }

    public void Unregister() { }

    public void Dispose() { }
#endif
}
