using System.Runtime.InteropServices;
using TokenSnip.Core.Abstractions;

namespace TokenSnip.Platform.Mac;

/// <summary>
/// Registers the global macOS shortcut Option+Shift+S via Carbon RegisterEventHotKey
/// (works system-wide without requiring macOS Accessibility permissions).
/// </summary>
public sealed class MacGlobalHotkeyService : IGlobalHotkeyService
{
    private const string LibraryName = "libMacHotkey.dylib";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void NativeHotkeyCallback();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int RegisterHotkeyFn(IntPtr callbackPtr);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void UnregisterHotkeyFn();

    private IntPtr _libHandle;
    private RegisterHotkeyFn? _registerFn;
    private UnregisterHotkeyFn? _unregisterFn;
    private NativeHotkeyCallback? _pinnedCallback;
    private bool _disposed;

    public string ShortcutDisplay => "⌥⇧S";
    public bool IsRegistered { get; private set; }
    public string? StatusNote { get; private set; }

    public event EventHandler? HotkeyPressed;

    public bool TryRegister()
    {
        if (_disposed)
            return false;

        if (IsRegistered)
            return true;

        if (!OperatingSystem.IsMacOS())
        {
            StatusNote = "macOS global hotkey is only available on macOS.";
            return false;
        }

        if (!EnsureLibraryLoaded())
            return false;

        try
        {
            _pinnedCallback = OnNativeHotkey;
            var callbackPtr = Marshal.GetFunctionPointerForDelegate(_pinnedCallback);
            var status = _registerFn!(callbackPtr);
            if (status == 0)
            {
                IsRegistered = true;
                StatusNote = $"Global hotkey {ShortcutDisplay} active";
                return true;
            }

            StatusNote = $"Could not register {ShortcutDisplay} (OSStatus {status} — shortcut may be in use)";
            return false;
        }
        catch (Exception ex)
        {
            StatusNote = $"Global hotkey error: {ex.Message}";
            return false;
        }
    }

    public void Unregister()
    {
        if (!IsRegistered)
            return;

        try
        {
            _unregisterFn?.Invoke();
        }
        catch
        {
            // Best-effort cleanup.
        }
        finally
        {
            IsRegistered = false;
            _pinnedCallback = null;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        Unregister();

        if (_libHandle != IntPtr.Zero)
        {
            NativeLibrary.Free(_libHandle);
            _libHandle = IntPtr.Zero;
        }
    }

    private void OnNativeHotkey()
    {
        HotkeyPressed?.Invoke(this, EventArgs.Empty);
    }

    private bool EnsureLibraryLoaded()
    {
        if (_libHandle != IntPtr.Zero && _registerFn is not null && _unregisterFn is not null)
            return true;

        var candidates = new[]
        {
            Path.Combine(AppContext.BaseDirectory, LibraryName),
            Path.Combine(Path.GetDirectoryName(typeof(MacGlobalHotkeyService).Assembly.Location) ?? string.Empty, LibraryName)
        };

        foreach (var path in candidates)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                continue;

            if (NativeLibrary.TryLoad(path, out var handle))
            {
                _libHandle = handle;
                break;
            }
        }

        if (_libHandle == IntPtr.Zero)
        {
            StatusNote = $"Native hotkey helper ({LibraryName}) not found.";
            return false;
        }

        if (!NativeLibrary.TryGetExport(_libHandle, "tokensnip_register_option_shift_s", out var regAddr)
            || !NativeLibrary.TryGetExport(_libHandle, "tokensnip_unregister_hotkey", out var unregAddr))
        {
            StatusNote = "Native hotkey helper is missing expected exports.";
            return false;
        }

        _registerFn = Marshal.GetDelegateForFunctionPointer<RegisterHotkeyFn>(regAddr);
        _unregisterFn = Marshal.GetDelegateForFunctionPointer<UnregisterHotkeyFn>(unregAddr);
        return true;
    }
}
