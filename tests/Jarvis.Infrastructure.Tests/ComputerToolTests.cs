using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Jarvis.Brain;
using Jarvis.Infrastructure.Computer;
using Jarvis.Infrastructure.SystemControl;

namespace Jarvis.Infrastructure.Tests;

internal static class Computers
{
    public static string Error(string content) =>
        JsonDocument.Parse(content).RootElement.TryGetProperty("error", out var error) ? error.GetString() ?? string.Empty : string.Empty;

    public static bool Succeeded(string content) =>
        JsonDocument.Parse(content).RootElement.TryGetProperty("status", out var status) && status.GetString() == "success";

    public static string[] Names(JsonElement array, string property = "name") =>
        [.. array.EnumerateArray().Select(e => e.GetProperty(property).GetString()!)];

    public static string TaskStates(Harness h) => string.Join(",", h.Scalars("SELECT json_extract(json, '$.state') FROM tasks"));

    /// <summary>Makes a directory junction for link-safety tests. False when the machine does not allow it.</summary>
    public static bool TryJunction(string link, string target)
    {
        try
        {
            var info = new ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            info.ArgumentList.Add("/c");
            info.ArgumentList.Add($"mklink /J \"{link}\" \"{target}\"");
            using var process = Process.Start(info)!;
            process.WaitForExit(10_000);
            return Directory.Exists(link) && new DirectoryInfo(link).LinkTarget is not null;
        }
        catch (Exception failure) when (failure is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }
}

public class ComputerReadTests
{
    [Fact]
    public async Task Listing_a_folder_returns_ids_kinds_sizes_and_hides_hidden_system_files()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"), new string('a', 10));
        rig.Make(Path.Combine(rig.Desktop, "b.pdf"), new string('b', 100));
        Directory.CreateDirectory(Path.Combine(rig.Desktop, "sub"));
        var hidden = rig.Make(Path.Combine(rig.Desktop, "desktop.ini"));
        File.SetAttributes(hidden, FileAttributes.Hidden | FileAttributes.System);

        var (content, asked) = await rig.Call("fs_list", new { path = "Desktop", sort = "size", order = "desc" });
        var json = ComputerRig.Parse(content);

        Assert.Equal(0, asked);
        Assert.Equal(3, json.GetProperty("total").GetInt32());
        var names = Computers.Names(json.GetProperty("entries"));
        Assert.Equal("b.pdf", names[0]);
        Assert.DoesNotContain("desktop.ini", names);
        Assert.All(json.GetProperty("entries").EnumerateArray(), e => Assert.True(FileHandles.IsHandle(e.GetProperty("id").GetString())));
        Assert.Equal("document", json.GetProperty("entries")[0].GetProperty("kind").GetString());
    }

    [Fact]
    public async Task A_large_folder_is_bounded_not_dumped()
    {
        using var rig = new ComputerRig();
        for (var i = 0; i < 150; i++)
        {
            rig.Make(Path.Combine(rig.Downloads, $"f{i:000}.txt"));
        }

        var (content, _) = await rig.Call("fs_list", new { path = "Downloads", limit = 20 });
        var json = ComputerRig.Parse(content);
        Assert.Equal(150, json.GetProperty("total").GetInt32());
        Assert.Equal(20, json.GetProperty("shown").GetInt32());
        Assert.True(json.GetProperty("more").GetBoolean());
    }

