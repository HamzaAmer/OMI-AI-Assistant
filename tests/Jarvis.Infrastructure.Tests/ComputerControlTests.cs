using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.SystemControl;
using Jarvis.Infrastructure.Windows;

namespace Jarvis.Infrastructure.Tests;

/// <summary>A Recycle Bin that moves items into a sandbox folder, so no real bin is touched and every call is observable.</summary>
internal sealed class FakeBin(string store) : IRecycleBin
{
    private readonly List<RecycledItem> _items = [];
    private int _counter;
    public long MaxItemBytes = long.MaxValue;
    public bool EmptyCalled;
    public bool ThrowOnRecycle;
    public int RecycleCalls;

    public bool CanRecycle(string path, long sizeBytes) => sizeBytes <= MaxItemBytes;

    public RecycleResult Recycle(string path)
    {
        RecycleCalls++;
        if (ThrowOnRecycle)
        {
            throw new InvalidOperationException("boom");
        }

        Directory.CreateDirectory(store);
        var stored = Path.Combine(store, "$R" + (++_counter) + Path.GetExtension(path));
        var isDirectory = Directory.Exists(path);
        long size = 0;
        if (isDirectory)
        {
            size = TreeWalker.Summarize(path, 100_000, TimeSpan.FromSeconds(5), default).Bytes;
            Directory.Move(path, stored);
        }
        else
        {
            size = new FileInfo(path).Length;
            File.Move(path, stored);
        }

        _items.Add(new RecycledItem(path, size, DateTimeOffset.UtcNow, stored, isDirectory));
        return RecycleResult.Done;
    }

    /// <summary>An item that was deleted by someone else, not by JARVIS.</summary>
    public void AddForeign(string originalPath, string content)
    {
        Directory.CreateDirectory(store);
        var stored = Path.Combine(store, "$R" + (++_counter) + Path.GetExtension(originalPath));
        File.WriteAllText(stored, content);
        _items.Add(new RecycledItem(originalPath, content.Length, DateTimeOffset.UtcNow, stored, false));
    }

    public IReadOnlyList<RecycledItem> List(int max) => [.. _items.Take(max)];

    public bool Restore(RecycledItem item, string destination)
    {
        if (item.IsDirectory)
        {
            Directory.Move(item.StoredPath, destination);
        }
        else
        {
            File.Move(item.StoredPath, destination);
        }

        _items.Remove(item);
        return true;
    }

    public RecycleBinStatus Status() => new(_items.Count, _items.Sum(i => i.Size));

    public bool Empty()
    {
        EmptyCalled = true;
        foreach (var item in _items)
        {
            if (item.IsDirectory)
            {
                Directory.Delete(item.StoredPath, true);
            }
            else
            {
                File.Delete(item.StoredPath);
            }
        }

        _items.Clear();
        return true;
    }
}

internal sealed class FakeVolumes : IVolumeInfo
{
    public long? Free = long.MaxValue / 2;
    public Func<string, string> Volume = _ => "C:\\";
    public readonly List<DriveSummary> DriveList = [new("C:\\", "System", "Fixed", 500L * 1024 * 1024 * 1024, 120L * 1024 * 1024 * 1024)];

    public long? FreeBytes(string path) => Free;

    public string VolumeOf(string path) => Volume(path);

    public IReadOnlyList<DriveSummary> Drives() => DriveList;
}

internal sealed class FakeCapture : IScreenCapture
{
    public readonly List<string> Calls = [];
    public bool Fail;

    public CaptureResult CaptureScreen(string file)
    {
        Calls.Add("screen");
        if (Fail)
        {
            return new CaptureResult(false, 0, 0, "ما أقدر ألتقط الشاشة الآن.");
        }

        File.WriteAllBytes(file, [0x89, 0x50, 0x4E, 0x47, 1, 2, 3]);
        return new CaptureResult(true, 1920, 1080, null);
    }

    public CaptureResult CaptureWindow(long handle, string file)
    {
        Calls.Add("window:" + handle);
        File.WriteAllBytes(file, [0x89, 0x50, 0x4E, 0x47, 9]);
        return new CaptureResult(true, 800, 600, null);
    }
}

