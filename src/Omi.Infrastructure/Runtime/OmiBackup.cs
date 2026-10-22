using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Omi.Infrastructure.Memory;

namespace Omi.Infrastructure.Runtime;

/// <summary>A backup could not be made or read. The message is safe to show the owner and never carries data from the backup.</summary>
public sealed class BackupException(string message) : Exception(message);

/// <summary>
/// The owner's whole OMI in one file, to move to another PC or keep safe: the database (memory, personal agent, schedules, history),
/// the voice settings and lexicon, the audit trail and the saved keys. The file is encrypted with a password the owner chooses
/// (AES-256-GCM, key from PBKDF2-SHA256), because what OMI keeps on disk is otherwise tied to this Windows account: memory values
/// and keys are decrypted for the backup and protected again for the account they are restored into.
///
/// A restore is staged, not applied: <see cref="StageRestore"/> checks the password and leaves the file for the runtime, which applies
/// it at its next start (<see cref="ApplyPendingRestore"/>), before anything has opened the database. What was there before is moved
/// aside into a dated folder, never deleted. The browser sign-ins are not included: they belong to this PC.
/// </summary>
public static class OmiBackup
{
    public const string Extension = ".omibackup";
    public const string PendingDirectory = "restore-pending";
    public const int MinimumPasswordLength = 8;

    private const int Iterations = 600_000;
    private const string DatabaseFile = "omi.db";
    private const string SettingsEntry = "settings.json";
    private const string ManifestEntry = "manifest.json";
    private static readonly byte[] Magic = "OMIBAK1"u8.ToArray();
    private static readonly byte[] PendingEntropy = Encoding.UTF8.GetBytes("OMI.PendingRestore.v1");
    private static readonly string[] PlainFiles = ["voice.json", "voice-lexicon.json", "audit.jsonl", "events.jsonl"];

    /// <summary>Writes the encrypted backup of <paramref name="dataDirectory"/> to <paramref name="outputPath"/>.</summary>
    public static void Export(string dataDirectory, string password, string outputPath)
    {
        CheckPassword(password);
        byte[] archive;
        using (var buffer = new MemoryStream())
        {
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                AddDatabase(zip, dataDirectory);
                foreach (var name in PlainFiles)
                {
                    AddFile(zip, Path.Combine(dataDirectory, name), name);
                }

                AddText(zip, SettingsEntry, JsonSerializer.Serialize(OwnerSettings.Load(dataDirectory)));
                AddText(zip, ManifestEntry, JsonSerializer.Serialize(new { format = 1, product = "OMI", created = DateTimeOffset.UtcNow }));
            }

            archive = buffer.ToArray();
        }