    [Fact]
    public async Task Details_of_a_folder_count_its_items_and_size()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "proj", "a.txt"), new string('a', 1000));
        rig.Make(Path.Combine(rig.Desktop, "proj", "deep", "b.txt"), new string('b', 500));

        var (content, _) = await rig.Call("fs_info", new { path = "Desktop\\proj" });
        var json = ComputerRig.Parse(content);
        Assert.True(json.GetProperty("folder").GetBoolean());
        Assert.Equal(2, json.GetProperty("files").GetInt32());
        Assert.Equal("1.5 KB", json.GetProperty("size").GetString());
    }

    [Fact]
    public async Task Search_finds_by_name_extension_and_recency_and_gives_ids()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "report final.pdf"));
        rig.Make(Path.Combine(rig.Documents, "report.pdf"));
        rig.Make(Path.Combine(rig.Pictures, "photo.png"));
        var old = rig.Make(Path.Combine(rig.Documents, "report old.txt"));
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-200));

        var byName = ComputerRig.Parse((await rig.Call("fs_search", new { name = "report" })).Content);
        Assert.Equal(3, byName.GetProperty("matched").GetInt32());

        var pdfs = ComputerRig.Parse((await rig.Call("fs_search", new { extension = "pdf" })).Content);
        Assert.Equal(["report final.pdf", "report.pdf"], Computers.Names(pdfs.GetProperty("results")).Order().ToArray());

        var recent = ComputerRig.Parse((await rig.Call("fs_search", new { name = "report", days = 30 })).Content);
        Assert.DoesNotContain("report old.txt", Computers.Names(recent.GetProperty("results")));
    }

    [Fact]
    public async Task The_largest_files_are_found_by_size_ordering()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "small.bin"), new string('x', 10));
        rig.Make(Path.Combine(rig.Downloads, "big.bin"), new string('x', 5000));
        rig.Make(Path.Combine(rig.Documents, "mid.bin"), new string('x', 800));

        var json = ComputerRig.Parse((await rig.Call("fs_search", new { sort = "size", order = "desc", limit = 2, kind = "file" })).Content);
        Assert.Equal(["big.bin", "mid.bin"], Computers.Names(json.GetProperty("results")));
    }

    [Fact]
    public async Task A_vague_search_with_no_criteria_is_refused_instead_of_crawling()
    {
        using var rig = new ComputerRig();
        var (content, _) = await rig.Call("fs_search", new { kind = "any" });
        Assert.Contains("حدد", Computers.Error(content));
    }

    [Fact]
    public async Task Search_never_returns_protected_or_private_places()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Root, "Users", "other", "Documents", "secret-report.txt"));
        rig.Make(Path.Combine(rig.Profile, ".ssh", "report-key"));
        rig.Make(Path.Combine(rig.Documents, "report.txt"));

        var json = ComputerRig.Parse((await rig.Call("fs_search", new { name = "report", root = rig.Profile })).Content);
        Assert.Equal(["report.txt"], Computers.Names(json.GetProperty("results")));
    }

    [Fact]
    public async Task Text_files_are_read_bounded_and_binary_or_secret_files_are_not()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Documents, "notes.txt"), "مرحبا JARVIS — hello");
        rig.Make(Path.Combine(rig.Documents, "long.txt"), new string('z', 20_000));
        File.WriteAllBytes(Path.Combine(rig.Documents, "image.bin"), [1, 2, 0, 3, 0, 255, 0]);
        rig.Make(Path.Combine(rig.Documents, "my passwords.txt"), "hunter2");

        var notes = ComputerRig.Parse((await rig.Call("fs_read_text", new { path = "Documents\\notes.txt" })).Content);
        Assert.Equal("مرحبا JARVIS — hello", notes.GetProperty("text").GetString());

        var longText = ComputerRig.Parse((await rig.Call("fs_read_text", new { path = "Documents\\long.txt", max_chars = 100 })).Content);
        Assert.Equal(100, longText.GetProperty("text").GetString()!.Length);
        Assert.True(longText.GetProperty("truncated").GetBoolean());

        Assert.Contains("ثنائي", Computers.Error((await rig.Call("fs_read_text", new { path = "Documents\\image.bin" })).Content));
        var secret = (await rig.Call("fs_read_text", new { path = "Documents\\my passwords.txt" })).Content;
        Assert.Contains("حساس", Computers.Error(secret));
        Assert.DoesNotContain("hunter2", secret);
    }

    [Fact]
    public async Task Storage_reports_drives_and_the_largest_files_and_folders_without_deleting()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "big", "1.bin"), new string('x', 5000));
        rig.Make(Path.Combine(rig.Downloads, "big", "2.bin"), new string('x', 3000));
        rig.Make(Path.Combine(rig.Downloads, "small.txt"), "ten bytes!");

        var drives = ComputerRig.Parse((await rig.Call("storage_report", new { view = "drives" })).Content);
        Assert.Equal(1, drives.GetProperty("drives").GetArrayLength());

        var folders = ComputerRig.Parse((await rig.Call("storage_report", new { view = "folders", root = "Downloads" })).Content);
        Assert.Equal("big", Computers.Names(folders.GetProperty("largest"))[0]);

        var files = ComputerRig.Parse((await rig.Call("storage_report", new { view = "files", root = "Downloads", limit = 1 })).Content);
        Assert.Equal(["1.bin"], Computers.Names(files.GetProperty("largest")));
        Assert.True(File.Exists(Path.Combine(rig.Downloads, "big", "1.bin")));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task A_scan_over_its_budget_says_it_is_partial()
    {
        using var rig = new ComputerRig();
        for (var i = 0; i < 30; i++)
        {
            rig.Make(Path.Combine(rig.Downloads, $"f{i}.bin"), "x");
        }

        var scan = rig.Computer.Storage.Scan(rig.Downloads, 5, TimeSpan.FromSeconds(10), 10, default);
        Assert.True(scan.Truncated);
        await Task.CompletedTask;
    }

    [Fact]
    public async Task Resource_visibility_returns_top_consumers_by_name_without_process_ids()
    {
        using var rig = new ComputerRig();
        var byMemory = (await rig.Call("top_processes", new { limit = 2 })).Content;
        Assert.Equal(["chrome", "Code"], Computers.Names(ComputerRig.Parse(byMemory).GetProperty("processes")));
        Assert.DoesNotContain("pid", byMemory, StringComparison.OrdinalIgnoreCase);

        var byCpu = ComputerRig.Parse((await rig.Call("top_processes", new { by = "cpu", limit = 1 })).Content);
        Assert.Equal("chrome", byCpu.GetProperty("processes")[0].GetProperty("name").GetString());
    }

    [Fact]
    public async Task Two_search_results_are_told_apart_by_their_ids_and_followed_up_exactly()
    {
        using var rig = new ComputerRig();
        var first = rig.Make(Path.Combine(rig.Downloads, "report a.pdf"), "A");
        var second = rig.Make(Path.Combine(rig.Documents, "report b.pdf"), "B");

        var json = ComputerRig.Parse((await rig.Call("fs_search", new { name = "report", extension = "pdf" })).Content);
        var results = json.GetProperty("results").EnumerateArray().ToArray();
        var secondId = results.Single(r => r.GetProperty("name").GetString() == "report b.pdf").GetProperty("id").GetString();

        var moved = await rig.Call("fs_move", new { source = secondId, destination = "Desktop" });
        Assert.True(Computers.Succeeded(moved.Content));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "report b.pdf")));
        Assert.False(File.Exists(second));
        Assert.True(File.Exists(first));
    }

    [Fact]
    public async Task A_stale_reference_fails_closed_and_nothing_is_guessed()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Downloads, "x.txt"));
        var id = rig.Computer.Handles.Issue(file);
        rig.Time.Advance(TimeSpan.FromHours(2));

        var (content, _) = await rig.Call("fs_move", new { source = id, destination = "Desktop" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Links_are_shown_as_links_and_never_followed_by_search_or_copy()
    {
        using var rig = new ComputerRig();
        var target = Path.Combine(rig.Documents, "real");
        rig.Make(Path.Combine(target, "inside report.txt"));
        var link = Path.Combine(rig.Desktop, "shortcut-folder");
        if (!Computers.TryJunction(link, target))
        {
            return;
        }

        var listing = ComputerRig.Parse((await rig.Call("fs_list", new { path = "Desktop" })).Content);
        Assert.Equal("link", listing.GetProperty("entries")[0].GetProperty("kind").GetString());

        var found = ComputerRig.Parse((await rig.Call("fs_search", new { name = "inside", root = "Desktop" })).Content);
        Assert.Equal(0, found.GetProperty("matched").GetInt32());

        var deleted = await rig.Call("fs_delete", new { path = link });
        Assert.Contains("رابط", Computers.Error(deleted.Content));
        Assert.True(File.Exists(Path.Combine(target, "inside report.txt")));
    }
}

public class ComputerCreateCopyMoveTests
{
    [Fact]
    public async Task Creating_a_folder_is_routine_goes_through_the_protected_path_and_never_replaces()
    {
        using var rig = new ComputerRig();
        var (content, asked) = await rig.Call("fs_create_folder", new { path = "سطح المكتب\\University" });

        Assert.Equal(0, asked);
        Assert.True(Computers.Succeeded(content));
        Assert.True(Directory.Exists(Path.Combine(rig.Desktop, "University")));
        Assert.Contains("create-folder", rig.Audit);
        Assert.Equal("SUCCEEDED", Computers.TaskStates(rig.H));

        var again = await rig.Call("fs_create_folder", new { path = "Desktop\\University" });
        Assert.Contains("موجود", Computers.Error(again.Content));
    }

    [Fact]
    public async Task Writing_text_creates_a_new_file_never_overwrites_and_keeps_the_text_out_of_the_audit()
    {
        using var rig = new ComputerRig();
        var path = Path.Combine(rig.Desktop, "note.txt");

        var created = await rig.Call("fs_write_text", new { path = "Desktop\\note.txt", text = "Hello from JARVIS secret-token-42" });
        Assert.True(Computers.Succeeded(created.Content));
        Assert.Equal("Hello from JARVIS secret-token-42", File.ReadAllText(path));
        Assert.DoesNotContain("secret-token-42", rig.Audit);
        Assert.DoesNotContain("Hello from JARVIS", string.Join("\n", rig.H.EventLines));

        var collision = await rig.Call("fs_write_text", new { path = "Desktop\\note.txt", text = "other" });
        Assert.NotEmpty(Computers.Error(collision.Content));
        Assert.Equal("Hello from JARVIS secret-token-42", File.ReadAllText(path));
    }

    [Fact]
    public async Task Appending_is_routine_but_replacing_an_existing_file_needs_approval_unless_jarvis_just_created_it()
    {
        using var rig = new ComputerRig();
        var theirs = rig.Make(Path.Combine(rig.Desktop, "theirs.txt"), "original");
        var ours = Path.Combine(rig.Desktop, "ours.txt");
        await rig.Call("fs_write_text", new { path = "Desktop\\ours.txt", text = "v1" });

        var append = await rig.Call("fs_write_text", new { path = "Desktop\\theirs.txt", text = " more", mode = "append" });
        Assert.Equal(0, append.Asked);
        Assert.Equal("original more", File.ReadAllText(theirs));

        var replaceTheirs = await rig.Call("fs_write_text", new { path = "Desktop\\theirs.txt", text = "new", mode = "replace" }, approve: false);
        Assert.Equal(1, replaceTheirs.Asked);
        Assert.Equal("original more", File.ReadAllText(theirs));

        var replaceOurs = await rig.Call("fs_write_text", new { path = "Desktop\\ours.txt", text = "v2", mode = "replace" });
        Assert.Equal(0, replaceOurs.Asked);
        Assert.Equal("v2", File.ReadAllText(ours));
    }

    [Fact]
    public async Task Programs_and_scripts_are_never_authored()
    {
        using var rig = new ComputerRig();
        var (content, asked) = await rig.Call("fs_write_text", new { path = "Desktop\\run.bat", text = "echo hi" });
        Assert.Equal(0, asked);
        Assert.NotEmpty(Computers.Error(content));
        Assert.False(File.Exists(Path.Combine(rig.Desktop, "run.bat")));
    }

    [Fact]
    public async Task Copy_adds_a_new_item_keeps_the_original_and_preserves_the_time()
    {
        using var rig = new ComputerRig();
        var source = rig.Make(Path.Combine(rig.Desktop, "note.txt"), "content");
        var stamp = new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(source, stamp);

        var (content, asked) = await rig.Call("fs_copy", new { source = "Desktop\\note.txt", destination = "Desktop\\copy.txt" });
        Assert.Equal(0, asked);
        Assert.True(Computers.Succeeded(content));
        Assert.Equal("content", File.ReadAllText(source));
        Assert.Equal("content", File.ReadAllText(Path.Combine(rig.Desktop, "copy.txt")));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(Path.Combine(rig.Desktop, "copy.txt")));
    }

    [Fact]
    public async Task Copying_a_folder_is_recursive_and_a_collision_asks_instead_of_replacing()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "proj", "a.txt"), "A");
        rig.Make(Path.Combine(rig.Desktop, "proj", "sub", "b.txt"), "B");

        var first = await rig.Call("fs_copy", new { source = "Desktop\\proj", destination = "Documents" });
        Assert.True(Computers.Succeeded(first.Content));
        Assert.Equal("B", File.ReadAllText(Path.Combine(rig.Documents, "proj", "sub", "b.txt")));

        File.WriteAllText(Path.Combine(rig.Documents, "proj", "a.txt"), "CHANGED");
        var second = await rig.Call("fs_copy", new { source = "Desktop\\proj", destination = "Documents" });
        Assert.Contains("موجود", Computers.Error(second.Content));
        Assert.Contains("conflict", Computers.Error(second.Content));
        Assert.Equal("CHANGED", File.ReadAllText(Path.Combine(rig.Documents, "proj", "a.txt")));
    }

    [Fact]
    public async Task Keep_both_names_the_copy_deterministically_and_replace_needs_approval()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"), "new");
        rig.Make(Path.Combine(rig.Documents, "a.txt"), "old");

        var keep = await rig.Call("fs_copy", new { source = "Desktop\\a.txt", destination = "Documents", conflict = "keep_both" });
        Assert.Equal(0, keep.Asked);
        Assert.Equal("old", File.ReadAllText(Path.Combine(rig.Documents, "a.txt")));
        Assert.Equal("new", File.ReadAllText(Path.Combine(rig.Documents, "a (2).txt")));

        var replaceDenied = await rig.Call("fs_copy", new { source = "Desktop\\a.txt", destination = "Documents", conflict = "replace" }, approve: false);
        Assert.Equal(1, replaceDenied.Asked);
        Assert.Equal("old", File.ReadAllText(Path.Combine(rig.Documents, "a.txt")));

        var replaceApproved = await rig.Call("fs_copy", new { source = "Desktop\\a.txt", destination = "Documents", conflict = "replace" });
        Assert.Equal(1, replaceApproved.Asked);
        Assert.Equal("new", File.ReadAllText(Path.Combine(rig.Documents, "a.txt")));
    }

    [Fact]
    public async Task A_copy_without_enough_space_is_refused_and_creates_nothing()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "big.bin"), new string('x', 1000));
        rig.Volumes.Free = 1000;

        var (content, _) = await rig.Call("fs_copy", new { source = "Desktop\\big.bin", destination = "Documents" });
        Assert.Contains("المساحة", Computers.Error(content));
        Assert.False(File.Exists(Path.Combine(rig.Documents, "big.bin")));
    }

    [Fact]
    public async Task A_cancelled_copy_removes_what_it_created_and_leaves_the_source()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "proj", "a.txt"), "A");
        rig.Make(Path.Combine(rig.Desktop, "proj", "b.txt"), "B");
        var action = rig.Action("fs_copy", new { source = "Desktop\\proj", destination = "Documents" });

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        var outcome = rig.Computer.Operations.Execute(action, new ComputerExecutionContext(null, _ => null, null), cancel.Token);

        Assert.Equal(ComputerStatus.Cancelled, outcome.Status);
        Assert.False(Directory.Exists(Path.Combine(rig.Documents, "proj")));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "proj", "a.txt")));
    }

    [Fact]
    public async Task A_folder_cannot_be_copied_or_moved_into_itself()
    {
        using var rig = new ComputerRig();
        Directory.CreateDirectory(Path.Combine(rig.Desktop, "proj", "inner"));
        var (content, _) = await rig.Call("fs_move", new { source = "Desktop\\proj", destination = "Desktop\\proj\\inner" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.True(Directory.Exists(Path.Combine(rig.Desktop, "proj", "inner")));
    }

    [Fact]
    public async Task Moving_within_a_volume_is_routine_and_never_replaces()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "a.txt"), "A");
        rig.Make(Path.Combine(rig.Downloads, "b.txt"), "B");
        rig.Make(Path.Combine(rig.Documents, "b.txt"), "OLD");

        var moved = await rig.Call("fs_move", new { source = "Downloads\\a.txt", destination = "Documents" });
        Assert.Equal(0, moved.Asked);
        Assert.False(File.Exists(Path.Combine(rig.Downloads, "a.txt")));
        Assert.Equal("A", File.ReadAllText(Path.Combine(rig.Documents, "a.txt")));

        var collision = await rig.Call("fs_move", new { source = "Downloads\\b.txt", destination = "Documents" });
        Assert.NotEmpty(Computers.Error(collision.Content));
        Assert.Equal("OLD", File.ReadAllText(Path.Combine(rig.Documents, "b.txt")));
        Assert.True(File.Exists(Path.Combine(rig.Downloads, "b.txt")));
    }

    [Fact]
    public async Task A_missing_destination_folder_is_reported_not_created()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "a.txt"));
        var (content, _) = await rig.Call("fs_move", new { source = "Downloads\\a.txt", destination = "Desktop\\NoSuch\\a.txt" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.False(Directory.Exists(Path.Combine(rig.Desktop, "NoSuch")));
    }

    [Fact]
    public async Task A_cross_volume_move_copies_verifies_and_only_then_removes_the_source()
    {
        using var rig = new ComputerRig();
        rig.Volumes.Volume = p => PathPolicy.IsUnder(p, rig.Documents) ? "D:\\" : "C:\\";
        rig.Make(Path.Combine(rig.Desktop, "big", "1.bin"), new string('x', 4000));
        rig.Make(Path.Combine(rig.Desktop, "big", "sub", "2.bin"), new string('y', 100));

        var (content, _) = await rig.Call("fs_move", new { source = "Desktop\\big", destination = "Documents" });
        Assert.True(Computers.Succeeded(content));
        Assert.False(Directory.Exists(Path.Combine(rig.Desktop, "big")));
        Assert.Equal(4000, new FileInfo(Path.Combine(rig.Documents, "big", "1.bin")).Length);
        Assert.Equal(100, new FileInfo(Path.Combine(rig.Documents, "big", "sub", "2.bin")).Length);
    }

    [Fact]
    public async Task A_cross_volume_move_that_cannot_copy_leaves_the_source_untouched()
    {
        using var rig = new ComputerRig();
        rig.Volumes.Volume = p => PathPolicy.IsUnder(p, rig.Documents) ? "D:\\" : "C:\\";
        rig.Volumes.Free = 100;
        rig.Make(Path.Combine(rig.Desktop, "a.bin"), new string('x', 1000));

        var (content, _) = await rig.Call("fs_move", new { source = "Desktop\\a.bin", destination = "Documents" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "a.bin")));
        Assert.False(File.Exists(Path.Combine(rig.Documents, "a.bin")));
    }

    [Fact]
    public async Task A_cross_volume_move_whose_source_cannot_be_removed_reports_a_known_partial_result()
    {
        using var rig = new ComputerRig();
        rig.Volumes.Volume = p => PathPolicy.IsUnder(p, rig.Documents) ? "D:\\" : "C:\\";
        var source = rig.Make(Path.Combine(rig.Desktop, "locked.bin"), "data");

        using var holder = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read);
        var (content, _) = await rig.Call("fs_move", new { source = "Desktop\\locked.bin", destination = "Documents" });

        Assert.Contains("partial", Computers.Error(content));
        Assert.True(File.Exists(Path.Combine(rig.Documents, "locked.bin")));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task Renaming_keeps_the_extension_unless_a_new_one_is_given()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "photo.png"));
        rig.Make(Path.Combine(rig.Desktop, "note.txt"));
        Directory.CreateDirectory(Path.Combine(rig.Desktop, "old name"));

        Assert.True(Computers.Succeeded((await rig.Call("fs_rename", new { path = "Desktop\\photo.png", new_name = "test" })).Content));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "test.png")));

        Assert.True(Computers.Succeeded((await rig.Call("fs_rename", new { path = "Desktop\\note.txt", new_name = "final.pdf" })).Content));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "final.pdf")));
        Assert.False(File.Exists(Path.Combine(rig.Desktop, "final.pdf.txt")));

        Assert.True(Computers.Succeeded((await rig.Call("fs_rename", new { path = "Desktop\\old name", new_name = "new name" })).Content));
        Assert.True(Directory.Exists(Path.Combine(rig.Desktop, "new name")));
    }

    [Fact]
    public async Task Renaming_onto_an_existing_name_or_with_a_bad_name_changes_nothing()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"), "A");
        rig.Make(Path.Combine(rig.Desktop, "b.txt"), "B");

        Assert.NotEmpty(Computers.Error((await rig.Call("fs_rename", new { path = "Desktop\\a.txt", new_name = "b.txt" })).Content));
        Assert.NotEmpty(Computers.Error((await rig.Call("fs_rename", new { path = "Desktop\\a.txt", new_name = "..\\evil.txt" })).Content));
        Assert.NotEmpty(Computers.Error((await rig.Call("fs_rename", new { path = "Desktop\\a.txt", new_name = "CON" })).Content));
        Assert.Equal("A", File.ReadAllText(Path.Combine(rig.Desktop, "a.txt")));
        Assert.Equal("B", File.ReadAllText(Path.Combine(rig.Desktop, "b.txt")));
    }

    [Fact]
    public async Task A_case_only_rename_works()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "report.txt"));
        Directory.CreateDirectory(Path.Combine(rig.Desktop, "folder"));

        Assert.True(Computers.Succeeded((await rig.Call("fs_rename", new { path = "Desktop\\report.txt", new_name = "Report.txt" })).Content));
        Assert.True(Computers.Succeeded((await rig.Call("fs_rename", new { path = "Desktop\\folder", new_name = "Folder" })).Content));
        Assert.Contains("Report.txt", Directory.GetFiles(rig.Desktop).Select(Path.GetFileName));
        Assert.Contains("Folder", Directory.GetDirectories(rig.Desktop).Select(Path.GetFileName));
    }

    [Fact]
    public async Task Protected_places_and_other_users_cannot_be_changed_even_with_an_absolute_path()
    {
        using var rig = new ComputerRig();
        var system = rig.Make(Path.Combine(rig.Root, "Windows", "System32", "driver.sys"), "binary");
        var other = rig.Make(Path.Combine(rig.Root, "Users", "other", "Documents", "x.txt"), "theirs");

        foreach (var target in new[] { system, other })
        {
            var (content, asked) = await rig.Call("fs_delete", new { path = target });
            Assert.Equal(0, asked);
            Assert.NotEmpty(Computers.Error(content));
            Assert.True(File.Exists(target));
        }

        var move = await rig.Call("fs_move", new { source = system, destination = "Desktop" });
        Assert.NotEmpty(Computers.Error(move.Content));
        Assert.True(File.Exists(system));
        var write = await rig.Call("fs_write_text", new { path = Path.Combine(rig.Root, "Windows", "hosts"), text = "127.0.0.1 evil" });
        Assert.NotEmpty(Computers.Error(write.Content));
        Assert.False(File.Exists(Path.Combine(rig.Root, "Windows", "hosts")));
    }

    [Fact]
    public async Task The_owner_folders_themselves_cannot_be_deleted_or_renamed()
    {
        using var rig = new ComputerRig();
        Assert.NotEmpty(Computers.Error((await rig.Call("fs_delete", new { path = "Desktop" })).Content));
        Assert.NotEmpty(Computers.Error((await rig.Call("fs_rename", new { path = "Downloads", new_name = "Elsewhere" })).Content));
        Assert.True(Directory.Exists(rig.Desktop));
        Assert.True(Directory.Exists(rig.Downloads));
    }
}