internal sealed class FakeShell : IShellOpener
{
    public readonly List<string> Calls = [];

    public bool OpenItem(string path)
    {
        Calls.Add("open:" + path);
        return true;
    }

    public bool OpenFolder(string path)
    {
        Calls.Add("folder:" + path);
        return true;
    }

    public bool Reveal(string path)
    {
        Calls.Add("reveal:" + path);
        return true;
    }

    public bool OpenWith(string applicationLaunchTarget, string path)
    {
        Calls.Add("with:" + applicationLaunchTarget + ":" + path);
        return true;
    }
}

internal sealed class FakeSampler : IProcessSampler
{
    public IReadOnlyList<ProcessUsage> Usage =
    [
        new("chrome", 12, 14.5, 2_400_000_000, 300),
        new("Code", 6, 3.2, 1_100_000_000, 120),
        new("explorer", 1, 0.4, 150_000_000, 900),
    ];

    public IReadOnlyList<ProcessUsage> Sample(TimeSpan window, CancellationToken cancellationToken) => Usage;
}

internal sealed class FakeDelivery : IOwnerDelivery
{
    public bool CanDeliver { get; set; } = true;

    public long MaxFileBytes { get; set; } = 50L * 1024 * 1024;

    public bool Throw;
    public readonly List<(string Name, byte[] Content)> Files = [];
    public readonly List<string> Photos = [];

    public Task<bool> SendFileAsync(string path, string caption, CancellationToken cancellationToken)
    {
        if (Throw)
        {
            throw new IOException("connection lost");
        }

        Files.Add((Path.GetFileName(path), File.ReadAllBytes(path)));
        return Task.FromResult(true);
    }

    public Task<bool> SendPhotoAsync(string path, string caption, CancellationToken cancellationToken)
    {
        if (Throw)
        {
            throw new IOException("connection lost");
        }

        Photos.Add(Path.GetFileName(path));
        return Task.FromResult(true);
    }
}

/// <summary>An approval gate that records what the owner was shown, can change the world before answering, and answers as configured.</summary>
internal sealed class ComputerGate(bool approve, Action? beforeAnswer = null) : IApprovalGate
{
    public readonly List<ApprovalRequest> Requests = [];

    public Task<ApprovalDecision> RequestAsync(ApprovalRequest request, CancellationToken cancellationToken = default)
    {
        lock (Requests)
        {
            Requests.Add(request);
        }

        beforeAnswer?.Invoke();
        return Task.FromResult(new ApprovalDecision(request.CallId, request.Fingerprint, approve, "approval-1"));
    }
}

/// <summary>
/// A sandbox "computer": an owner profile with the usual folders, a Windows folder, another user and application data, all under one
/// temporary root, with fake Recycle Bin, volumes, capture, shell and delivery. Nothing outside the root is ever touched.
/// </summary>
internal sealed class ComputerRig : IDisposable
{
    public readonly string Root;
    public readonly string Profile;
    public readonly string DataDirectory;
    public readonly FakeBin Bin;
    public readonly FakeVolumes Volumes = new();
    public readonly FakeCapture Capture = new();
    public readonly FakeShell Shell = new();
    public readonly FakeSampler Sampler = new();
    public readonly FakeDelivery Delivery = new();
    public readonly TestTime Time = new(DateTimeOffset.UtcNow);
    public readonly ComputerEnvironment Environment;
    public readonly ComputerControl Computer;
    public readonly ComputerPlatform Platform;
    public readonly Harness H;
    private readonly bool _deliver;

    public ComputerRig(bool deliver = false, FakeSystem? system = null, DesktopRig? windows = null, string[]? withoutFolders = null)
    {
        _deliver = deliver;
        Root = Directory.CreateTempSubdirectory("jarvis-cc-").FullName;
        var users = Path.Combine(Root, "Users");
        Profile = Path.Combine(users, "owner");
        DataDirectory = Path.Combine(Root, "jarvis-data");
        var folders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["desktop"] = Path.Combine(Profile, "Desktop"),
            ["downloads"] = Path.Combine(Profile, "Downloads"),
            ["documents"] = Path.Combine(Profile, "Documents"),
            ["pictures"] = Path.Combine(Profile, "Pictures"),
            ["videos"] = Path.Combine(Profile, "Videos"),
            ["music"] = Path.Combine(Profile, "Music"),
        };
        foreach (var folder in folders.Values.Concat([
            Path.Combine(users, "other", "Documents"),
            Path.Combine(Root, "Windows", "System32"),
            Path.Combine(Root, "Program Files"),
            Path.Combine(Profile, "AppData", "Roaming"),
            Path.Combine(Profile, "AppData", "Local", "Temp"),
            Path.Combine(Profile, ".ssh"),
            DataDirectory,
        ]))
        {
            Directory.CreateDirectory(folder);
        }

