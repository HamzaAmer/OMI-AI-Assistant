using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Windows.Devices.Radios;
using WinRadioState = global::Windows.Devices.Radios.RadioState;
using Windows.Networking.Connectivity;

namespace Jarvis.Infrastructure.SystemControl;

/// <summary>
/// The real Windows system backend. Every operation is a fixed, named Windows API: Core Audio for the master volume, the two fixed
/// brightness WMI classes through a dedicated backend, GetSystemPowerStatus for the battery, WinRT radios for Wi-Fi and Bluetooth, the
/// clipboard, and the lock/suspend/exit calls. There is no shell, no command line, no generic query and nothing the model can shape.
/// Failures are reported as results, never as raw COM/HRESULT text.
/// </summary>
public sealed class WindowsSystemBackend : ISystemBackend
{
    public static WindowsSystemBackend Default { get; } = new();

    // ---------------------------------------------------------------- audio (Core Audio)

    public AudioState? GetAudio()
    {
        try
        {
            var volume = Endpoint();
            if (volume is null)
            {
                return null;
            }

            volume.GetMasterVolumeLevelScalar(out var level);
            volume.GetMute(out var muted);
            return new AudioState((int)Math.Round(level * 100), muted);
        }
        catch (Exception failure) when (failure is COMException or InvalidCastException or InvalidOperationException)
        {
            return null;
        }
    }

    public SystemResult SetVolume(int percent)
    {
        try
        {
            var volume = Endpoint();
            if (volume is null)
            {
                return SystemResult.NotSupported;
            }

            var none = Guid.Empty;
            return volume.SetMasterVolumeLevelScalar(Math.Clamp(percent, 0, 100) / 100f, ref none) == 0 ? SystemResult.Done : SystemResult.Failed;
        }
        catch (Exception failure) when (failure is COMException or InvalidCastException or InvalidOperationException)
        {
            return SystemResult.Failed;
        }
    }

    public SystemResult SetMuted(bool muted)
    {
        try
        {
            var volume = Endpoint();
            if (volume is null)
            {
                return SystemResult.NotSupported;
            }

            var none = Guid.Empty;
            return volume.SetMute(muted, ref none) == 0 ? SystemResult.Done : SystemResult.Failed;
        }
        catch (Exception failure) when (failure is COMException or InvalidCastException or InvalidOperationException)
        {
            return SystemResult.Failed;
        }
    }