public class ComputerDeleteTests
{
    [Fact]
    public async Task Delete_shows_the_exact_items_asks_the_owner_and_moves_them_to_the_bin()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "copy.txt"), new string('x', 2048));
        var gate = new ComputerGate(true);

        var (content, _) = await rig.CallWith("fs_delete", new { path = "Desktop\\copy.txt" }, gate);

        var shown = Assert.Single(gate.Requests).Description;
        Assert.Contains("\"copy.txt\"", shown);
        Assert.Contains(rig.Desktop, shown);
        Assert.Contains("2 KB", shown);
        Assert.Contains("Recycle Bin", shown);
        Assert.True(Computers.Succeeded(content));
        Assert.False(File.Exists(file));
        Assert.Equal(1, rig.Bin.Status().Items);
        Assert.Contains("\"capability\":\"ComputerControl\"", rig.Audit);
        Assert.Equal("SUCCEEDED", Computers.TaskStates(rig.H));
    }

    [Fact]
    public async Task A_denied_delete_has_no_effect_and_no_protected_execution()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "keep.txt"), "keep");

        var (content, asked) = await rig.Call("fs_delete", new { path = "Desktop\\keep.txt" }, approve: false);

        Assert.Equal(1, asked);
        Assert.Contains("denied", Computers.Error(content));
        Assert.True(File.Exists(file));
        Assert.Equal(0, rig.Bin.RecycleCalls);
        Assert.Empty(rig.H.AuditLines);
    }

    [Fact]
    public async Task Plain_delete_is_never_permanent_and_permanent_needs_the_explicit_word_and_its_own_approval()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"));
        rig.Make(Path.Combine(rig.Desktop, "b.txt"));

        await rig.Call("fs_delete", new { path = "Desktop\\a.txt" });
        Assert.Equal(1, rig.Bin.RecycleCalls);

        var gate = new ComputerGate(true);
        var (content, _) = await rig.CallWith("fs_delete", new { path = "Desktop\\b.txt", permanent = "yes" }, gate);
        Assert.StartsWith("PERMANENTLY delete", Assert.Single(gate.Requests).Description);
        Assert.True(Computers.Succeeded(content));
        Assert.False(File.Exists(Path.Combine(rig.Desktop, "b.txt")));
        Assert.Equal(1, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task A_permanent_delete_that_is_denied_removes_nothing()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "a.txt"));
        await rig.Call("fs_delete", new { path = "Desktop\\a.txt", permanent = "yes" }, approve: false);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public async Task Several_files_are_frozen_in_one_approval_with_count_and_size()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "a.pdf"), new string('x', 1024));
        rig.Make(Path.Combine(rig.Downloads, "b.pdf"), new string('x', 1024));
        rig.Make(Path.Combine(rig.Downloads, "c.pdf"), new string('x', 1024));
        var gate = new ComputerGate(true);

        var (content, _) = await rig.CallWith("fs_delete", new { path = "Downloads\\a.pdf;Downloads\\b.pdf;Downloads\\c.pdf" }, gate);

        var shown = Assert.Single(gate.Requests).Description;
        Assert.Contains("3 items", shown);
        Assert.Contains("3 KB", shown);
        Assert.True(Computers.Succeeded(content));
        Assert.Equal(3, rig.Bin.Status().Items);
    }

    [Fact]
    public async Task If_the_files_change_after_the_prompt_the_approval_is_invalidated_and_nothing_is_deleted()
    {
        using var rig = new ComputerRig();
        var a = rig.Make(Path.Combine(rig.Downloads, "a.pdf"), "A");
        var b = rig.Make(Path.Combine(rig.Downloads, "b.pdf"), "B");
        var gate = new ComputerGate(true, () => File.AppendAllText(b, " changed after the prompt"));

        var (content, _) = await rig.CallWith("fs_delete", new { path = "Downloads\\a.pdf;Downloads\\b.pdf" }, gate);

        Assert.NotEmpty(Computers.Error(content));
        Assert.True(File.Exists(a));
        Assert.True(File.Exists(b));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task A_new_file_added_to_a_folder_after_the_prompt_invalidates_the_approval()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "stuff", "a.txt"));
        var gate = new ComputerGate(true, () => File.WriteAllText(Path.Combine(rig.Downloads, "stuff", "surprise.txt"), "new"));

        var (content, _) = await rig.CallWith("fs_delete", new { path = "Downloads\\stuff" }, gate);

        Assert.NotEmpty(Computers.Error(content));
        Assert.True(File.Exists(Path.Combine(rig.Downloads, "stuff", "surprise.txt")));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task An_approval_that_survived_a_restart_is_not_executed_against_files_it_never_showed()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "keep.txt"), "keep");
        var gate = new ComputerGate(false);
        await rig.CallWith("fs_delete", new { path = "Desktop\\keep.txt" }, gate);
        var shown = Assert.Single(gate.Requests);

        using var second = rig.Restart();
        var restored = second.Registry.RestoreApproved(shown.ToolName, shown.CanonicalArguments, shown.Fingerprint);
        Assert.NotNull(restored);
        var result = await restored!.Tool.Execute(restored.Arguments, default);

        Assert.False(result.Success);
        Assert.True(File.Exists(file));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task An_item_the_bin_cannot_hold_is_refused_before_anything_is_deleted()
    {
        using var rig = new ComputerRig();
        rig.Bin.MaxItemBytes = 10;
        var small = rig.Make(Path.Combine(rig.Desktop, "small.txt"), "tiny");
        var huge = rig.Make(Path.Combine(rig.Desktop, "huge.bin"), new string('x', 500));

        var (content, _) = await rig.Call("fs_delete", new { path = "Desktop\\small.txt;Desktop\\huge.bin" });

        Assert.Contains("سلة", Computers.Error(content));
        Assert.True(File.Exists(small));
        Assert.True(File.Exists(huge));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }

    [Fact]
    public async Task The_bin_can_be_read_and_the_bin_can_only_be_emptied_with_the_owners_approval()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "x.txt"));
        await rig.Call("fs_delete", new { path = "Desktop\\x.txt" });

        var status = ComputerRig.Parse((await rig.Call("recycle_bin", new { })).Content);
        Assert.Equal(1, status.GetProperty("items").GetInt32());
        Assert.Equal("x.txt", status.GetProperty("recent")[0].GetProperty("name").GetString());

        var denied = new ComputerGate(false);
        await rig.CallWith("recycle_empty", new { }, denied);
        Assert.Equal("Empty the Recycle Bin? This permanently deletes its contents.", Assert.Single(denied.Requests).Description);
        Assert.False(rig.Bin.EmptyCalled);

        var approved = new ComputerGate(true);
        var (content, _) = await rig.CallWith("recycle_empty", new { }, approved);
        Assert.True(Computers.Succeeded(content));
        Assert.True(rig.Bin.EmptyCalled);
        Assert.Equal(0, rig.Bin.Status().Items);
    }

    [Fact]
    public async Task JARVIS_can_undo_its_own_delete_without_asking_but_not_someone_elses()
    {
        using var rig = new ComputerRig();
        var mine = rig.Make(Path.Combine(rig.Desktop, "mine.txt"), "mine");
        await rig.Call("fs_delete", new { path = "Desktop\\mine.txt" });
        Assert.False(File.Exists(mine));

        var undo = await rig.Call("recycle_restore", new { item = "mine.txt" });
        Assert.Equal(0, undo.Asked);
        Assert.True(Computers.Succeeded(undo.Content));
        Assert.Equal("mine", File.ReadAllText(mine));

        var theirsPath = Path.Combine(rig.Desktop, "theirs.txt");
        rig.Bin.AddForeign(theirsPath, "theirs");
        var denied = await rig.Call("recycle_restore", new { item = "theirs.txt" }, approve: false);
        Assert.Equal(1, denied.Asked);
        Assert.False(File.Exists(theirsPath));

        var approved = await rig.Call("recycle_restore", new { item = "theirs.txt" });
        Assert.Equal(1, approved.Asked);
        Assert.True(File.Exists(theirsPath));
    }

    [Fact]
    public async Task Restoring_onto_an_existing_file_is_refused()
    {
        using var rig = new ComputerRig();
        var path = rig.Make(Path.Combine(rig.Desktop, "a.txt"), "old");
        await rig.Call("fs_delete", new { path = "Desktop\\a.txt" });
        File.WriteAllText(path, "new version");

        var (content, _) = await rig.Call("recycle_restore", new { item = "a.txt" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.Equal("new version", File.ReadAllText(path));
        Assert.Equal(1, rig.Bin.Status().Items);
    }

    [Fact]
    public async Task An_unexpected_failure_mid_delete_is_an_unknown_outcome_and_is_never_replayed()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "a.txt"));
        rig.Bin.ThrowOnRecycle = true;

        var (content, _) = await rig.Call("fs_delete", new { path = "Desktop\\a.txt" });

        Assert.Contains("UNKNOWN", Computers.Error(content));
        Assert.Equal(1, rig.Bin.RecycleCalls);
        Assert.True(File.Exists(file));
        Assert.DoesNotContain("SUCCEEDED", Computers.TaskStates(rig.H));
    }
}