        foreach (var key in withoutFolders ?? [])
        {
            folders.Remove(key);
        }

        Environment = new ComputerEnvironment
        {
            Folders = folders,
            UserProfile = Profile,
            UsersRoot = users,
            ProtectedRoots = [Path.Combine(Root, "Windows"), Path.Combine(Root, "Program Files")],
            NoMutationRoots = [Path.Combine(Profile, "AppData", "Roaming"), Path.Combine(Profile, "AppData", "Local")],
            PrivateDirectory = DataDirectory,
            TempDirectory = Path.Combine(Profile, "AppData", "Local", "Temp"),
            SystemDriveRoot = Path.GetPathRoot(Root)!,
            ScreenshotDirectory = Path.Combine(Profile, "Pictures", "JARVIS Screenshots"),
            InboxDirectory = Path.Combine(Profile, "Downloads", "JARVIS Inbox"),
            DriveRoots = () => [Root],
        };
        Bin = new FakeBin(Path.Combine(Root, "recycle"));
        Platform = new ComputerPlatform
        {
            RecycleBin = Bin,
            Volumes = Volumes,
            Capture = Capture,
            Shell = Shell,
            Processes = Sampler,
        };
        Computer = new ComputerControl(Environment, Platform, Time);
        if (deliver)
        {
            Computer.Delivery = Delivery;
        }

        H = new Harness(windows?.Processes ?? new RecordingProcesses(), existingDirectory: DataDirectory, desktop: windows?.Desktop, system: system, computer: Computer);
    }

    /// <summary>A second process over the same data and the same machine: its in-memory approval snapshots and handles are empty.</summary>
    public Harness Restart()
    {
        var fresh = new ComputerControl(Environment, Platform, Time);
        if (_deliver)
        {
            fresh.Delivery = Delivery;
        }

        return new Harness(new RecordingProcesses(), existingDirectory: DataDirectory, computer: fresh);
    }

    /// <summary>The typed action a tool call would become, for tests that drive the operations directly.</summary>
    public ComputerAction Action(string tool, object args)
    {
        var valid = Assert.IsType<ToolValidation.Valid>(H.Registry.Validate(new ToolCall("1", tool, Json(args))));
        return Computer.Build(tool, valid.Arguments, H.Runtime.Catalog, H.Desktop).Action!;
    }

    public string Desktop => Path.Combine(Profile, "Desktop");

    public string Downloads => Path.Combine(Profile, "Downloads");

    public string Documents => Path.Combine(Profile, "Documents");

    public string Pictures => Path.Combine(Profile, "Pictures");

    public static string Json(object value) => JsonSerializer.Serialize(value);

    public string Make(string path, string content = "x")
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    public string Audit => string.Join("\n", H.AuditLines);

    public async Task<(string Content, int Asked)> Call(string tool, object args, bool approve = true)
    {
        var gate = new AutoGate(approve);
        var brain = new BrainService(new ScriptLlm(Flow.Call(tool, Json(args)), Flow.Say("ok")), H.Registry, gate);
        await brain.RespondAsync("go");
        return (Flow.Last(brain), gate.Asked);
    }

    public async Task<(string Content, ComputerGate Gate)> CallWith(string tool, object args, ComputerGate gate)
    {
        var brain = new BrainService(new ScriptLlm(Flow.Call(tool, Json(args)), Flow.Say("ok")), H.Registry, gate);
        await brain.RespondAsync("go");
        return (Flow.Last(brain), gate);
    }

    public static JsonElement Parse(string content) => JsonDocument.Parse(content).RootElement;

    public void Dispose()
    {
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            // A sandbox leftover in the temp folder is harmless.
        }
    }
}

