using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Windows.Forms;

namespace Jarvis.Infrastructure.Computer;

/// <summary>The real Windows implementations of the computer-control platform. Each one is a small fixed set of operations.</summary>
public static class WindowsComputerPlatform
{
    public static ComputerPlatform Create() => new()
    {
        RecycleBin = new WindowsRecycleBin(),
        Volumes = new WindowsVolumes(),
        Capture = new WindowsScreenCapture(),
        Shell = new WindowsShellOpener(),
        Processes = new WindowsProcessSampler(),
    };
}

public sealed class WindowsVolumes : IVolumeInfo
{
    public long? FreeBytes(string path)
    {
        try
        {
            return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!).AvailableFreeSpace;
        }
        catch (Exception failure) when (failure is IOException or ArgumentException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public string VolumeOf(string path)
    {
        try
        {
            return (Path.GetPathRoot(Path.GetFullPath(path)) ?? path).ToUpperInvariant();
        }
        catch (Exception failure) when (failure is ArgumentException or NotSupportedException)
        {
            return path.ToUpperInvariant();
        }
    }

    public IReadOnlyList<DriveSummary> Drives()
    {
        var drives = new List<DriveSummary>();
        foreach (var drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType is DriveType.Fixed or DriveType.Removable)
                {
                    drives.Add(new DriveSummary(drive.Name, drive.VolumeLabel, drive.DriveType.ToString(), drive.TotalSize, drive.AvailableFreeSpace));
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A drive that cannot be read right now is simply not listed.
            }
        }

        return drives;
    }
}