public class ComputerArchiveTests
{
    private static void MakeZip(string path, params (string Name, string Content)[] entries)
    {
        using var stream = new FileStream(path, FileMode.Create);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            var entry = archive.CreateEntry(name);
            using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            writer.Write(content);
        }
    }

    [Fact]
    public async Task A_folder_is_compressed_listed_and_extracted_without_asking()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "JARVIS TEST", "note.txt"), "Hello from JARVIS");
        rig.Make(Path.Combine(rig.Desktop, "JARVIS TEST", "sub", "copy.txt"), "Hello again");

        var zipped = await rig.Call("archive_create", new { source = "Desktop\\JARVIS TEST" });
        Assert.Equal(0, zipped.Asked);
        Assert.True(Computers.Succeeded(zipped.Content));
        var zip = Path.Combine(rig.Desktop, "JARVIS TEST.zip");
        Assert.True(File.Exists(zip));

        var listing = ComputerRig.Parse((await rig.Call("archive_list", new { path = "Desktop\\JARVIS TEST.zip" })).Content);
        Assert.Contains("JARVIS TEST/note.txt", Computers.Names(listing.GetProperty("items")));

        var extracted = await rig.Call("archive_extract", new { archive = "Desktop\\JARVIS TEST.zip", destination = "Documents\\unpacked" });
        Assert.Equal(0, extracted.Asked);
        Assert.Equal("Hello from JARVIS", File.ReadAllText(Path.Combine(rig.Documents, "unpacked", "JARVIS TEST", "note.txt")));
        Assert.Equal("Hello again", File.ReadAllText(Path.Combine(rig.Documents, "unpacked", "JARVIS TEST", "sub", "copy.txt")));
    }

    [Fact]
    public async Task An_existing_archive_name_is_never_overwritten()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"), "A");
        var zip = rig.Make(Path.Combine(rig.Desktop, "a.zip"), "not really a zip");

        var (content, _) = await rig.Call("archive_create", new { source = "Desktop\\a.txt", destination = "Desktop\\a.zip" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.Equal("not really a zip", File.ReadAllText(zip));
    }

    [Fact]
    public async Task A_zip_slip_entry_is_refused_and_nothing_is_written_anywhere()
    {
        using var rig = new ComputerRig();
        MakeZip(Path.Combine(rig.Downloads, "evil.zip"), ("fine.txt", "ok"), ("../evil.txt", "owned"));
        var before = Directory.GetFiles(rig.Profile, "*", SearchOption.AllDirectories).Length;

        var (content, _) = await rig.Call("archive_extract", new { archive = "Downloads\\evil.zip", destination = "Documents\\out" });

        Assert.NotEmpty(Computers.Error(content));
        Assert.False(File.Exists(Path.Combine(rig.Documents, "evil.txt")));
        Assert.False(File.Exists(Path.Combine(rig.Documents, "out", "fine.txt")));
        Assert.Equal(before, Directory.GetFiles(rig.Profile, "*", SearchOption.AllDirectories).Length);
    }

    [Theory]
    [InlineData("C:\\evil.txt")]
    [InlineData("/etc/evil.txt")]
    [InlineData("a/../../evil.txt")]
    [InlineData("sub\\..\\..\\evil.txt")]
    public async Task Absolute_and_escaping_entry_names_are_refused(string entryName)
    {
        using var rig = new ComputerRig();
        MakeZip(Path.Combine(rig.Downloads, "evil.zip"), (entryName, "owned"));
        var (content, _) = await rig.Call("archive_extract", new { archive = "Downloads\\evil.zip", destination = "Documents\\out" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.False(Directory.Exists(Path.Combine(rig.Documents, "out")) && Directory.GetFiles(Path.Combine(rig.Documents, "out"), "*", SearchOption.AllDirectories).Length > 0);
    }

    [Fact]
    public async Task Extracting_here_onto_existing_files_conflicts_and_replacing_needs_approval()
    {
        using var rig = new ComputerRig();
        MakeZip(Path.Combine(rig.Downloads, "pack.zip"), ("a.txt", "from zip"), ("b.txt", "from zip"));
        var existing = rig.Make(Path.Combine(rig.Downloads, "a.txt"), "mine");

        var conflict = await rig.Call("archive_extract", new { archive = "Downloads\\pack.zip", destination = "Downloads" });
        Assert.Contains("بنفس الاسم", Computers.Error(conflict.Content));
        Assert.Equal("mine", File.ReadAllText(existing));
        Assert.False(File.Exists(Path.Combine(rig.Downloads, "b.txt")));

        var denied = await rig.Call("archive_extract", new { archive = "Downloads\\pack.zip", destination = "Downloads", overwrite = "yes" }, approve: false);
        Assert.Equal(1, denied.Asked);
        Assert.Equal("mine", File.ReadAllText(existing));

        var approved = await rig.Call("archive_extract", new { archive = "Downloads\\pack.zip", destination = "Downloads", overwrite = "yes" });
        Assert.Equal(1, approved.Asked);
        Assert.Equal("from zip", File.ReadAllText(existing));
    }

    [Fact]
    public async Task A_malformed_archive_is_reported_and_changes_nothing()
    {
        using var rig = new ComputerRig();
        File.WriteAllBytes(Path.Combine(rig.Downloads, "broken.zip"), [1, 2, 3, 4, 5, 6, 7, 8]);

        var listing = await rig.Call("archive_list", new { path = "Downloads\\broken.zip" });
        Assert.NotEmpty(Computers.Error(listing.Content));
        var extract = await rig.Call("archive_extract", new { archive = "Downloads\\broken.zip", destination = "Documents\\out" });
        Assert.NotEmpty(Computers.Error(extract.Content));
        Assert.Empty(Directory.GetFileSystemEntries(rig.Documents));
    }

    [Fact]
    public async Task Only_zip_is_supported_for_extraction()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Downloads, "stuff.rar"), "Rar!");
        var (content, _) = await rig.Call("archive_extract", new { archive = "Downloads\\stuff.rar" });
        Assert.Contains("ZIP", Computers.Error(content));
    }

    [Fact]
    public async Task An_archive_never_includes_secret_files_or_links()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "pack", "ok.txt"), "ok");
        rig.Make(Path.Combine(rig.Desktop, "pack", "id_rsa"), "PRIVATE KEY");
        await rig.Call("archive_create", new { source = "Desktop\\pack" });

        var listing = ComputerRig.Parse((await rig.Call("archive_list", new { path = "Desktop\\pack.zip" })).Content);
        var names = Computers.Names(listing.GetProperty("items"));
        Assert.Contains("pack/ok.txt", names);
        Assert.DoesNotContain("pack/id_rsa", names);
    }

    [Fact]
    public async Task An_archive_cannot_be_placed_inside_the_folder_it_compresses()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "pack", "a.txt"));
        var (content, _) = await rig.Call("archive_create", new { source = "Desktop\\pack", destination = "Desktop\\pack\\pack.zip" });
        Assert.NotEmpty(Computers.Error(content));
        Assert.False(File.Exists(Path.Combine(rig.Desktop, "pack", "pack.zip")));
    }
}

