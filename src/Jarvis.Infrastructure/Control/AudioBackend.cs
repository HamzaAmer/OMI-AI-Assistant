using System.Runtime.InteropServices;

namespace Jarvis.Infrastructure.Control;

/// <summary>
/// Audio device control through the Windows Core Audio endpoints: list playback and recording devices with the current defaults and
/// switch the default for all roles. It installs no driver and changes no device property. Turning a device off needs administrator
/// rights, which JARVIS never uses, so that operation is reported as unavailable instead of being attempted.
/// </summary>
public sealed class AudioBackend(ControlRefs refs) : IControlBackend
{
    private const int Render = 0;
    private const int Capture = 1;
    private const int Active = 1;

    public ControlDomain Domain => ControlDomain.Audio;

    public Task<ControlRead> ReadAsync(string view, IReadOnlyList<string> args, CancellationToken cancellationToken)
    {
        if (view != "devices")
        {
            return Task.FromResult(ControlRead.Fail("Unknown audio view."));
        }

        return Task.Run(() =>
        {
            try
            {
                var devices = Enumerate();
                return ControlRead.Ok(new
                {
                    playback = devices.Where(d => d.Flow == "playback").Select(Shape).ToList(),
                    recording = devices.Where(d => d.Flow == "recording").Select(Shape).ToList(),
                });
            }
            catch (Exception failure) when (failure is COMException or InvalidCastException)
            {
                return ControlRead.Fail("Windows audio devices aren't available right now.");
            }
        }, cancellationToken);
    }

    private static object Shape(DeviceInfo device) => new { id = device.Id, name = device.Name, isDefault = device.IsDefault };

    private sealed record DeviceInfo(string Id, string Name, string Flow, bool IsDefault, string EndpointId);

    private List<DeviceInfo> Enumerate()
    {
        var list = new List<DeviceInfo>();
        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
        foreach (var flow in new[] { Render, Capture })
        {
            var defaultId = DefaultId(enumerator, flow);
            Marshal.ThrowExceptionForHR(enumerator.EnumAudioEndpoints(flow, Active, out var collection));
            Marshal.ThrowExceptionForHR(collection.GetCount(out var count));
            for (uint i = 0; i < count; i++)
            {
                Marshal.ThrowExceptionForHR(collection.Item(i, out var device));
                Marshal.ThrowExceptionForHR(device.GetId(out var endpointId));
                var kind = flow == Render ? "playback" : "recording";
                list.Add(new DeviceInfo(
                    refs.Issue("a", flow + "|" + endpointId), FriendlyName(device), kind, string.Equals(endpointId, defaultId, StringComparison.Ordinal), endpointId));
            }
        }

        return list;
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow)
    {
        if (enumerator.GetDefaultAudioEndpoint(flow, 1, out var device) != 0 || device is null)
        {
            return null;
        }

        return device.GetId(out var id) == 0 ? id : null;
    }

    private static string FriendlyName(IMMDevice device)
    {
        try
        {
            if (device.OpenPropertyStore(0, out var store) != 0)
            {
                return "Audio device";
            }

            var key = new PropertyKey(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
            if (store.GetValue(ref key, out var value) != 0)
            {
                return "Audio device";
            }

            try
            {
                return value.Type == 31 && value.Pointer != IntPtr.Zero ? Marshal.PtrToStringUni(value.Pointer) ?? "Audio device" : "Audio device";
            }
            finally
            {
                PropVariantClear(ref value);
            }
        }
        catch (COMException)
        {
            return "Audio device";
        }
    }

    public Task<ControlResult> ExecuteAsync(ControlAction action, CancellationToken cancellationToken)
    {
        if (action.Operation == "disable")
        {
            return Task.FromResult(ControlResult.Fail("Turning an audio device off needs administrator rights, which JARVIS does not use."));
        }

        if (action.Operation is not ("set_default_output" or "set_default_input"))
        {
            return Task.FromResult(ControlResult.Fail("Unsupported audio action."));
        }

        return Task.Run(() =>
        {
            var payload = refs.Resolve(action.Argument(0), "a");
            var bar = payload?.IndexOf('|') ?? -1;
            if (payload is null || bar < 1)
            {
                return ControlResult.Fail("That audio device isn't available right now.");
            }

            var flow = int.Parse(payload[..bar], System.Globalization.CultureInfo.InvariantCulture);
            var endpointId = payload[(bar + 1)..];
            var wantsOutput = action.Operation == "set_default_output";
            if ((flow == Render) != wantsOutput)
            {
                return ControlResult.Fail(wantsOutput ? "That is a microphone, not speakers." : "That is speakers, not a microphone.");
            }

            try
            {
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumeratorComObject();
                if (enumerator.GetDevice(endpointId, out var device) != 0 || device is null)
                {
                    return ControlResult.Fail("That audio device isn't available any more.");
                }

                var name = FriendlyName(device);
                var policy = (IPolicyConfig)new PolicyConfigComObject();
                for (var role = 0; role < 3; role++)
                {
                    var code = policy.SetDefaultEndpoint(endpointId, role);
                    if (code != 0)
                    {
                        return ControlResult.Fail("Windows refused to switch the default device.");
                    }
                }

                return string.Equals(DefaultId(enumerator, flow), endpointId, StringComparison.Ordinal)
                    ? ControlResult.Ok($"The default {(wantsOutput ? "speakers are" : "microphone is")} now {name}.", new { device = name })
                    : ControlResult.Maybe("Windows accepted the change but the default could not be confirmed.");
            }
            catch (Exception failure) when (failure is COMException or InvalidCastException)
            {
                return ControlResult.Fail("Windows refused to switch the default device.");
            }
        }, cancellationToken);
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant value);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey(Guid id, uint index)
    {
        public Guid Id = id;
        public uint Index = index;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public IntPtr Pointer;
        public IntPtr Extra;
    }

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")]
    private class MMDeviceEnumeratorComObject
    {
    }

    [ComImport, Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9")]
    private class PolicyConfigComObject
    {
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid id, int context, IntPtr parameters, out IntPtr iface);

        [PreserveSig]
        int OpenPropertyStore(int access, out IPropertyStore store);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int GetAt(uint index, out PropertyKey key);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig]
        int GetMixFormat(IntPtr deviceName, IntPtr format);

        [PreserveSig]
        int GetDeviceFormat(IntPtr deviceName, int defaultFormat, IntPtr format);

        [PreserveSig]
        int ResetDeviceFormat(IntPtr deviceName);

        [PreserveSig]
        int SetDeviceFormat(IntPtr deviceName, IntPtr endpointFormat, IntPtr mixFormat);

        [PreserveSig]
        int GetProcessingPeriod(IntPtr deviceName, int defaultPeriod, IntPtr defaultValue, IntPtr minimum);

        [PreserveSig]
        int SetProcessingPeriod(IntPtr deviceName, IntPtr period);

        [PreserveSig]
        int GetShareMode(IntPtr deviceName, IntPtr mode);

        [PreserveSig]
        int SetShareMode(IntPtr deviceName, IntPtr mode);

        [PreserveSig]
        int GetPropertyValue(IntPtr deviceName, int fxStore, IntPtr key, IntPtr value);

        [PreserveSig]
        int SetPropertyValue(IntPtr deviceName, int fxStore, IntPtr key, IntPtr value);

        [PreserveSig]
        int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int role);

        [PreserveSig]
        int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string deviceId, int visible);
    }
}