        try
        {
            var sealedBytes = Encrypt(archive, password);
            var temp = outputPath + ".tmp";
            File.WriteAllBytes(temp, sealedBytes);
            File.Move(temp, outputPath, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archive);
        }
    }

    /// <summary>
    /// Checks that <paramref name="backupPath"/> opens with <paramref name="password"/> and leaves it for the runtime to apply at its next
    /// start. Throws <see cref="BackupException"/> for a wrong password or a file that is not an OMI backup; nothing is changed then.
    /// </summary>
    public static void StageRestore(string dataDirectory, string password, string backupPath)
    {
        CheckPassword(password);
        var sealedBytes = File.ReadAllBytes(backupPath);
        var archive = Decrypt(sealedBytes, password);
        CryptographicOperations.ZeroMemory(archive);

        var pending = Path.Combine(dataDirectory, PendingDirectory);
        Directory.CreateDirectory(pending);
        File.WriteAllBytes(Path.Combine(pending, "backup" + Extension), sealedBytes);
        File.WriteAllBytes(Path.Combine(pending, "key.protected"),
            ProtectedData.Protect(Encoding.UTF8.GetBytes(password), PendingEntropy, DataProtectionScope.CurrentUser));
    }

    public static bool HasPendingRestore(string dataDirectory) => File.Exists(Path.Combine(dataDirectory, PendingDirectory, "backup" + Extension));

    /// <summary>
    /// Applies a staged restore. Call it at runtime start, before the database is opened. Returns null when nothing was staged, otherwise
    /// a one-line result for the log. If the database is still in use (another runtime), nothing is touched and the restore stays staged.
    /// </summary>
    public static string? ApplyPendingRestore(string dataDirectory)
    {
        var pending = Path.Combine(dataDirectory, PendingDirectory);
        var backupPath = Path.Combine(pending, "backup" + Extension);
        if (!File.Exists(backupPath))
        {
            return null;
        }

        byte[] archive;
        try
        {
            var password = Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(Path.Combine(pending, "key.protected")), PendingEntropy, DataProtectionScope.CurrentUser));
            archive = Decrypt(File.ReadAllBytes(backupPath), password);
        }
        catch (Exception failure) when (failure is IOException or CryptographicException or BackupException or UnauthorizedAccessException)
        {
            Directory.Delete(pending, recursive: true);
            return "restore: the staged backup could not be opened and was discarded (" + failure.GetType().Name + ")";
        }

        var aside = Path.Combine(dataDirectory, "before-restore-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture));
        try
        {
            // The database goes first: if it is in use, the move fails and nothing else has changed.
            Directory.CreateDirectory(aside);
            foreach (var name in new[] { DatabaseFile, DatabaseFile + "-wal", DatabaseFile + "-shm" }.Concat(PlainFiles).Append(OwnerSettings.FileName))
            {
                var current = Path.Combine(dataDirectory, name);
                if (File.Exists(current))
                {
                    File.Move(current, Path.Combine(aside, name));
                }
            }
        }
        catch (IOException)
        {
            // Put back whatever already moved, so the profile is exactly as it was, and try again on the next start.
            foreach (var moved in Directory.GetFiles(aside))
            {
                File.Move(moved, Path.Combine(dataDirectory, Path.GetFileName(moved)), overwrite: false);
            }

            Directory.Delete(aside);
            CryptographicOperations.ZeroMemory(archive);
            return "restore: postponed, the database is in use";
        }

        try
        {
            using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName == ManifestEntry)
                {
                    continue;
                }

                if (entry.FullName == SettingsEntry)
                {
                    using var reader = new StreamReader(entry.Open());
                    OwnerSettings.Save(dataDirectory, JsonSerializer.Deserialize<Dictionary<string, string>>(reader.ReadToEnd()) ?? []);
                    continue;
                }

                if (entry.FullName == DatabaseFile || PlainFiles.Contains(entry.FullName))
                {
                    entry.ExtractToFile(Path.Combine(dataDirectory, entry.FullName), overwrite: true);
                }
            }

            ProtectMemory(Path.Combine(dataDirectory, DatabaseFile));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(archive);
        }

        Directory.Delete(pending, recursive: true);
        return "restore: applied; the previous files are in " + Path.GetFileName(aside);
    }

    // ------------------------------------------------------------------ database

    /// <summary>A consistent copy of the live database (SQLite's own backup), with every memory value decrypted into the copy.</summary>
    private static void AddDatabase(ZipArchive zip, string dataDirectory)
    {
        var source = Path.Combine(dataDirectory, DatabaseFile);
        if (!File.Exists(source))
        {
            return;
        }

        var copy = Path.Combine(Path.GetTempPath(), "omi-backup-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var from = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = source, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString()))
            using (var to = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = copy, Pooling = false }.ToString()))
            {
                from.Open();
                to.Open();
                from.BackupDatabase(to);
                RewriteMemory(to, decrypt: true);
            }

            zip.CreateEntryFromFile(copy, DatabaseFile, CompressionLevel.Optimal);
        }
        finally
        {
            File.Delete(copy);
        }
    }

    /// <summary>Protects the memory values of a restored database for this Windows account.</summary>
    private static void ProtectMemory(string database)
    {
        if (!File.Exists(database))
        {
            return;
        }

        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Pooling = false }.ToString());
        connection.Open();
        RewriteMemory(connection, decrypt: false);
    }

    /// <summary>
    /// Memory values are DPAPI-protected per Windows account. In a backup they are stored decrypted (the whole file is encrypted with the
    /// owner's password) and a marker says so; on restore they are protected again and the marker is removed.
    /// </summary>
    private static void RewriteMemory(SqliteConnection connection, bool decrypt)
    {
        if (!TableExists(connection, "memory_items"))
        {
            return;
        }

        if (!decrypt && !TableExists(connection, "omi_backup_meta"))
        {
            return;
        }

        var protector = new DpapiValueProtector();
        using var transaction = connection.BeginTransaction();
        var rows = new List<(string Id, byte[] Value)>();
        using (var read = connection.CreateCommand())
        {
            read.Transaction = transaction;
            read.CommandText = "SELECT id, value_enc FROM memory_items";
            using var reader = read.ExecuteReader();
            while (reader.Read())
            {
                rows.Add((reader.GetString(0), (byte[])reader["value_enc"]));
            }
        }

        foreach (var (id, value) in rows)
        {
            byte[] next;
            if (value.Length == 0)
            {
                continue;
            }

            if (decrypt)
            {
                try
                {
                    next = Encoding.UTF8.GetBytes(protector.Unprotect(value));
                }
                catch (CryptographicException)
                {
                    // Written under another Windows profile: unreadable on this account and on any other, so it travels as empty.
                    next = [];
                }
            }
            else
            {
                next = protector.Protect(Encoding.UTF8.GetString(value));
            }

            using var write = connection.CreateCommand();
            write.Transaction = transaction;
            write.CommandText = "UPDATE memory_items SET value_enc = $v WHERE id = $id";
            write.Parameters.AddWithValue("$v", next);
            write.Parameters.AddWithValue("$id", id);
            write.ExecuteNonQuery();
        }

        using (var marker = connection.CreateCommand())
        {
            marker.Transaction = transaction;
            marker.CommandText = decrypt
                ? "CREATE TABLE IF NOT EXISTS omi_backup_meta (name TEXT PRIMARY KEY, value TEXT NOT NULL); INSERT OR REPLACE INTO omi_backup_meta VALUES ('memory_plaintext', '1');"
                : "DROP TABLE omi_backup_meta;";
            marker.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private static bool TableExists(SqliteConnection connection, string table)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = $t";
        command.Parameters.AddWithValue("$t", table);
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) > 0;
    }

    // ------------------------------------------------------------------ files and encryption

    private static void AddFile(ZipArchive zip, string path, string name)
    {
        if (!File.Exists(path))
        {
            return;
        }

        // The audit trail may be being appended to: read it shared, as it is now.
        using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
        source.CopyTo(target);
    }

    private static void AddText(ZipArchive zip, string name, string text)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(text);
    }

    private static void CheckPassword(string password)
    {
        if (string.IsNullOrEmpty(password) || password.Length < MinimumPasswordLength)
        {
            throw new BackupException($"The backup password must be at least {MinimumPasswordLength} characters.");
        }
    }

    internal static byte[] Encrypt(byte[] plain, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key, tag.Length);
            aes.Encrypt(nonce, plain, cipher, tag, Magic);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }

        return [.. Magic, .. salt, .. nonce, .. tag, .. cipher];
    }

    internal static byte[] Decrypt(byte[] sealedBytes, string password)
    {
        var header = Magic.Length + 16 + 12 + 16;
        if (sealedBytes.Length < header || !sealedBytes.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new BackupException("This is not an OMI backup file.");
        }

        var salt = sealedBytes.AsSpan(Magic.Length, 16);
        var nonce = sealedBytes.AsSpan(Magic.Length + 16, 12);
        var tag = sealedBytes.AsSpan(Magic.Length + 28, 16);
        var cipher = sealedBytes.AsSpan(header);
        var key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        var plain = new byte[cipher.Length];
        try
        {
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, Magic);
            return plain;
        }
        catch (AuthenticationTagMismatchException)
        {
            throw new BackupException("Wrong password, or the backup file is damaged.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }
}