public class ComputerDesktopTests
{
    [Fact]
    public async Task Opening_a_folder_a_file_and_revealing_use_the_shell_not_a_command()
    {
        using var rig = new ComputerRig();
        var photo = rig.Make(Path.Combine(rig.Pictures, "photo.png"));

        var folder = await rig.Call("fs_open", new { path = "Downloads", how = "open" });
        var open = await rig.Call("fs_open", new { path = "Pictures\\photo.png" });
        var reveal = await rig.Call("fs_open", new { path = "Pictures\\photo.png", how = "reveal" });

        Assert.All(new[] { folder, open, reveal }, r => Assert.Equal(0, r.Asked));
        Assert.Equal([$"folder:{rig.Downloads}", $"open:{photo}", $"reveal:{photo}"], rig.Shell.Calls);
    }

    [Fact]
    public async Task A_program_or_script_is_never_opened_but_its_place_can_be_shown()
    {
        using var rig = new ComputerRig();
        foreach (var name in new[] { "setup.exe", "run.bat", "x.ps1", "pack.msi", "go.cmd", "evil.vbs" })
        {
            var file = rig.Make(Path.Combine(rig.Downloads, name));
            var (content, _) = await rig.Call("fs_open", new { path = file });
            Assert.Contains("أشغله", Computers.Error(content));
        }

        Assert.Empty(rig.Shell.Calls);
        var reveal = await rig.Call("fs_open", new { path = "Downloads\\setup.exe", how = "reveal" });
        Assert.True(Computers.Succeeded(reveal.Content));
        Assert.Single(rig.Shell.Calls);
    }