public class PathPolicyTests
{
    private static PathPolicy Policy(ComputerRig rig) => rig.Computer.Policy;

    [Theory]
    [InlineData("Desktop", "desktop")]
    [InlineData("desktop", "desktop")]
    [InlineData("سطح المكتب", "desktop")]
    [InlineData("الديسكتوب", "desktop")]
    [InlineData("Downloads", "downloads")]
    [InlineData("التنزيلات", "downloads")]
    [InlineData("المستندات", "documents")]
    [InlineData("Pictures", "pictures")]
    [InlineData("الصور", "pictures")]
    public void Natural_folder_names_resolve_in_both_languages(string spoken, string key)
    {
        using var rig = new ComputerRig();
        var found = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve(spoken, PathUse.List, true));
        Assert.Equal(rig.Environment.Folders[key], found.Path);
    }

    [Fact]
    public void A_name_under_an_alias_resolves_even_when_it_does_not_exist_yet()
    {
        using var rig = new ComputerRig();
        var found = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve("سطح المكتب\\University", PathUse.Mutate, false));
        Assert.Equal(Path.Combine(rig.Desktop, "University"), found.Path);
    }

    [Fact]
    public void A_bare_name_resolves_only_when_exactly_one_owner_folder_has_it_and_never_guesses()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "report.pdf"));
        var one = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve("report.pdf", PathUse.Read, true));
        Assert.Equal(Path.Combine(rig.Downloads, "report.pdf"), one.Path);

        rig.Make(Path.Combine(rig.Desktop, "report.pdf"));
        var many = Assert.IsType<PathResolution.Ambiguous>(rig.Computer.Resolver.Resolve("report.pdf", PathUse.Read, true));
        Assert.Equal(2, many.Candidates.Count);

        Assert.IsType<PathResolution.NotFound>(rig.Computer.Resolver.Resolve("nothing-here.txt", PathUse.Read, true));
    }

    [Fact]
    public void An_explicit_absolute_path_wins_over_ambiguity()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "report.pdf"));
        var desktop = rig.Make(Path.Combine(rig.Desktop, "report.pdf"));
        var found = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve(desktop, PathUse.Read, true));
        Assert.Equal(desktop, found.Path);
    }

    [Theory]
    [InlineData("Desktop\\..\\..\\..\\Windows\\x.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("\\\\server\\share\\file.txt")]
    [InlineData("\\\\?\\C:\\Windows\\x")]
    [InlineData("Desktop\\file.txt:stream")]
    [InlineData("Desktop\\CON")]
    [InlineData("Desktop\\a<b.txt")]
    [InlineData("Desktop\\name. ")]
    public void Traversal_network_device_stream_and_invalid_names_are_refused(string text)
    {
        using var rig = new ComputerRig();
        var result = rig.Computer.Resolver.Resolve(text, PathUse.Mutate, false);
        Assert.IsNotType<PathResolution.Found>(result);
    }

    [Fact]
    public void Protected_places_can_be_listed_but_never_changed()
    {
        using var rig = new ComputerRig();
        var windows = Path.Combine(rig.Root, "Windows", "System32");
        Assert.Equal(PathVerdict.Allowed, Policy(rig).Evaluate(windows, PathUse.List));
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(windows, PathUse.Mutate));
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(Path.Combine(rig.Root, "Program Files", "App"), PathUse.Mutate));
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(Path.Combine(rig.Profile, "AppData", "Roaming", "App"), PathUse.Mutate));
        Assert.Equal(PathVerdict.Allowed, Policy(rig).Evaluate(Path.Combine(rig.Profile, "AppData", "Local", "Temp", "x.tmp"), PathUse.Mutate));
        Assert.Equal(PathVerdict.Allowed, Policy(rig).Evaluate(Path.Combine(rig.Desktop, "x"), PathUse.Mutate));
    }

    [Fact]
    public void The_owner_folders_themselves_are_never_moved_renamed_or_deleted()
    {
        using var rig = new ComputerRig();
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(rig.Desktop, PathUse.Mutate));
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(rig.Profile, PathUse.Mutate));
        Assert.Equal(PathVerdict.Protected, Policy(rig).Evaluate(Path.GetPathRoot(rig.Root)!, PathUse.Mutate));
    }

    [Fact]
    public void Another_users_profile_and_jarvis_own_data_are_closed_for_every_use()
    {
        using var rig = new ComputerRig();
        var other = Path.Combine(rig.Root, "Users", "other", "Documents", "a.txt");
        foreach (var use in new[] { PathUse.List, PathUse.Read, PathUse.Mutate })
        {
            Assert.Equal(PathVerdict.OtherUser, Policy(rig).Evaluate(other, use));
            Assert.Equal(PathVerdict.Private, Policy(rig).Evaluate(Path.Combine(rig.DataDirectory, "audit.jsonl"), use));
        }
    }

    [Fact]
    public void Credential_and_key_material_is_never_read_or_sent()
    {
        using var rig = new ComputerRig();
        Assert.Equal(PathVerdict.Sensitive, Policy(rig).Evaluate(Path.Combine(rig.Profile, ".ssh", "id_rsa"), PathUse.List));
        foreach (var name in new[] { "id_rsa", "server.pem", "wallet.key", "my passwords.txt", "vault.kdbx", ".env", ".env.local", "Login Data", "credentials.json", "backup.pfx" })
        {
            Assert.Equal(PathVerdict.Sensitive, Policy(rig).Evaluate(Path.Combine(rig.Desktop, name), PathUse.Read));
        }

        Assert.Equal(PathVerdict.Allowed, Policy(rig).Evaluate(Path.Combine(rig.Desktop, "notes.txt"), PathUse.Read));
    }

    [Theory]
    [InlineData("setup.exe", true)]
    [InlineData("run.bat", true)]
    [InlineData("go.cmd", true)]
    [InlineData("x.ps1", true)]
    [InlineData("pack.msi", true)]
    [InlineData("a.vbs", true)]
    [InlineData("a.js", true)]
    [InlineData("a.lnk", true)]
    [InlineData("a.reg", true)]
    [InlineData("a.py", true)]
    [InlineData("photo.png", false)]
    [InlineData("notes.txt", false)]
    [InlineData("report.pdf", false)]
    [InlineData("archive.zip", false)]
    public void Programs_and_scripts_are_recognised_by_type(string name, bool executable) =>
        Assert.Equal(executable, PathPolicy.IsExecutable(name));

    [Fact]
    public void Handles_refer_to_exactly_the_shown_item_and_expire()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "a.txt"));
        var id = rig.Computer.Handles.Issue(file);
        Assert.True(FileHandles.IsHandle(id));
        Assert.Equal(id, rig.Computer.Handles.Issue(file));
        var found = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve(id, PathUse.Read, true));
        Assert.Equal(file, found.Path);

        Assert.IsType<PathResolution.NotFound>(rig.Computer.Resolver.Resolve("f-000000", PathUse.Read, true));
        rig.Time.Advance(FileHandles.Lifetime + TimeSpan.FromMinutes(1));
        Assert.IsType<PathResolution.NotFound>(rig.Computer.Resolver.Resolve(id, PathUse.Read, true));
    }

    [Fact]
    public void A_handle_never_bypasses_policy()
    {
        using var rig = new ComputerRig();
        var forbidden = Path.Combine(rig.Root, "Windows", "System32", "x.dll");
        File.WriteAllText(forbidden, "x");
        var id = rig.Computer.Handles.Issue(forbidden);
        Assert.IsType<PathResolution.Refused>(rig.Computer.Resolver.Resolve(id, PathUse.Mutate, true));
    }
}

