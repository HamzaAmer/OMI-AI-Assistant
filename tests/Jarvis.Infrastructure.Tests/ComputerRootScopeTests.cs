using Jarvis.Infrastructure.Computer;

namespace Jarvis.Infrastructure.Tests;

/// <summary>
/// A query scoped to a folder only inspects and returns items canonically inside that folder. The real failure: Windows pointed the
/// Downloads known folder at a drive root, so "Downloads" meant the whole drive.
/// </summary>
public class ComputerRootScopeTests
{
    private static string[] Locations(string content, string array) =>
        [.. ComputerRig.Parse(content).GetProperty(array).EnumerateArray().Select(e => e.GetProperty("location").GetString()!)];

    private static string OtherDrive(ComputerRig rig, string name)
    {
        var path = Path.Combine(rig.Root, "E-drive", "fake-root", name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return path;
    }

    private static void FillThreePlaces(ComputerRig rig)
    {
        rig.Make(Path.Combine(rig.Downloads, "in-downloads.bin"), new string('d', 300));
        rig.Make(Path.Combine(rig.Desktop, "on-desktop.bin"), new string('s', 900));
        File.WriteAllText(OtherDrive(rig, "other-drive.bin"), new string('e', 5000));
    }

    [Fact]
    public async Task Largest_files_scoped_to_Downloads_return_only_items_inside_Downloads()
    {
        using var rig = new ComputerRig();
        FillThreePlaces(rig);

        var (content, _) = await rig.Call("storage_report", new { view = "files", root = "Downloads" });
        var json = ComputerRig.Parse(content);

        Assert.Equal(rig.Downloads, json.GetProperty("root").GetString());
        Assert.Equal(["in-downloads.bin"], Computers.Names(json.GetProperty("largest")));
        Assert.All(Locations(content, "largest"), l => Assert.True(PathPolicy.IsUnder(l, rig.Downloads)));
        Assert.DoesNotContain("other-drive", content);
        Assert.DoesNotContain("on-desktop", content);
    }

    [Fact]
    public async Task Nested_downloads_folders_are_included()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "games", "deep", "big.bin"), new string('x', 4000));
        rig.Make(Path.Combine(rig.Downloads, "top.bin"), new string('x', 10));
        File.WriteAllText(OtherDrive(rig, "huge.bin"), new string('x', 90_000));

        var files = await rig.Call("storage_report", new { view = "files", root = "Downloads", limit = 5 });
        Assert.Equal(["big.bin", "top.bin"], Computers.Names(ComputerRig.Parse(files.Content).GetProperty("largest")));

        var folders = await rig.Call("storage_report", new { view = "folders", root = "Downloads" });
        Assert.Equal("games", Computers.Names(ComputerRig.Parse(folders.Content).GetProperty("largest"))[0]);
    }

    [Fact]
    public async Task A_sibling_folder_with_the_same_file_name_is_excluded()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "same.bin"), "small");
        rig.Make(Path.Combine(rig.Documents, "same.bin"), new string('x', 9000));
        rig.Make(Path.Combine(Path.GetDirectoryName(rig.Downloads)!, "Downloads-old", "same.bin"), new string('x', 9000));

        var search = await rig.Call("fs_search", new { name = "same", root = "Downloads" });
        Assert.Equal([rig.Downloads], Locations(search.Content, "results"));

        var largest = await rig.Call("storage_report", new { view = "files", root = "Downloads" });
        Assert.Equal([rig.Downloads], Locations(largest.Content, "largest"));
    }

    [Fact]
    public async Task Another_drive_is_never_part_of_a_scoped_query()
    {
        using var rig = new ComputerRig();
        FillThreePlaces(rig);
        rig.Volumes.DriveList.Add(new DriveSummary(Path.Combine(rig.Root, "E-drive") + "\\", "E", "Fixed", 1000, 500));

        foreach (var view in new[] { "files", "folders" })
        {
            var (content, _) = await rig.Call("storage_report", new { view, root = "Downloads" });
            Assert.DoesNotContain("E-drive", content);
            Assert.DoesNotContain("fake-root", content);
        }
    }

    [Fact]
    public async Task An_alias_with_no_trustworthy_folder_fails_cleanly_and_never_widens()
    {
        using var rig = new ComputerRig(withoutFolders: ["downloads"]);
        FillThreePlaces(rig);
        rig.Make(Path.Combine(rig.Desktop, "Downloads", "decoy.bin"), new string('x', 7000));

        foreach (var call in new (string Tool, object Args)[]
        {
            ("storage_report", new { view = "files", root = "Downloads" }),
            ("storage_report", new { view = "files", root = "التنزيلات" }),
            ("fs_search", new { name = "bin", root = "Downloads" }),
            ("fs_list", new { path = "Downloads" }),
        })
        {
            var (content, _) = await rig.Call(call.Tool, call.Args);
            Assert.NotEmpty(Computers.Error(content));
            Assert.DoesNotContain("decoy", content);
            Assert.DoesNotContain("other-drive", content);
        }

        // With no root given the default is Downloads: it is an error, not "everything".
        var noRoot = await rig.Call("storage_report", new { view = "files" });
        Assert.NotEmpty(Computers.Error(noRoot.Content));
    }

    [Fact]
    public async Task An_explicit_machine_wide_query_inspects_every_drive_on_purpose()
    {
        using var rig = new ComputerRig();
        var driveA = Path.Combine(rig.Root, "driveA");
        var driveB = Path.Combine(rig.Root, "driveB");
        rig.Make(Path.Combine(driveA, "a.bin"), new string('a', 100));
        rig.Make(Path.Combine(driveB, "b.bin"), new string('b', 200));
        rig.Volumes.DriveList.Clear();
        rig.Volumes.DriveList.Add(new DriveSummary(driveA + "\\", "A", "Fixed", 1000, 500));
        rig.Volumes.DriveList.Add(new DriveSummary(driveB + "\\", "B", "Fixed", 1000, 500));

        var (content, _) = await rig.Call("storage_report", new { view = "files", scope = "all_drives" });
        var json = ComputerRig.Parse(content);

        Assert.Equal(2, json.GetProperty("within").GetArrayLength());
        Assert.Equal(["b.bin", "a.bin"], Computers.Names(json.GetProperty("largest")));
    }

    [Theory]
    [InlineData("التنزيلات", "Downloads")]
    [InlineData("سطح المكتب", "Desktop")]
    [InlineData("المستندات", "Documents")]
    [InlineData("الصور", "Pictures")]
    [InlineData("الفيديوهات", "Videos")]
    [InlineData("الموسيقى", "Music")]
    public void Arabic_and_English_aliases_resolve_to_the_same_exact_folder(string arabic, string english)
    {
        using var rig = new ComputerRig();
        var a = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve(arabic, PathUse.List, true));
        var e = Assert.IsType<PathResolution.Found>(rig.Computer.Resolver.Resolve(english, PathUse.List, true));
        Assert.Equal(e.Path, a.Path);
        Assert.Equal(Path.Combine(rig.Profile, english), a.Path);
    }

    [Fact]
    public async Task Search_and_recent_files_scoped_to_Downloads_do_not_leak()
    {
        using var rig = new ComputerRig();
        FillThreePlaces(rig);
        rig.Make(Path.Combine(rig.Downloads, "nested", "report.pdf"), "pdf");
        rig.Make(Path.Combine(rig.Documents, "report.pdf"), "pdf");

        var search = await rig.Call("fs_search", new { name = "report", root = "Downloads" });
        Assert.All(Locations(search.Content, "results"), l => Assert.True(PathPolicy.IsUnder(l, rig.Downloads)));
        Assert.Equal(1, ComputerRig.Parse(search.Content).GetProperty("matched").GetInt32());

        var recent = await rig.Call("fs_search", new { root = "Downloads", sort = "date", order = "desc", days = 7 });
        var places = Locations(recent.Content, "results");
        Assert.NotEmpty(places);
        Assert.All(places, l => Assert.True(PathPolicy.IsUnder(l, rig.Downloads)));
        Assert.DoesNotContain("other-drive", recent.Content);

        var biggest = await rig.Call("fs_search", new { root = "Downloads", sort = "size", order = "desc", kind = "file" });
        Assert.All(Locations(biggest.Content, "results"), l => Assert.True(PathPolicy.IsUnder(l, rig.Downloads)));
    }

    [Fact]
    public async Task A_search_without_a_root_only_uses_the_resolved_owner_folders()
    {
        using var rig = new ComputerRig(withoutFolders: ["videos", "downloads"]);
        FillThreePlaces(rig);
        rig.Make(Path.Combine(rig.Documents, "in-documents.bin"), "x");

        var (content, _) = await rig.Call("fs_search", new { sort = "size", order = "desc", kind = "file" });
        var places = Locations(content, "results");
        Assert.Contains(rig.Documents, places);
        Assert.DoesNotContain(places, l => l.Contains("E-drive", StringComparison.Ordinal));
        Assert.DoesNotContain(places, l => PathPolicy.IsUnder(l, rig.Downloads));
    }

    [Fact]
    public void A_known_folder_that_windows_points_at_a_drive_root_is_not_trusted()
    {
        var profile = Path.Combine(Path.GetTempPath(), "jarvis-kf-" + Guid.NewGuid().ToString("N")[..8], "owner");
        var users = Path.GetDirectoryName(profile)!;
        Directory.CreateDirectory(Path.Combine(profile, "Downloads"));
        try
        {
            string[] system = ["C:\\Windows"];
            Assert.Equal(Path.Combine(profile, "Downloads"), ComputerEnvironment.UsableFolder("E:\\", profile, users, system, "Downloads"));
            Assert.Equal(Path.Combine(profile, "Downloads"), ComputerEnvironment.UsableFolder("E:", profile, users, system, "Downloads"));
            Assert.Equal(Path.Combine(profile, "Downloads"), ComputerEnvironment.UsableFolder(null, profile, users, system, "Downloads"));
            Assert.Equal(Path.Combine(profile, "Downloads"), ComputerEnvironment.UsableFolder(profile, profile, users, system, "Downloads"));
            Assert.Equal(Path.Combine(profile, "Downloads"), ComputerEnvironment.UsableFolder("C:\\Windows\\Temp", profile, users, system, "Downloads"));
            Assert.Null(ComputerEnvironment.UsableFolder("E:\\", profile, users, system, "Videos"));
            Assert.Equal("E:\\Downloads", ComputerEnvironment.UsableFolder("E:\\Downloads", profile, users, system, "Downloads"));
        }
        finally
        {
            Directory.Delete(users, recursive: true);
        }
    }
}