    [Fact]
    public async Task A_file_is_handed_to_a_catalog_application_with_arguments_built_by_code()
    {
        using var rig = new ComputerRig();
        var photo = rig.Make(Path.Combine(rig.Pictures, "photo.png"));
        var (content, _) = await rig.Call("fs_open", new { path = "Pictures\\photo.png", app = "Notepad" });

        Assert.True(Computers.Succeeded(content));
        var call = Assert.Single(rig.Shell.Calls);
        Assert.StartsWith("with:shell:AppsFolder\\test.Notepad:", call);
        Assert.EndsWith(photo, call);

        var unknown = await rig.Call("fs_open", new { path = "Pictures\\photo.png", app = "NoSuchApp" });
        Assert.NotEmpty(Computers.Error(unknown.Content));
        var shell = await rig.Call("fs_open", new { path = "Pictures\\photo.png", app = "Windows PowerShell" });
        Assert.NotEmpty(Computers.Error(shell.Content));
        Assert.Single(rig.Shell.Calls);
    }

    [Fact]
    public async Task A_screenshot_is_taken_only_when_asked_and_stays_local_without_a_channel()
    {
        using var rig = new ComputerRig();
        Assert.Empty(rig.Capture.Calls);

        var (content, asked) = await rig.Call("take_screenshot", new { });
        Assert.Equal(0, asked);
        Assert.True(Computers.Succeeded(content));
        Assert.Equal(["screen"], rig.Capture.Calls);
        var saved = Assert.Single(Directory.GetFiles(rig.Environment.ScreenshotDirectory, "capture-*.png"));
        Assert.True(File.Exists(saved));
        Assert.Contains("1920", content);
    }

