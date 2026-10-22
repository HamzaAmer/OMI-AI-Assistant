using System.Text;
using Omi.Infrastructure.Memory;
using Omi.Infrastructure.Runtime;
using Omi.Memory;

namespace Omi.Infrastructure.Tests;

/// <summary>The Settings page store and the encrypted backup. Temporary folders only; never the real profile.</summary>
public class OwnerSettingsAndBackupTests : IDisposable
{
    private const string Password = "correct horse battery";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "omi-backup-" + Guid.NewGuid().ToString("N")[..8]);

    public OwnerSettingsAndBackupTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private string Profile(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static void Remember(string profile, string key, string value) =>
        new SqliteMemoryStore(new SqliteDatabase(Path.Combine(profile, "omi.db")))
            .Upsert(MemoryCategory.Preferences, key, value, "test", MemoryImportance.Normal, DateTimeOffset.UtcNow, null);

    private static string? Recall(string profile, string key) =>
        new SqliteMemoryStore(new SqliteDatabase(Path.Combine(profile, "omi.db"))).ActiveRecords().SingleOrDefault(r => r.Key == key)?.Value;

    // ------------------------------------------------------------------ settings

    [Fact]
    public void Saved_settings_round_trip_only_known_names_are_kept_and_nothing_is_readable_on_disk()
    {
        var profile = Profile("settings");
        OwnerSettings.Save(profile, new Dictionary<string, string>
        {
            ["OMI_TELEGRAM_BOT_TOKEN"] = "123456789:secret-token-value",
            ["PATH"] = "C:\\evil",
            ["GROQ_API_KEY"] = " padded ",
        });

        var loaded = OwnerSettings.Load(profile);

        Assert.Equal("123456789:secret-token-value", loaded["OMI_TELEGRAM_BOT_TOKEN"]);
        Assert.False(loaded.ContainsKey("PATH"));
        Assert.False(loaded.ContainsKey("GROQ_API_KEY"));
        var raw = File.ReadAllBytes(Path.Combine(profile, OwnerSettings.FileName));
        Assert.DoesNotContain("secret-token-value", Encoding.UTF8.GetString(raw), StringComparison.Ordinal);
    }

    [Fact]
    public void A_damaged_settings_file_reads_as_empty_and_saved_values_win_over_the_environment()
    {
        var profile = Profile("apply");
        File.WriteAllText(Path.Combine(profile, OwnerSettings.FileName), "not encrypted");
        Assert.Empty(OwnerSettings.Load(profile));

        var before = Environment.GetEnvironmentVariable("CEREBRAS_API_KEY");
        Environment.SetEnvironmentVariable("CEREBRAS_API_KEY", "from-windows");
        try
        {
            OwnerSettings.Save(profile, new Dictionary<string, string> { ["CEREBRAS_API_KEY"] = "from-settings" });
            Assert.Equal(1, OwnerSettings.ApplyToEnvironment(profile));
            Assert.Equal("from-settings", Environment.GetEnvironmentVariable("CEREBRAS_API_KEY"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("CEREBRAS_API_KEY", before);
        }
    }

    // ------------------------------------------------------------------ backup

    [Fact]
    public void A_backup_carries_memory_keys_and_voice_settings_to_another_profile_and_stays_unreadable_without_the_password()
    {
        var source = Profile("old-pc");
        Remember(source, "favourite language", "Arabic and C#");
        File.WriteAllText(Path.Combine(source, "voice.json"), """{ "wakePhrase": "Omi" }""");
        OwnerSettings.Save(source, new Dictionary<string, string> { ["OMI_TELEGRAM_BOT_TOKEN"] = "123456789:token-for-the-new-pc" });
        var file = Path.Combine(_root, "omi" + OmiBackup.Extension);

        OmiBackup.Export(source, Password, file);

        var sealedText = Encoding.UTF8.GetString(File.ReadAllBytes(file));
        Assert.DoesNotContain("Arabic and C#", sealedText, StringComparison.Ordinal);
        Assert.DoesNotContain("token-for-the-new-pc", sealedText, StringComparison.Ordinal);

        var target = Profile("new-pc");
        OmiBackup.StageRestore(target, Password, file);
        Assert.True(OmiBackup.HasPendingRestore(target));

        var result = OmiBackup.ApplyPendingRestore(target);

        Assert.StartsWith("restore: applied", result);
        Assert.False(OmiBackup.HasPendingRestore(target));
        Assert.Equal("Arabic and C#", Recall(target, "favourite language"));
        Assert.Equal("123456789:token-for-the-new-pc", OwnerSettings.Load(target)["OMI_TELEGRAM_BOT_TOKEN"]);
        Assert.Contains("Omi", File.ReadAllText(Path.Combine(target, "voice.json")), StringComparison.Ordinal);
    }

    [Fact]
    public void A_wrong_password_or_a_foreign_file_stages_nothing()
    {
        var source = Profile("wrong");
        Remember(source, "k", "v");
        var file = Path.Combine(_root, "wrong" + OmiBackup.Extension);
        OmiBackup.Export(source, Password, file);
        var target = Profile("wrong-target");

        Assert.Throws<BackupException>(() => OmiBackup.StageRestore(target, "another password", file));
        File.WriteAllText(Path.Combine(_root, "foreign.omibackup"), "hello");
        Assert.Throws<BackupException>(() => OmiBackup.StageRestore(target, Password, Path.Combine(_root, "foreign.omibackup")));
        Assert.Throws<BackupException>(() => OmiBackup.Export(source, "short", file));
        Assert.False(OmiBackup.HasPendingRestore(target));
    }

    [Fact]
    public void A_restore_keeps_what_was_there_before_in_a_dated_folder()
    {
        var source = Profile("keep-src");
        Remember(source, "k", "from backup");
        var file = Path.Combine(_root, "keep" + OmiBackup.Extension);
        OmiBackup.Export(source, Password, file);

        var target = Profile("keep-target");
        Remember(target, "k", "already here");
        File.WriteAllText(Path.Combine(target, "voice.json"), "previous");
        OmiBackup.StageRestore(target, Password, file);

        OmiBackup.ApplyPendingRestore(target);

        Assert.Equal("from backup", Recall(target, "k"));
        var aside = Assert.Single(Directory.GetDirectories(target, "before-restore-*"));
        Assert.Equal("previous", File.ReadAllText(Path.Combine(aside, "voice.json")));
        Assert.Equal("already here", Recall(aside, "k"));
    }

    [Fact]
    public void A_restore_waits_while_the_database_is_in_use_and_changes_nothing()
    {
        var source = Profile("busy-src");
        Remember(source, "k", "from backup");
        var file = Path.Combine(_root, "busy" + OmiBackup.Extension);
        OmiBackup.Export(source, Password, file);

        var target = Profile("busy-target");
        Remember(target, "k", "in use");
        File.WriteAllText(Path.Combine(target, "voice.json"), "current");
        OmiBackup.StageRestore(target, Password, file);

        string? result;
        using (new FileStream(Path.Combine(target, "omi.db"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            result = OmiBackup.ApplyPendingRestore(target);
        }

        Assert.Equal("restore: postponed, the database is in use", result);
        Assert.True(OmiBackup.HasPendingRestore(target));
        Assert.Equal("current", File.ReadAllText(Path.Combine(target, "voice.json")));
        Assert.Empty(Directory.GetDirectories(target, "before-restore-*"));

        Assert.StartsWith("restore: applied", OmiBackup.ApplyPendingRestore(target));
        Assert.Equal("from backup", Recall(target, "k"));
    }
}