public class ComputerActionFormTests
{
    [Fact]
    public void Actions_round_trip_exactly_and_unknown_or_malformed_text_is_not_an_action()
    {
        var action = new ComputerAction(ComputerOperation.Copy)
        {
            Sources = [new ComputerItem("C:\\a\\b.txt", false, 10, 1, 123)],
            Destination = "C:\\dest",
            Argument = "into",
        };
        Assert.Equal(action.Canonical, ComputerAction.TryParse(action.Canonical)!.Canonical);

        foreach (var bad in new[] { "", "powershell -c calc", "op=copy", "op=format-disk\nover=0\nown=0\nscratch=0\ndest=\narg=\ntext64=", action.Canonical + "\nextra=1" })
        {
            Assert.Null(ComputerAction.TryParse(bad));
        }
    }

    [Fact]
    public void Risk_follows_the_policy_table_in_code()
    {
        ComputerItem item = new("C:\\a.txt", false, 1, 1, 1);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.CreateFolder) { Destination = "C:\\x" }.Risk);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.Copy) { Sources = [item], Destination = "C:\\x", Argument = "into" }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.Copy) { Sources = [item], Destination = "C:\\x", Argument = "into", Overwrite = true }.Risk);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.Move) { Sources = [item], Destination = "C:\\x", Argument = "into" }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.Recycle) { Sources = [item] }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.DeletePermanent) { Sources = [item] }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.EmptyRecycleBin).Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.ReplaceText) { Destination = "C:\\a.txt" }.Risk);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.ReplaceText) { Destination = "C:\\a.txt", ScratchFile = true }.Risk);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.RestoreRecycled) { Argument = "C:\\a.txt", OwnItem = true }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.RestoreRecycled) { Argument = "C:\\a.txt" }.Risk);
        Assert.Equal(ComputerRisk.LowRisk, new ComputerAction(ComputerOperation.ArchiveCreate) { Sources = [item], Destination = "C:\\a.zip" }.Risk);
        Assert.Equal(ComputerRisk.ApprovalRequired, new ComputerAction(ComputerOperation.ArchiveExtract) { Sources = [item], Destination = "C:\\x", Overwrite = true }.Risk);
    }

    [Fact]
    public void Audit_text_names_paths_and_sizes_but_never_the_written_text()
    {
        var action = new ComputerAction(ComputerOperation.WriteText) { Destination = "C:\\a.txt", Text = "very private words" };
        Assert.DoesNotContain("private", action.AuditText);
        Assert.Contains("text of 18 characters", action.AuditText);
        Assert.Contains("C:\\a.txt", action.AuditText);
    }

    [Fact]
    public void Resource_keys_make_overlapping_paths_conflict()
    {
        var copy = new ComputerAction(ComputerOperation.Copy)
        {
            Sources = [new ComputerItem("C:\\a\\f.txt", false, 1, 1, 1)],
            Destination = "C:\\b",
            Argument = "into",
        };
        Assert.Contains("fs:C:\\A\\F.TXT", copy.ResourceKeys);
        Assert.Contains("fs:C:\\B", copy.ResourceKeys);
        Assert.Equal(["screen:capture"], new ComputerAction(ComputerOperation.Screenshot) { Argument = "desktop", Destination = "C:\\x.png" }.ResourceKeys);
    }
}