    [Fact]
    public async Task A_screenshot_over_telegram_is_delivered_and_the_temporary_copy_removed()
    {
        using var rig = new ComputerRig(deliver: true);
        var (content, _) = await rig.Call("take_screenshot", new { });

        Assert.True(Computers.Succeeded(content));
        Assert.Single(rig.Delivery.Photos);
        Assert.Empty(Directory.GetFiles(rig.Environment.TempDirectory, "capture-*.png"));
        Assert.False(Directory.Exists(rig.Environment.ScreenshotDirectory) && Directory.GetFiles(rig.Environment.ScreenshotDirectory).Length > 0);
    }

    [Fact]
    public async Task A_window_screenshot_resolves_the_window_and_audit_has_metadata_only()
    {
        var windows = new DesktopRig();
        windows.Add("Spotify Premium", "Spotify");
        using var rig = new ComputerRig(windows: windows);

        var (content, _) = await rig.Call("take_screenshot", new { target = "Spotify" });
        Assert.True(Computers.Succeeded(content));
        Assert.StartsWith("window:", Assert.Single(rig.Capture.Calls));
        Assert.Contains("screenshot", rig.Audit);
        Assert.DoesNotContain("PNG", rig.Audit);

        var missing = await rig.Call("take_screenshot", new { target = "NoSuchWindowApp" });
        Assert.NotEmpty(Computers.Error(missing.Content));
        Assert.Single(rig.Capture.Calls);
    }

    [Fact]
    public async Task A_screen_that_cannot_be_captured_is_reported_without_bypass()
    {
        using var rig = new ComputerRig();
        rig.Capture.Fail = true;
        var (content, _) = await rig.Call("take_screenshot", new { });
        Assert.NotEmpty(Computers.Error(content));
        Assert.Empty(Directory.Exists(rig.Environment.ScreenshotDirectory) ? Directory.GetFiles(rig.Environment.ScreenshotDirectory) : []);
    }

    [Fact]
    public async Task Sending_a_file_needs_the_explicit_tool_and_goes_only_to_the_owner_channel()
    {
        using var rig = new ComputerRig(deliver: true);
        rig.Make(Path.Combine(rig.Documents, "cv.pdf"), "PDF-BYTES");

        var (content, asked) = await rig.Call("send_file", new { path = "Documents\\cv.pdf" });
        Assert.Equal(0, asked);
        Assert.True(Computers.Succeeded(content));
        var sent = Assert.Single(rig.Delivery.Files);
        Assert.Equal("cv.pdf", sent.Name);
        Assert.Equal("PDF-BYTES", Encoding.UTF8.GetString(sent.Content));
        Assert.DoesNotContain("PDF-BYTES", rig.Audit);
    }

    [Fact]
    public async Task Secrets_folders_oversize_and_missing_channels_are_never_sent()
    {
        using var rig = new ComputerRig(deliver: true);
        rig.Make(Path.Combine(rig.Documents, "my passwords.txt"), "hunter2");
        rig.Make(Path.Combine(rig.Profile, ".ssh", "id_rsa"), "KEY");
        rig.Make(Path.Combine(rig.Documents, "big.bin"), new string('x', 200));
        Directory.CreateDirectory(Path.Combine(rig.Documents, "folder"));
        rig.Delivery.MaxFileBytes = 100;

        foreach (var path in new[] { "Documents\\my passwords.txt", Path.Combine(rig.Profile, ".ssh", "id_rsa"), "Documents\\big.bin", "Documents\\folder" })
        {
            var (content, _) = await rig.Call("send_file", new { path });
            Assert.NotEmpty(Computers.Error(content));
        }

        Assert.Empty(rig.Delivery.Files);

        using var local = new ComputerRig();
        local.Make(Path.Combine(local.Documents, "a.txt"));
        Assert.Contains("لا تستقبل", Computers.Error((await local.Call("send_file", new { path = "Documents\\a.txt" })).Content));
    }

    [Fact]
    public async Task A_transfer_that_fails_midway_is_an_unknown_outcome_never_a_plain_failure()
    {
        using var rig = new ComputerRig(deliver: true);
        rig.Make(Path.Combine(rig.Documents, "a.txt"));
        rig.Delivery.Throw = true;

        var (content, _) = await rig.Call("send_file", new { path = "Documents\\a.txt" });
        Assert.Contains("UNKNOWN", Computers.Error(content));
    }

    [Fact]
    public async Task A_second_command_works_while_a_conflicting_one_waits_and_system_controls_stay_available()
    {
        var system = new FakeSystem();
        using var rig = new ComputerRig(system: system);
        var file = rig.Make(Path.Combine(rig.Desktop, "busy.txt"), "x");

        using var held = await rig.Computer.Locks.AcquireAsync(["fs:" + PathPolicy.Key(file)], default);
        var rename = rig.Call("fs_rename", new { path = file, new_name = "renamed.txt" });
        await Task.Delay(300);
        Assert.False(rename.IsCompleted);

        var unrelated = await rig.Call("fs_create_folder", new { path = "Desktop\\Other" });
        Assert.True(Computers.Succeeded(unrelated.Content));
        var volume = await rig.Call("set_volume", new { percent = 33 });
        Assert.True(Computers.Succeeded(volume.Content));
        Assert.Equal(33, system.Audio!.Percent);
        Assert.False(rename.IsCompleted);

        held.Dispose();
        var (content, _) = await rename.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(Computers.Succeeded(content));
        Assert.True(File.Exists(Path.Combine(rig.Desktop, "renamed.txt")));
    }

    [Fact]
    public async Task A_pending_delete_approval_does_not_block_unrelated_commands()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "pending.txt"));
        var gate = new SystemGate();
        var brain = new BrainService(new ScriptLlm(Flow.Call("fs_delete", ComputerRig.Json(new { path = "Desktop\\pending.txt" })), Flow.Say("done")), rig.H.Registry, gate);
        var delete = brain.RespondAsync("delete it");
        await gate.AskedAsync();

        var other = await rig.Call("fs_create_folder", new { path = "Desktop\\While waiting" });
        Assert.True(Computers.Succeeded(other.Content));
        Assert.True(File.Exists(file));

        gate.Decide(true);
        await delete;
        Assert.False(File.Exists(file));
    }
}

public class ComputerTelegramTests
{
    [Fact]
    public async Task A_file_the_owner_sends_lands_in_the_inbox_under_a_safe_name_and_is_not_run()
    {
        using var rig = new ComputerRig();
        using var telegram = new TelegramRig(new CountingLlm(TelegramRig.Say("ok")), rig.H);
        var transport = new Jarvis.Infrastructure.Telegram.TelegramTransport(
            telegram.Api, TelegramRig.Owner, telegram.Brain, new Jarvis.Infrastructure.Telegram.TelegramApprovalGate(telegram.Api, telegram.Store, TelegramRig.Owner, telegram.Time),
            telegram.Store, rig.H.Registry, telegram.Time, TextWriter.Null, null, rig.Computer);
        telegram.Api.Downloadable["file-1"] = Encoding.UTF8.GetBytes("MZ-not-really");

        await transport.HandleAsync(
            new Jarvis.Infrastructure.Telegram.TelegramUpdate(
                1,
                new Jarvis.Infrastructure.Telegram.TelegramMessage(TelegramRig.Owner, TelegramRig.Owner, true, null)
                {
                    File = new Jarvis.Infrastructure.Telegram.TelegramFile("file-1", "..\\..\\evil.exe", 13),
                },
                null),
            default);

        var saved = Assert.Single(Directory.GetFiles(rig.Environment.InboxDirectory));
        Assert.Equal("evil.exe", Path.GetFileName(saved));
        Assert.Equal(rig.Environment.InboxDirectory, Path.GetDirectoryName(saved));
        Assert.Empty(rig.Shell.Calls);
        Assert.Contains("ما فتحته", telegram.Api.Messages.Last().Text);
    }

