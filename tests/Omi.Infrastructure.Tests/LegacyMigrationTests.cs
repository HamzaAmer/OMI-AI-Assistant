using Omi.Infrastructure.Runtime;
using Omi.Infrastructure.Voice;
using Omi.Voice;

namespace Omi.Infrastructure.Tests;

/// <summary>The carry-over from the previous product name. All of it runs on temporary folders and variables, never on the real profile.</summary>
public class LegacyMigrationTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "omi-migrate-" + Guid.NewGuid().ToString("N")[..8]);

    public LegacyMigrationTests() => Directory.CreateDirectory(_root);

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

    private static string? NoEnvironment(string name) => null;

    private string Legacy() => Path.Combine(_root, "JARVIS");

    private string Current() => Path.Combine(_root, "OMI");

    [Fact]
    public void Settings_made_under_the_old_name_keep_working_and_a_new_setting_wins()
    {
        Environment.SetEnvironmentVariable("JARVIS_MIGRATE_TEST_KEY", "old-value");
        Environment.SetEnvironmentVariable("JARVIS_MIGRATE_TEST_BOTH", "old-both");
        Environment.SetEnvironmentVariable("OMI_MIGRATE_TEST_BOTH", "new-both");
        try
        {
            LegacyMigration.ApplyEnvironment();

            Assert.Equal("old-value", Environment.GetEnvironmentVariable("OMI_MIGRATE_TEST_KEY"));
            Assert.Equal("new-both", Environment.GetEnvironmentVariable("OMI_MIGRATE_TEST_BOTH"));
        }
        finally
        {
            foreach (var name in new[] { "JARVIS_MIGRATE_TEST_KEY", "JARVIS_MIGRATE_TEST_BOTH", "OMI_MIGRATE_TEST_KEY", "OMI_MIGRATE_TEST_BOTH" })
            {
                Environment.SetEnvironmentVariable(name, null);
            }
        }
    }

    [Fact]
    public void The_old_data_directory_is_moved_whole_to_the_new_one()
    {
        Directory.CreateDirectory(Path.Combine(Legacy(), "browser-profile"));
        File.WriteAllText(Path.Combine(Legacy(), "voice.json"), "{}");
        File.WriteAllText(Path.Combine(Legacy(), "browser-profile", "state"), "x");

        var resolved = LegacyMigration.Resolve(NoEnvironment, _root);

        Assert.Equal(Current(), resolved);
        Assert.True(File.Exists(Path.Combine(Current(), "voice.json")));
        Assert.True(File.Exists(Path.Combine(Current(), "browser-profile", "state")));
        Assert.False(Directory.Exists(Legacy()));
    }

    [Fact]
    public void An_empty_new_directory_made_by_a_client_does_not_block_the_move()
    {
        Directory.CreateDirectory(Current());
        Directory.CreateDirectory(Legacy());
        File.WriteAllText(Path.Combine(Legacy(), "omi-data.txt"), "x");

        var resolved = LegacyMigration.Resolve(NoEnvironment, _root);

        Assert.Equal(Current(), resolved);
        Assert.True(File.Exists(Path.Combine(Current(), "omi-data.txt")));
    }

    [Fact]
    public void A_new_directory_that_already_has_data_wins_and_the_old_one_is_left_alone()
    {
        Directory.CreateDirectory(Current());
        File.WriteAllText(Path.Combine(Current(), "keep.txt"), "new");
        Directory.CreateDirectory(Legacy());
        File.WriteAllText(Path.Combine(Legacy(), "old.txt"), "old");

        var resolved = LegacyMigration.Resolve(NoEnvironment, _root);

        Assert.Equal(Current(), resolved);
        Assert.True(File.Exists(Path.Combine(Legacy(), "old.txt")));
        Assert.True(File.Exists(Path.Combine(Current(), "keep.txt")));
    }

    [Fact]
    public void An_explicit_data_directory_is_used_as_it_is_and_nothing_is_moved()
    {
        Directory.CreateDirectory(Legacy());
        var chosen = Path.Combine(_root, "elsewhere");

        var resolved = LegacyMigration.Resolve(name => name == "OMI_DATA_DIR" ? chosen : null, _root);

        Assert.Equal(chosen, resolved);
        Assert.True(Directory.Exists(Legacy()));
    }

    [Fact]
    public void When_the_move_cannot_happen_the_old_directory_stays_in_use_so_nothing_is_hidden()
    {
        Directory.CreateDirectory(Legacy());
        var locked = Path.Combine(Legacy(), "in-use.db");
        using var handle = new FileStream(locked, FileMode.Create, FileAccess.ReadWrite, FileShare.None);

        var resolved = LegacyMigration.Resolve(NoEnvironment, _root);

        Assert.Equal(Legacy(), resolved);
        Assert.True(File.Exists(locked));
    }

    [Fact]
    public void The_database_of_the_old_name_is_renamed_with_its_journal_files_and_never_over_a_new_one()
    {
        File.WriteAllText(Path.Combine(_root, "jarvis.db"), "main");
        File.WriteAllText(Path.Combine(_root, "jarvis.db-wal"), "wal");

        LegacyMigration.RenameDatabase(_root);

        Assert.Equal("main", File.ReadAllText(Path.Combine(_root, "omi.db")));
        Assert.Equal("wal", File.ReadAllText(Path.Combine(_root, "omi.db-wal")));
        Assert.False(File.Exists(Path.Combine(_root, "jarvis.db")));

        File.WriteAllText(Path.Combine(_root, "jarvis.db"), "older");
        LegacyMigration.RenameDatabase(_root);

        Assert.Equal("main", File.ReadAllText(Path.Combine(_root, "omi.db")));
        Assert.True(File.Exists(Path.Combine(_root, "jarvis.db")));
    }

    [Fact]
    public void A_folder_of_the_old_name_is_renamed_only_when_the_new_one_does_not_exist()
    {
        Directory.CreateDirectory(Path.Combine(_root, "JARVIS Inbox"));
        File.WriteAllText(Path.Combine(_root, "JARVIS Inbox", "file.txt"), "x");

        LegacyMigration.MoveFolder(_root, "JARVIS Inbox", "OMI Inbox");

        Assert.True(File.Exists(Path.Combine(_root, "OMI Inbox", "file.txt")));

        Directory.CreateDirectory(Path.Combine(_root, "JARVIS Inbox"));
        LegacyMigration.MoveFolder(_root, "JARVIS Inbox", "OMI Inbox");

        Assert.True(Directory.Exists(Path.Combine(_root, "JARVIS Inbox")));
    }

    [Fact]
    public void A_memory_value_protected_under_the_old_product_name_is_still_readable_and_new_values_use_the_new_name()
    {
        var protector = new Omi.Infrastructure.Memory.DpapiValueProtector();
        var old = System.Security.Cryptography.ProtectedData.Protect(
            System.Text.Encoding.UTF8.GetBytes("my favourite language is C#"),
            System.Text.Encoding.UTF8.GetBytes("JARVIS.PersonalMemory.v1"),
            System.Security.Cryptography.DataProtectionScope.CurrentUser);

        Assert.Equal("my favourite language is C#", protector.Unprotect(old));
        Assert.Equal("new value", protector.Unprotect(protector.Protect("new value")));
        Assert.Throws<System.Security.Cryptography.CryptographicException>(() => System.Security.Cryptography.ProtectedData.Unprotect(
            protector.Protect("new value"), System.Text.Encoding.UTF8.GetBytes("JARVIS.PersonalMemory.v1"), System.Security.Cryptography.DataProtectionScope.CurrentUser));
    }

    [Fact]
    public void Voice_settings_saved_with_the_old_wake_words_wake_to_the_new_name_and_owner_choices_are_kept()
    {
        File.WriteAllText(
            Path.Combine(_root, "voice.json"),
            """{ "mode": "Enabled", "wakePhrase": "Jarvis", "wakeAliases": ["Hey Jarvis", "Wake up", "My Own Phrase"] }""");

        var settings = VoiceSettingsStore.Load(_root);

        Assert.Equal("Omi", settings.WakePhrase);
        Assert.Equal(["Hey Omi", "Wake up", "My Own Phrase"], settings.WakeAliases);
        Assert.Equal(VoiceMode.Enabled, settings.Mode);

        File.WriteAllText(Path.Combine(_root, "voice.json"), """{ "wakePhrase": "Computer" }""");
        Assert.Equal("Computer", VoiceSettingsStore.Load(_root).WakePhrase);
    }
}