public class PathLockTests
{
    [Fact]
    public async Task The_same_path_and_its_parents_and_children_take_turns_but_independent_paths_do_not()
    {
        var locks = new PathLocks();
        var first = await locks.AcquireAsync(["fs:C:\\A\\FILE.TXT"], default);

        var sameFile = locks.AcquireAsync(["fs:C:\\A\\FILE.TXT"], default);
        var parent = locks.AcquireAsync(["fs:C:\\A"], default);
        var other = await locks.AcquireAsync(["fs:C:\\B\\FILE.TXT"], default);
        Assert.False(sameFile.IsCompleted);
        Assert.False(parent.IsCompleted);

        first.Dispose();
        using (await sameFile.WaitAsync(TimeSpan.FromSeconds(5)))
        {
            Assert.False(parent.IsCompleted);
        }

        using (await parent.WaitAsync(TimeSpan.FromSeconds(5)))
        {
        }

        other.Dispose();
        Assert.Equal(0, locks.HeldCount);
    }

    [Fact]
    public async Task A_cancelled_waiter_leaves_without_blocking_the_rest()
    {
        var locks = new PathLocks();
        var held = await locks.AcquireAsync(["fs:C:\\A"], default);
        using var cancel = new CancellationTokenSource();
        var waiting = locks.AcquireAsync(["fs:C:\\A"], cancel.Token);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        var next = locks.AcquireAsync(["fs:C:\\A"], default);
        held.Dispose();
        using (await next.WaitAsync(TimeSpan.FromSeconds(5)))
        {
        }
    }
}