/// <summary>
/// The Windows Recycle Bin. Items go in through the shell with undo enabled; restoring reads the bin's own per-user metadata files
/// ($I) and moves the stored data ($R) back, so no shell verb or UI is involved.
/// </summary>
public sealed class WindowsRecycleBin : IRecycleBin
{
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x4;
    private const ushort FofNoConfirmation = 0x10;
    private const ushort FofAllowUndo = 0x40;
    private const ushort FofNoErrorUi = 0x400;
    private const long RecycleCeilingBytes = 4L * 1024 * 1024 * 1024;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOperation
    {
        public IntPtr Window;
        public uint Function;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string From;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? To;
        public ushort Flags;
        [MarshalAs(UnmanagedType.Bool)]
        public bool Aborted;
        public IntPtr Mappings;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? Title;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct QueryInfo
    {
        public uint Size;
        public long SizeBytes;
        public long Items;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOperation operation);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBin(string? root, ref QueryInfo info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHEmptyRecycleBin(IntPtr window, string? root, uint flags);

    public bool CanRecycle(string path, long sizeBytes)
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(path))!);
            return drive.DriveType == DriveType.Fixed && sizeBytes <= Math.Min(RecycleCeilingBytes, drive.TotalSize / 20);
        }
        catch (Exception failure) when (failure is IOException or ArgumentException)
        {
            return false;
        }
    }

    public RecycleResult Recycle(string path)
    {
        var operation = new ShFileOperation
        {
            Function = FoDelete,
            From = path + "\0",
            Flags = (ushort)(FofAllowUndo | FofNoConfirmation | FofNoErrorUi | FofSilent),
        };
        var code = SHFileOperation(ref operation);
        if (operation.Aborted)
        {
            return RecycleResult.Failed;
        }

        return code switch
        {
            0 => RecycleResult.Done,
            0x20 or 0x21 or 0x4C7 => RecycleResult.InUse,
            5 or 0x78 => RecycleResult.Denied,
            _ => RecycleResult.Failed,
        };
    }

    public IReadOnlyList<RecycledItem> List(int max)
    {
        var items = new List<RecycledItem>();
        string sid;
        try
        {
            sid = WindowsIdentity.GetCurrent().User?.Value ?? string.Empty;
        }
        catch (Exception failure) when (failure is System.Security.SecurityException or UnauthorizedAccessException)
        {
            return items;
        }

        foreach (var drive in DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Fixed))
        {
            var bin = Path.Combine(drive.Name, "$Recycle.Bin", sid);
            try
            {
                if (!Directory.Exists(bin))
                {
                    continue;
                }

                foreach (var meta in Directory.EnumerateFiles(bin, "$I*"))
                {
                    if (items.Count >= max)
                    {
                        return items;
                    }

                    if (TryParse(meta) is { } item)
                    {
                        items.Add(item);
                    }
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                // A bin that cannot be read is not listed.
            }
        }

        return items;
    }

    private static RecycledItem? TryParse(string metaPath)
    {
        try
        {
            var bytes = File.ReadAllBytes(metaPath);
            if (bytes.Length < 28)
            {
                return null;
            }

            var version = BitConverter.ToInt64(bytes, 0);
            var size = BitConverter.ToInt64(bytes, 8);
            var deleted = DateTime.FromFileTimeUtc(BitConverter.ToInt64(bytes, 16));
            string original;
            if (version == 2)
            {
                var characters = BitConverter.ToInt32(bytes, 24);
                if (characters <= 0 || 28 + (characters * 2) > bytes.Length)
                {
                    return null;
                }

                original = System.Text.Encoding.Unicode.GetString(bytes, 28, (characters - 1) * 2);
            }
            else if (version == 1)
            {
                var text = System.Text.Encoding.Unicode.GetString(bytes, 24, bytes.Length - 24);
                original = text.Split('\0')[0];
            }
            else
            {
                return null;
            }

            var name = Path.GetFileName(metaPath);
            var stored = Path.Combine(Path.GetDirectoryName(metaPath)!, "$R" + name[2..]);
            var isDirectory = Directory.Exists(stored);
            if (!isDirectory && !File.Exists(stored))
            {
                return null;
            }

            return new RecycledItem(original, size, new DateTimeOffset(deleted, TimeSpan.Zero), stored, isDirectory);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    public bool Restore(RecycledItem item, string destination)
    {
        try
        {
            if (item.IsDirectory)
            {
                Directory.Move(item.StoredPath, destination);
            }
            else
            {
                File.Move(item.StoredPath, destination, overwrite: false);
            }

            var directory = Path.GetDirectoryName(item.StoredPath)!;
            var meta = Path.Combine(directory, "$I" + Path.GetFileName(item.StoredPath)[2..]);
            if (File.Exists(meta))
            {
                File.Delete(meta);
            }

            return true;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    public RecycleBinStatus Status()
    {
        var info = new QueryInfo { Size = (uint)Marshal.SizeOf<QueryInfo>() };
        return SHQueryRecycleBin(null, ref info) == 0 ? new RecycleBinStatus((int)Math.Min(info.Items, int.MaxValue), info.SizeBytes) : new RecycleBinStatus(0, 0);
    }

    public bool Empty()
    {
        const uint noConfirmation = 0x1, noProgress = 0x2, noSound = 0x4;
        return SHEmptyRecycleBin(IntPtr.Zero, null, noConfirmation | noProgress | noSound) is 0 or 1;
    }
}

/// <summary>Screenshots with GDI. Only ever invoked for an explicit owner request; nothing is captured in the background.</summary>
public sealed class WindowsScreenCapture : IScreenCapture
{
    [DllImport("user32.dll")]
    private static extern bool PrintWindow(IntPtr window, IntPtr deviceContext, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr window, out Rect rectangle);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr window, int attribute, out Rect rectangle, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    public CaptureResult CaptureScreen(string file)
    {
        try
        {
            _ = SetProcessDPIAware();
            var bounds = SystemInformation.VirtualScreen;
            if (bounds.Width <= 0 || bounds.Height <= 0)
            {
                return new CaptureResult(false, 0, 0, "ما قدرتش أحدد حجم الشاشة.");
            }

            using var bitmap = new Bitmap(bounds.Width, bounds.Height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                graphics.CopyFromScreen(bounds.Left, bounds.Top, 0, 0, bounds.Size, CopyPixelOperation.SourceCopy);
            }

            bitmap.Save(file, ImageFormat.Png);
            return new CaptureResult(true, bounds.Width, bounds.Height, null);
        }
        catch (Exception failure) when (failure is Win32Exception or ExternalException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new CaptureResult(false, 0, 0, "ما أقدر ألتقط الشاشة الآن (قد تكون هناك شاشة محمية أو قفل).");
        }
    }

    public CaptureResult CaptureWindow(long handle, string file)
    {
        try
        {
            var window = new IntPtr(handle);
            if (IsIconic(window))
            {
                return new CaptureResult(false, 0, 0, "النافذة مصغّرة. كبّرها أولاً ثم اطلب الصورة.");
            }

            _ = SetProcessDPIAware();
            if (DwmGetWindowAttribute(window, 9, out var rectangle, Marshal.SizeOf<Rect>()) != 0 && !GetWindowRect(window, out rectangle))
            {
                return new CaptureResult(false, 0, 0, "ما قدرتش أحدد حجم النافذة.");
            }

            var width = rectangle.Right - rectangle.Left;
            var height = rectangle.Bottom - rectangle.Top;
            if (width <= 0 || height <= 0)
            {
                return new CaptureResult(false, 0, 0, "النافذة بدون حجم ظاهر.");
            }

            using var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
            using (var graphics = Graphics.FromImage(bitmap))
            {
                var context = graphics.GetHdc();
                try
                {
                    // PW_RENDERFULLCONTENT: also captures modern (DWM-composed) windows even when partly covered.
                    if (!PrintWindow(window, context, 2))
                    {
                        return new CaptureResult(false, 0, 0, "ما قدرتش ألتقط هذه النافذة.");
                    }
                }
                finally
                {
                    graphics.ReleaseHdc(context);
                }
            }

            bitmap.Save(file, ImageFormat.Png);
            return new CaptureResult(true, width, height, null);
        }
        catch (Exception failure) when (failure is Win32Exception or ExternalException or IOException or ArgumentException or UnauthorizedAccessException)
        {
            return new CaptureResult(false, 0, 0, "ما قدرتش ألتقط هذه النافذة الآن.");
        }
    }
}

/// <summary>Opens items through the Windows shell or Explorer. The program started is always Explorer or the file's registered handler.</summary>
public sealed class WindowsShellOpener : IShellOpener
{
    public bool OpenItem(string path) => Start(new ProcessStartInfo(path) { UseShellExecute = true });

    public bool OpenFolder(string path) =>
        Start(new ProcessStartInfo(ExplorerPath(), "\"" + path.TrimEnd('\\') + "\\\"") { UseShellExecute = false });

    public bool Reveal(string path) =>
        Start(new ProcessStartInfo(ExplorerPath(), "/select,\"" + path + "\"") { UseShellExecute = false });

    public bool OpenWith(string applicationLaunchTarget, string path)
    {
        var program = applicationLaunchTarget;
        if (applicationLaunchTarget.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
        {
            program = ShortcutTarget(applicationLaunchTarget) ?? string.Empty;
        }

        // Store (AppsFolder) applications cannot be handed a file this way; only a real executable from a trusted shortcut can.
        if (!program.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(program))
        {
            return false;
        }

        return Start(new ProcessStartInfo(program, "\"" + path + "\"") { UseShellExecute = false });
    }

    private static string ExplorerPath() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

    private static bool Start(ProcessStartInfo info)
    {
        try
        {
            using var process = Process.Start(info);
            return true;
        }
        catch (Exception failure) when (failure is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return false;
        }
    }

    private static string? ShortcutTarget(string shortcut)
    {
        try
        {
            var type = Type.GetTypeFromProgID("WScript.Shell");
            if (type is null)
            {
                return null;
            }

            var shell = Activator.CreateInstance(type)!;
            var link = type.InvokeMember("CreateShortcut", System.Reflection.BindingFlags.InvokeMethod, null, shell, [shortcut])!;
            return link.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.GetProperty, null, link, null) as string;
        }
        catch (Exception failure) when (failure is COMException or System.Reflection.TargetInvocationException or InvalidCastException)
        {
            return null;
        }
    }
}

/// <summary>CPU and memory per process name, from two samples of the operating system's own counters. Names and numbers only.</summary>
public sealed class WindowsProcessSampler : IProcessSampler
{
    public IReadOnlyList<ProcessUsage> Sample(TimeSpan window, CancellationToken cancellationToken)
    {
        var first = Take();
        var started = Stopwatch.GetTimestamp();
        cancellationToken.WaitHandle.WaitOne(window);
        var second = Take();
        var elapsed = Stopwatch.GetElapsedTime(started).TotalSeconds;
        var cores = Math.Max(1, Environment.ProcessorCount);
        var now = DateTime.Now;

        var usage = new List<ProcessUsage>();
        foreach (var group in second.GroupBy(p => p.Value.Name, StringComparer.OrdinalIgnoreCase))
        {
            double cpuSeconds = 0;
            foreach (var process in group)
            {
                if (first.TryGetValue(process.Key, out var before))
                {
                    cpuSeconds += Math.Max(0, (process.Value.Cpu - before.Cpu).TotalSeconds);
                }
            }

            var oldest = group.Min(p => p.Value.Started);
            usage.Add(new ProcessUsage(
                group.Key,
                group.Count(),
                elapsed > 0 ? Math.Round(cpuSeconds / elapsed / cores * 100, 1) : 0,
                group.Sum(p => p.Value.Memory),
                oldest is { } start ? Math.Round((now - start).TotalMinutes, 0) : null));
        }

        return usage;
    }

    private static Dictionary<int, (string Name, TimeSpan Cpu, long Memory, DateTime? Started)> Take()
    {
        var result = new Dictionary<int, (string, TimeSpan, long, DateTime?)>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    DateTime? started = null;
                    TimeSpan cpu = TimeSpan.Zero;
                    try
                    {
                        started = process.StartTime;
                        cpu = process.TotalProcessorTime;
                    }
                    catch (Exception failure) when (failure is Win32Exception or InvalidOperationException or NotSupportedException)
                    {
                        // A protected process: its CPU time is simply not readable, its memory still is.
                    }

                    result[process.Id] = (process.ProcessName, cpu, process.WorkingSet64, started);
                }
                catch (Exception failure) when (failure is InvalidOperationException or Win32Exception)
                {
                    // The process ended meanwhile.
                }
            }
        }

        return result;
    }
}