    [Fact]
    public async Task A_file_from_anyone_else_or_over_the_limit_is_not_stored()
    {
        using var rig = new ComputerRig();
        using var telegram = new TelegramRig(new CountingLlm(TelegramRig.Say("ok")), rig.H);
        var transport = new Jarvis.Infrastructure.Telegram.TelegramTransport(
            telegram.Api, TelegramRig.Owner, telegram.Brain, new Jarvis.Infrastructure.Telegram.TelegramApprovalGate(telegram.Api, telegram.Store, TelegramRig.Owner, telegram.Time),
            telegram.Store, rig.H.Registry, telegram.Time, TextWriter.Null, null, rig.Computer);

        await transport.HandleAsync(
            new Jarvis.Infrastructure.Telegram.TelegramUpdate(
                1,
                new Jarvis.Infrastructure.Telegram.TelegramMessage(999, 999, true, null)
                {
                    File = new Jarvis.Infrastructure.Telegram.TelegramFile("file-1", "a.txt", 5),
                },
                null),
            default);
        Assert.False(Directory.Exists(rig.Environment.InboxDirectory) && Directory.GetFiles(rig.Environment.InboxDirectory).Length > 0);
        Assert.Empty(telegram.Api.Messages);

        await transport.HandleAsync(
            new Jarvis.Infrastructure.Telegram.TelegramUpdate(
                2,
                new Jarvis.Infrastructure.Telegram.TelegramMessage(TelegramRig.Owner, TelegramRig.Owner, true, null)
                {
                    File = new Jarvis.Infrastructure.Telegram.TelegramFile("file-2", "huge.bin", 30L * 1024 * 1024),
                },
                null),
            default);
        Assert.False(Directory.Exists(rig.Environment.InboxDirectory) && Directory.GetFiles(rig.Environment.InboxDirectory).Length > 0);
        Assert.Contains("كبير", telegram.Api.Messages.Last().Text);
    }

    [Fact]
    public void Inbox_names_are_safe()
    {
        Assert.Equal("evil.exe", Jarvis.Infrastructure.Telegram.InboxNames.Safe("..\\..\\evil.exe"));
        Assert.Equal("b.txt", Jarvis.Infrastructure.Telegram.InboxNames.Safe("a:b.txt"));
        Assert.Equal("_CON.txt", Jarvis.Infrastructure.Telegram.InboxNames.Safe("CON.txt"));
        Assert.Equal("file", Jarvis.Infrastructure.Telegram.InboxNames.Safe("   "));
        Assert.True(Jarvis.Infrastructure.Telegram.InboxNames.Safe(new string('a', 300) + ".pdf").Length <= 100);
    }

    [Fact]
    public async Task The_real_telegram_delivery_only_sends_to_the_owner_and_files_are_not_attached_automatically()
    {
        using var rig = new ComputerRig();
        using var telegram = new TelegramRig(new CountingLlm(TelegramRig.Say("ok")), rig.H);
        rig.Computer.Delivery = new Jarvis.Infrastructure.Telegram.TelegramOwnerDelivery(telegram.Api, TelegramRig.Owner);
        rig.Make(Path.Combine(rig.Documents, "cv.pdf"), "PDF");

        var search = await rig.Call("fs_search", new { name = "cv" });
        Assert.True(search.Content.Length > 0);
        Assert.Empty(telegram.Api.Documents);

        var sent = await rig.Call("send_file", new { path = "Documents\\cv.pdf" });
        Assert.True(Computers.Succeeded(sent.Content));
        Assert.Equal("cv.pdf", Path.GetFileName(Assert.Single(telegram.Api.Documents).Path));
    }

    [Fact]
    public async Task A_delete_approval_over_telegram_names_the_item_and_denial_keeps_it()
    {
        using var rig = new ComputerRig();
        var file = rig.Make(Path.Combine(rig.Desktop, "copy.txt"));
        using var telegram = new TelegramRig(new CountingLlm(TelegramRig.Call("fs_delete", ComputerRig.Json(new { path = "Desktop\\copy.txt" })), TelegramRig.Say("تم")), rig.H);

        var turn = telegram.Transport.HandleAsync(TelegramRig.Text("احذف copy.txt"), default);
        var buttons = await telegram.Api.WaitForApprovalAsync(1);
        var prompt = telegram.Api.Messages.First(m => m.Buttons is not null).Text;
        Assert.Contains("copy.txt", prompt);
        Assert.Contains("Recycle Bin", prompt);

        var deny = buttons.First(b => b.Data.StartsWith(Jarvis.Infrastructure.Telegram.TelegramApprovalGate.DenyMarker, StringComparison.Ordinal));
        await telegram.Transport.HandleAsync(TelegramRig.Press(deny.Data), default);
        await turn;

        Assert.True(File.Exists(file));
        Assert.Equal(0, rig.Bin.RecycleCalls);
    }
}

public class ComputerBoundaryTests
{
    [Fact]
    public async Task The_model_cannot_invent_an_action_a_parameter_or_a_command()
    {
        using var rig = new ComputerRig();
        foreach (var (tool, json) in new (string, string)[]
        {
            ("fs_exec", "{\"path\":\"C:\\\\x.exe\"}"),
            ("fs_delete", "{\"path\":\"Desktop\\\\a\",\"force\":\"yes\"}"),
            ("fs_copy", "{\"source\":\"a\",\"destination\":\"b\",\"command\":\"del *\"}"),
            ("fs_open", "{\"path\":\"a\",\"args\":\"/c calc\"}"),
        })
        {
            Assert.IsType<ToolValidation.Invalid>(rig.H.Registry.Validate(new ToolCall("1", tool, json)));
        }

        await Task.CompletedTask;
    }

    [Fact]
    public async Task Everything_that_changes_files_goes_through_the_audit_trail_as_one_capability()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"));
        await rig.Call("fs_create_folder", new { path = "Desktop\\New" });
        await rig.Call("fs_copy", new { source = "Desktop\\a.txt", destination = "Desktop\\New" });
        await rig.Call("fs_rename", new { path = "Desktop\\a.txt", new_name = "b" });
        await rig.Call("fs_delete", new { path = "Desktop\\b.txt" });

        var capabilities = Flow.Capabilities(rig.H).Split(',');
        Assert.Equal(4, capabilities.Length);
        Assert.All(capabilities, c => Assert.Equal("ComputerControl", c));
        Assert.Equal(4, rig.H.Scalars("SELECT state FROM executions").Count);
    }

    [Fact]
    public async Task Reading_never_changes_anything_and_needs_no_protected_execution()
    {
        using var rig = new ComputerRig();
        rig.Make(Path.Combine(rig.Desktop, "a.txt"), "x");
        await rig.Call("fs_list", new { path = "Desktop" });
        await rig.Call("fs_info", new { path = "Desktop\\a.txt" });
        await rig.Call("fs_search", new { name = "a" });
        await rig.Call("fs_read_text", new { path = "Desktop\\a.txt" });
        await rig.Call("storage_report", new { view = "files", root = "Desktop" });
        Assert.Empty(rig.H.AuditLines);
        Assert.Equal("x", File.ReadAllText(Path.Combine(rig.Desktop, "a.txt")));
    }

    [Fact]
    public async Task Progress_is_readable_and_empty_when_nothing_runs()
    {
        using var rig = new ComputerRig();
        var json = ComputerRig.Parse((await rig.Call("file_operations", new { })).Content);
        Assert.Equal(0, json.GetProperty("running").GetInt32());

        var progress = rig.Computer.Progress.Start("نسخ", 13L * 1024 * 1024 * 1024, 4, default);
        progress.AddBytes((long)(8.1 * 1024 * 1024 * 1024));
        Assert.StartsWith("نسخ 62%", progress.Text);
        Assert.Contains("8.1 GB من 13 GB", progress.Text);
        progress.Finish();
        Assert.Empty(rig.Computer.Progress.Active());
    }
}