    private static IAudioEndpointVolume? Endpoint()
    {
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        if (enumerator.GetDefaultAudioEndpoint(0, 1, out var device) != 0 || device is null)
        {
            return null;
        }

        var iid = typeof(IAudioEndpointVolume).GUID;
        return device.Activate(ref iid, 23, IntPtr.Zero, out var endpoint) == 0 ? endpoint as IAudioEndpointVolume : null;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object endpoint);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig]
        int RegisterControlChangeNotify(IntPtr notify);

        [PreserveSig]
        int UnregisterControlChangeNotify(IntPtr notify);

        [PreserveSig]
        int GetChannelCount(out uint count);

        [PreserveSig]
        int SetMasterVolumeLevel(float level, ref Guid context);

        [PreserveSig]
        int SetMasterVolumeLevelScalar(float level, ref Guid context);

        [PreserveSig]
        int GetMasterVolumeLevel(out float level);

        [PreserveSig]
        int GetMasterVolumeLevelScalar(out float level);

        [PreserveSig]
        int SetChannelVolumeLevel(uint channel, float level, ref Guid context);

        [PreserveSig]
        int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);

        [PreserveSig]
        int GetChannelVolumeLevel(uint channel, out float level);

        [PreserveSig]
        int GetChannelVolumeLevelScalar(uint channel, out float level);

        [PreserveSig]
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);

        [PreserveSig]
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    // ---------------------------------------------------------------- brightness (two fixed WMI classes)

    private static object? _locator;

    public BrightnessState GetBrightness()
    {
        try
        {
            dynamic? service = BrightnessService();
            if (service is null)
            {
                return new BrightnessState(false, 0);
            }

            dynamic set = service.ExecQuery("SELECT CurrentBrightness FROM WmiMonitorBrightness WHERE Active=TRUE");
            var found = -1;
            if ((int)set.Count > 0)
            {
                foreach (dynamic item in set)
                {
                    found = Convert.ToInt32(Invoke(item, "CurrentBrightness", System.Reflection.BindingFlags.GetProperty));
                }
            }

            return found >= 0 ? new BrightnessState(true, found) : new BrightnessState(false, 0);
        }
        catch (Exception failure) when (failure is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
            or System.Reflection.TargetInvocationException)
        {
            return new BrightnessState(false, 0);
        }
    }

    public SystemResult SetBrightness(int percent)
    {
        try
        {
            dynamic? service = BrightnessService();
            if (service is null)
            {
                return SystemResult.NotSupported;
            }

            dynamic set = service.ExecQuery("SELECT * FROM WmiMonitorBrightnessMethods WHERE Active=TRUE");
            if ((int)set.Count == 0)
            {
                return SystemResult.NotSupported;
            }

            foreach (dynamic method in set)
            {
                Invoke(method, "WmiSetBrightness", System.Reflection.BindingFlags.InvokeMethod, 1, (byte)Math.Clamp(percent, 0, 100));
            }

            return SystemResult.Done;
        }
        catch (Exception failure) when (failure is COMException or InvalidCastException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException
            or System.Reflection.TargetInvocationException)
        {
            return SystemResult.Failed;
        }
    }

    /// <summary>
    /// Late-bound member call on a WMI object. The C# dynamic binder caches per call site and fails the second time a property of
    /// these objects is read in one process, so the members are invoked through the COM type directly.
    /// </summary>
    private static object? Invoke(object target, string member, System.Reflection.BindingFlags flags, params object?[] arguments) =>
        target.GetType().InvokeMember(member, flags, null, target, arguments);

    private static object? BrightnessService()
    {
        var locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
        if (locatorType is null)
        {
            return null;
        }

        // Kept alive: releasing the locator early invalidates the connection it handed out.
        _locator ??= Activator.CreateInstance(locatorType);
        dynamic locator = _locator!;
        return locator.ConnectServer(".", "root\\wmi");
    }

    // ---------------------------------------------------------------- battery

    public BatteryState GetBattery()
    {
        if (!GetSystemPowerStatus(out var status) || status.BatteryFlag == 128 || (status.BatteryFlag == 255 && status.BatteryLifePercent == 255))
        {
            return new BatteryState(false, 0, false, GetSystemPowerStatus(out var ac) && ac.ACLineStatus == 1, null);
        }

        int? minutes = status.BatteryLifeTime >= 0 ? status.BatteryLifeTime / 60 : null;
        return new BatteryState(true, status.BatteryLifePercent <= 100 ? status.BatteryLifePercent : 0, (status.BatteryFlag & 8) != 0, status.ACLineStatus == 1, minutes);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);

    // ---------------------------------------------------------------- connectivity (WinRT radios, BCL interfaces)

    public async Task<NetworkState> GetNetworkAsync()
    {
        var wifi = new RadioState(false, false);
        var bluetooth = new RadioState(false, false);
        try
        {
            foreach (var radio in await Radio.GetRadiosAsync())
            {
                var on = radio.State == WinRadioState.On;
                if (radio.Kind == RadioKind.WiFi)
                {
                    wifi = new RadioState(true, on);
                }
                else if (radio.Kind == RadioKind.Bluetooth)
                {
                    bluetooth = new RadioState(true, on);
                }
            }
        }
        catch (Exception failure) when (failure is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
        }

        string? name = null;
        var internet = false;
        try
        {
            var profile = NetworkInformation.GetInternetConnectionProfile();
            internet = profile?.GetNetworkConnectivityLevel() == NetworkConnectivityLevel.InternetAccess;
            name = profile?.WlanConnectionProfileDetails?.GetConnectedSsid();
        }
        catch (Exception failure) when (failure is COMException or InvalidOperationException)
        {
        }

        var ethernet = NetworkInterface.GetAllNetworkInterfaces().Any(n =>
            n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
            && n.OperationalStatus == OperationalStatus.Up
            && !n.Description.Contains("virtual", StringComparison.OrdinalIgnoreCase));
        return new NetworkState(wifi, string.IsNullOrWhiteSpace(name) ? null : name, ethernet, bluetooth, internet);
    }

    public async Task<SystemResult> SetRadioAsync(bool wifi, bool on)
    {
        try
        {
            if (await Radio.RequestAccessAsync() != RadioAccessStatus.Allowed)
            {
                return SystemResult.Refused;
            }

            var radio = (await Radio.GetRadiosAsync()).FirstOrDefault(r => r.Kind == (wifi ? RadioKind.WiFi : RadioKind.Bluetooth));
            if (radio is null)
            {
                return SystemResult.NotSupported;
            }

            var answer = await radio.SetStateAsync(on ? WinRadioState.On : WinRadioState.Off);
            return answer == RadioAccessStatus.Allowed ? SystemResult.Done : SystemResult.Refused;
        }
        catch (Exception failure) when (failure is COMException or InvalidOperationException or UnauthorizedAccessException)
        {
            return SystemResult.Failed;
        }
    }

    // ---------------------------------------------------------------- clipboard (STA thread)

    public ClipboardContent ReadClipboard(int maxCharacters) => OnStaThread(() =>
    {
        if (System.Windows.Clipboard.ContainsText(System.Windows.TextDataFormat.UnicodeText))
        {
            var text = System.Windows.Clipboard.GetText(System.Windows.TextDataFormat.UnicodeText) ?? string.Empty;
            return text.Length == 0
                ? new ClipboardContent(ClipboardKind.Empty, string.Empty, false)
                : new ClipboardContent(ClipboardKind.Text, text.Length > maxCharacters ? text[..maxCharacters] : text, text.Length > maxCharacters);
        }

        return System.Windows.Clipboard.GetDataObject()?.GetFormats().Length > 0
            ? new ClipboardContent(ClipboardKind.Other, string.Empty, false)
            : new ClipboardContent(ClipboardKind.Empty, string.Empty, false);
    }, new ClipboardContent(ClipboardKind.Empty, string.Empty, false));

    public SystemResult WriteClipboard(string text) => OnStaThread(() =>
    {
        System.Windows.Clipboard.SetDataObject(text, copy: true);
        return SystemResult.Done;
    }, SystemResult.Failed);

    public SystemResult ClearClipboard() => OnStaThread(() =>
    {
        System.Windows.Clipboard.Clear();
        return SystemResult.Done;
    }, SystemResult.Failed);

    /// <summary>The clipboard is an STA/COM resource that another process may hold for a moment: a few short retries, then a plain failure.</summary>
    private static T OnStaThread<T>(Func<T> work, T failed)
    {
        var result = failed;
        var thread = new Thread(() =>
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    result = work();
                    return;
                }
                catch (Exception failure) when (failure is COMException or ExternalException or InvalidOperationException)
                {
                    Thread.Sleep(40);
                }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join(TimeSpan.FromSeconds(5));
        return result;
    }

    // ---------------------------------------------------------------- notification

    public SystemResult ShowNotification(string title, string body)
    {
        try
        {
            var thread = new Thread(() =>
            {
                using var icon = new System.Windows.Forms.NotifyIcon
                {
                    Icon = System.Drawing.SystemIcons.Information,
                    Visible = true,
                    BalloonTipTitle = title,
                    BalloonTipText = body,
                    BalloonTipIcon = System.Windows.Forms.ToolTipIcon.Info,
                };
                icon.ShowBalloonTip(5000);
                Thread.Sleep(5500);
                icon.Visible = false;
            });
            thread.SetApartmentState(ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return SystemResult.Done;
        }
        catch (Exception failure) when (failure is InvalidOperationException or ThreadStateException or OutOfMemoryException)
        {
            return SystemResult.Failed;
        }
    }

    // ---------------------------------------------------------------- power

    public bool CanHibernate => IsPwrHibernateAllowed();

    public SystemResult Power(PowerKind kind)
    {
        switch (kind)
        {
            case PowerKind.Lock:
                return LockWorkStation() ? SystemResult.Done : SystemResult.Refused;
            case PowerKind.Sleep:
                return SetSuspendState(false, false, false) ? SystemResult.Done : SystemResult.Refused;
            case PowerKind.Hibernate:
                return IsPwrHibernateAllowed() ? (SetSuspendState(true, false, false) ? SystemResult.Done : SystemResult.Refused) : SystemResult.NotSupported;
            case PowerKind.Restart:
                return Exit(restart: true);
            default:
                return Exit(restart: false);
        }
    }

    // An ordinary shutdown or restart: applications are asked to close and may object (unsaved work). Nothing is forced.
    private static SystemResult Exit(bool restart)
    {
        if (!EnableShutdownPrivilege())
        {
            return SystemResult.Refused;
        }

        const uint Shutdown = 0x00000001;
        const uint Reboot = 0x00000002;
        const uint ReasonPlanned = 0x80000000;
        return ExitWindowsEx(restart ? Reboot : Shutdown, ReasonPlanned) ? SystemResult.Done : SystemResult.Refused;
    }

    private static bool EnableShutdownPrivilege()
    {
        if (!OpenProcessToken(System.Diagnostics.Process.GetCurrentProcess().Handle, 0x20 | 0x8, out var token))
        {
            return false;
        }

        try
        {
            if (!LookupPrivilegeValue(null, "SeShutdownPrivilege", out var luid))
            {
                return false;
            }

            var privileges = new TokenPrivileges { Count = 1, Luid = luid, Attributes = 2 };
            return AdjustTokenPrivileges(token, false, ref privileges, 0, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenPrivileges
    {
        public int Count;
        public long Luid;
        public int Attributes;
    }

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    [DllImport("user32.dll")]
    private static extern bool ExitWindowsEx(uint flags, uint reason);

    [DllImport("powrprof.dll")]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("powrprof.dll")]
    private static extern bool IsPwrHibernateAllowed();

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool LookupPrivilegeValue(string? system, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TokenPrivileges state, int length, IntPtr previous, IntPtr returnLength);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);
}
