using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace NativeAssistantPrototype;

internal sealed class StoredConversation
{
    public string Id { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string ConnectionId { get; set; } = string.Empty;
    public string ConnectionName { get; set; } = string.Empty;
    public string Model { get; set; } = string.Empty;
    public List<OllamaChatTurn> Turns { get; set; } = [];
    /// <summary>
    /// Which excerpts each assistant turn was given. Stored beside the transcript, not inside
    /// it: the text must stay exactly what the model said, and the sources must stay available
    /// after the document is deleted or the workspace is re-embedded.
    /// </summary>
    public List<StoredCitationSet> Citations { get; set; } = [];
    public DateTimeOffset UpdatedAt { get; set; }

    // Running totals for the whole conversation, shown under the thread.
    public long InputTokens { get; set; }
    public long OutputTokens { get; set; }
    public long CachedTokens { get; set; }
    public double CostUsd { get; set; }
    public int RequestCount { get; set; }

    // Written by older builds; kept so previously saved history still deserializes.
    public AiProvider? Provider { get; set; }

    public void ApplyLegacyProvider()
    {
        if (!string.IsNullOrWhiteSpace(ConnectionId) || Provider is null)
        {
            return;
        }

        (ConnectionId, ConnectionName) = Provider switch
        {
            AiProvider.DeepSeek => ("deepseek", "DeepSeek"),
            AiProvider.VolcengineArk => ("volcengine-ark", "火山"),
            _ => ("ollama", "Ollama")
        };
    }
}

internal sealed class ChatHistoryStore : IDisposable
{
    private const int KeySize = 32;
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int Pbkdf2Iterations = 600_000;
    private const int VaultVersion = 1;
    private const int DatabaseSchemaVersion = 1;
    private readonly string rootPath;
    private readonly JsonSerializerOptions jsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
    private byte[]? dataKey;
    private bool disposed;

    public ChatHistoryStore(string? dataRoot = null)
    {
        dataRoot ??= Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "OrbytideUI");
        rootPath = Path.Combine(dataRoot, "history");
    }

    public bool IsInitialized => File.Exists(VaultPath);
    public bool IsUnlocked => dataKey is not null;

    private string VaultPath => Path.Combine(rootPath, "vault.json");
    private string DatabasePath => Path.Combine(rootPath, "history.db");
    private string DatabaseBackupPath => Path.Combine(rootPath, "history.db.pre-schema-v1.bak");

    public void DeleteVault()
    {
        ThrowIfDisposed();
        if (dataKey is not null)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            dataKey = null;
        }

        if (Directory.Exists(rootPath))
        {
            Directory.Delete(rootPath, recursive: true);
        }
    }

    public string Initialize(string password)
    {
        ThrowIfDisposed();
        ValidatePassword(password);
        if (IsInitialized)
        {
            throw new InvalidOperationException("Chat history has already been initialized.");
        }

        Directory.CreateDirectory(rootPath);
        RestrictDirectoryAccess(rootPath);
        var key = RandomNumberGenerator.GetBytes(KeySize);
        var recoveryKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(KeySize));
        try
        {
            var manifest = CreateManifest(key, password, recoveryKey);
            WriteManifest(manifest);
            dataKey = key;
            InitializeDatabase();
            return recoveryKey;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            dataKey = null;
            throw;
        }
    }

    public void Unlock(string password)
    {
        ThrowIfDisposed();
        var manifest = ReadManifest();
        var passwordKey = DeriveKey(password, Convert.FromBase64String(manifest.PasswordSalt));
        try
        {
            ReplaceDataKey(Decrypt(
                passwordKey,
                Convert.FromBase64String(manifest.PasswordNonce),
                Convert.FromBase64String(manifest.PasswordCiphertext),
                Convert.FromBase64String(manifest.PasswordTag),
                "OrbytideUI/chat-history/password/v1"
            ));
        }
        catch (CryptographicException exception)
        {
            throw new UnauthorizedAccessException("The chat history password is incorrect.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordKey);
        }

        InitializeDatabase();
    }

    public void RecoverAndUnlock(string recoveryKey, string newPassword)
    {
        ThrowIfDisposed();
        ValidatePassword(newPassword);
        var manifest = ReadManifest();
        var recoveryBytes = ParseRecoveryKey(recoveryKey);
        try
        {
            var recoverySalt = Convert.FromBase64String(manifest.RecoverySalt);
            var recoveryMaterial = recoveryBytes.Concat(recoverySalt).ToArray();
            byte[] recoveryWrappingKey;
            try
            {
                recoveryWrappingKey = SHA256.HashData(recoveryMaterial);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveryMaterial);
                CryptographicOperations.ZeroMemory(recoverySalt);
            }

            byte[] recoveredDataKey;
            try
            {
                recoveredDataKey = Decrypt(
                    recoveryWrappingKey,
                    Convert.FromBase64String(manifest.RecoveryNonce),
                    Convert.FromBase64String(manifest.RecoveryCiphertext),
                    Convert.FromBase64String(manifest.RecoveryTag),
                    "OrbytideUI/chat-history/recovery/v1"
                );
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveryWrappingKey);
            }

            try
            {
                manifest = CreateManifest(recoveredDataKey, newPassword, recoveryKey);
                WriteManifest(manifest);
                ReplaceDataKey(recoveredDataKey);
            }
            catch
            {
                CryptographicOperations.ZeroMemory(recoveredDataKey);
                throw;
            }
        }
        catch (CryptographicException exception)
        {
            throw new UnauthorizedAccessException("The chat history recovery key is incorrect.", exception);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recoveryBytes);
        }

        InitializeDatabase();
    }

    public IReadOnlyList<StoredConversation> GetAll()
    {
        var key = GetDataKey();
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT id, updated_at, nonce, ciphertext, tag
            FROM conversations
            ORDER BY updated_at DESC
            """;

        using var reader = command.ExecuteReader();
        var conversations = new List<StoredConversation>();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var updatedAt = DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1));
            var plaintext = Decrypt(
                key,
                (byte[])reader["nonce"],
                (byte[])reader["ciphertext"],
                (byte[])reader["tag"],
                GetAssociatedData(id, updatedAt)
            );
            try
            {
                var conversation = JsonSerializer.Deserialize<StoredConversation>(plaintext, jsonOptions)
                    ?? throw new InvalidDataException($"Chat history entry '{id}' is empty.");
                conversation.ApplyLegacyProvider();
                conversations.Add(conversation);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }

        return conversations;
    }

    public void Save(StoredConversation conversation)
    {
        var key = GetDataKey();
        var plaintext = JsonSerializer.SerializeToUtf8Bytes(conversation, jsonOptions);
        EncryptedPayload payload;
        try
        {
            payload = Encrypt(key, plaintext, GetAssociatedData(conversation.Id, conversation.UpdatedAt));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }

        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT INTO conversations (id, updated_at, nonce, ciphertext, tag)
            VALUES ($id, $updatedAt, $nonce, $ciphertext, $tag)
            ON CONFLICT(id) DO UPDATE SET
                updated_at = excluded.updated_at,
                nonce = excluded.nonce,
                ciphertext = excluded.ciphertext,
                tag = excluded.tag
            """;
        command.Parameters.AddWithValue("$id", conversation.Id);
        command.Parameters.AddWithValue("$updatedAt", conversation.UpdatedAt.ToUnixTimeMilliseconds());
        command.Parameters.AddWithValue("$nonce", payload.Nonce);
        command.Parameters.AddWithValue("$ciphertext", payload.Ciphertext);
        command.Parameters.AddWithValue("$tag", payload.Tag);
        command.ExecuteNonQuery();
    }

    public void Delete(string id)
    {
        _ = GetDataKey();
        using var connection = OpenDatabase();
        using var command = connection.CreateCommand();
        command.CommandText = "DELETE FROM conversations WHERE id = $id";
        command.Parameters.AddWithValue("$id", id);
        command.ExecuteNonQuery();
    }

    public void Dispose()
    {
        if (disposed)
        {
            return;
        }

        if (dataKey is not null)
        {
            CryptographicOperations.ZeroMemory(dataKey);
            dataKey = null;
        }

        disposed = true;
    }

    private static VaultManifest CreateManifest(byte[] key, string password, string recoveryKey)
    {
        var passwordSalt = RandomNumberGenerator.GetBytes(16);
        var passwordWrappingKey = DeriveKey(password, passwordSalt);
        try
        {
            var protectedPasswordWrap = Encrypt(passwordWrappingKey, key, "OrbytideUI/chat-history/password/v1");
            var recoveryBytes = ParseRecoveryKey(recoveryKey);
            try
            {
                var recoverySalt = RandomNumberGenerator.GetBytes(16);
                var recoveryMaterial = recoveryBytes.Concat(recoverySalt).ToArray();
                byte[] recoveryWrappingKey;
                try
                {
                    recoveryWrappingKey = SHA256.HashData(recoveryMaterial);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(recoveryMaterial);
                }

                try
                {
                    var recoveryWrap = Encrypt(
                        recoveryWrappingKey,
                        key,
                        "OrbytideUI/chat-history/recovery/v1"
                    );
                    return new VaultManifest
                    {
                        Version = VaultVersion,
                        PasswordIterations = Pbkdf2Iterations,
                        PasswordSalt = Convert.ToBase64String(passwordSalt),
                        PasswordNonce = Convert.ToBase64String(protectedPasswordWrap.Nonce),
                        PasswordCiphertext = Convert.ToBase64String(protectedPasswordWrap.Ciphertext),
                        PasswordTag = Convert.ToBase64String(protectedPasswordWrap.Tag),
                        RecoverySalt = Convert.ToBase64String(recoverySalt),
                        RecoveryNonce = Convert.ToBase64String(recoveryWrap.Nonce),
                        RecoveryCiphertext = Convert.ToBase64String(recoveryWrap.Ciphertext),
                        RecoveryTag = Convert.ToBase64String(recoveryWrap.Tag)
                    };
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(recoveryWrappingKey);
                    CryptographicOperations.ZeroMemory(recoverySalt);
                }
            }
            finally
            {
                CryptographicOperations.ZeroMemory(recoveryBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordWrappingKey);
            CryptographicOperations.ZeroMemory(passwordSalt);
        }
    }

    private static EncryptedPayload Encrypt(byte[] key, byte[] plaintext, string associatedData)
    {
        var nonce = RandomNumberGenerator.GetBytes(NonceSize);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[TagSize];
        using var aes = new AesGcm(key, TagSize);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, Encoding.UTF8.GetBytes(associatedData));
        return new EncryptedPayload(nonce, ciphertext, tag);
    }

    private static byte[] Decrypt(
        byte[] key,
        byte[] nonce,
        byte[] ciphertext,
        byte[] tag,
        string associatedData)
    {
        var plaintext = new byte[ciphertext.Length];
        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, Encoding.UTF8.GetBytes(associatedData));
            return plaintext;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(plaintext);
            throw;
        }
    }

    private static byte[] DeriveKey(string password, byte[] salt)
    {
        var passwordBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            return Rfc2898DeriveBytes.Pbkdf2(
                passwordBytes,
                salt,
                Pbkdf2Iterations,
                HashAlgorithmName.SHA256,
                KeySize
            );
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    private static byte[] ParseRecoveryKey(string recoveryKey)
    {
        var normalized = recoveryKey.Trim();
        if (normalized.Length != KeySize * 2 || normalized.Any(character => !Uri.IsHexDigit(character)))
        {
            throw new FormatException("The recovery key must contain 64 hexadecimal characters.");
        }

        return Convert.FromHexString(normalized);
    }

    private static void ValidatePassword(string password)
    {
        if (password.Length < 10)
        {
            throw new ArgumentException("Use a chat history password with at least 10 characters.", nameof(password));
        }
    }

    private void InitializeDatabase()
    {
        BackupDatabaseBeforeSchemaUpgrade();
        using var connection = OpenDatabase();
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version";
        var schemaVersion = Convert.ToInt32(command.ExecuteScalar());
        if (schemaVersion > DatabaseSchemaVersion)
        {
            throw new InvalidDataException($"The chat history database uses unsupported schema version {schemaVersion}.");
        }

        if (schemaVersion == 0)
        {
            command.CommandText = """
                CREATE TABLE IF NOT EXISTS conversations (
                    id TEXT PRIMARY KEY NOT NULL,
                    updated_at INTEGER NOT NULL,
                    nonce BLOB NOT NULL,
                    ciphertext BLOB NOT NULL,
                    tag BLOB NOT NULL
                );
                """;
            command.ExecuteNonQuery();
        }

        ValidateDatabaseSchema(connection, transaction);
        if (schemaVersion == 0)
        {
            command.CommandText = $"PRAGMA user_version = {DatabaseSchemaVersion}";
            command.ExecuteNonQuery();
        }

        transaction.Commit();
    }

    private void BackupDatabaseBeforeSchemaUpgrade()
    {
        if (!File.Exists(DatabasePath) || File.Exists(DatabaseBackupPath))
        {
            return;
        }

        using var source = OpenDatabase();
        using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabaseBackupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString());
        destination.Open();
        source.BackupDatabase(destination);
    }

    private static void ValidateDatabaseSchema(SqliteConnection connection, SqliteTransaction transaction)
    {
        var expectedColumns = new[]
        {
            (Name: "id", Type: "TEXT", NotNull: true, PrimaryKey: true),
            (Name: "updated_at", Type: "INTEGER", NotNull: true, PrimaryKey: false),
            (Name: "nonce", Type: "BLOB", NotNull: true, PrimaryKey: false),
            (Name: "ciphertext", Type: "BLOB", NotNull: true, PrimaryKey: false),
            (Name: "tag", Type: "BLOB", NotNull: true, PrimaryKey: false)
        };
        var actualColumns = new List<(string Name, string Type, bool NotNull, bool PrimaryKey)>();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(conversations)";
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            actualColumns.Add((
                reader.GetString(1),
                reader.GetString(2).ToUpperInvariant(),
                reader.GetInt64(3) != 0,
                reader.GetInt64(5) != 0
            ));
        }

        if (!actualColumns.SequenceEqual(expectedColumns))
        {
            throw new InvalidDataException("The chat history database schema does not match the supported format. The original database was preserved.");
        }
    }

    private SqliteConnection OpenDatabase()
    {
        _ = GetDataKey();
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = DatabasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private
        }.ToString());
        connection.Open();
        return connection;
    }

    private byte[] GetDataKey()
    {
        ThrowIfDisposed();
        return dataKey ?? throw new InvalidOperationException("Unlock chat history before accessing it.");
    }

    private VaultManifest ReadManifest()
    {
        if (!IsInitialized)
        {
            throw new InvalidOperationException("Chat history has not been initialized.");
        }

        var manifest = JsonSerializer.Deserialize<VaultManifest>(File.ReadAllText(VaultPath))
            ?? throw new InvalidDataException("The chat history vault manifest is empty.");
        if (manifest.Version != VaultVersion || manifest.PasswordIterations != Pbkdf2Iterations)
        {
            throw new InvalidDataException("The chat history vault format is not supported by this version.");
        }

        return manifest;
    }

    private void WriteManifest(VaultManifest manifest)
    {
        Directory.CreateDirectory(rootPath);
        var temporaryPath = VaultPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temporaryPath, VaultPath, overwrite: true);
    }

    private void ReplaceDataKey(byte[] key)
    {
        if (dataKey is not null)
        {
            CryptographicOperations.ZeroMemory(dataKey);
        }

        dataKey = key;
    }

    private static string GetAssociatedData(string id, DateTimeOffset updatedAt) =>
        $"OrbytideUI/chat-history/conversation/v1|{id}|{updatedAt.ToUnixTimeMilliseconds()}";

    private static void RestrictDirectoryAccess(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var security = new DirectoryInfo(path).GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var currentUser = System.Security.Principal.WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("Could not determine the current Windows user.");
        security.SetAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            currentUser,
            System.Security.AccessControl.FileSystemRights.FullControl,
            System.Security.AccessControl.AccessControlType.Allow
        ));
        new DirectoryInfo(path).SetAccessControl(security);
    }

    private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(disposed, this);

    private sealed class VaultManifest
    {
        public int Version { get; set; }
        public int PasswordIterations { get; set; }
        public string PasswordSalt { get; set; } = string.Empty;
        public string PasswordNonce { get; set; } = string.Empty;
        public string PasswordCiphertext { get; set; } = string.Empty;
        public string PasswordTag { get; set; } = string.Empty;
        public string RecoverySalt { get; set; } = string.Empty;
        public string RecoveryNonce { get; set; } = string.Empty;
        public string RecoveryCiphertext { get; set; } = string.Empty;
        public string RecoveryTag { get; set; } = string.Empty;
    }

    private sealed record EncryptedPayload(byte[] Nonce, byte[] Ciphertext, byte[] Tag);
}
