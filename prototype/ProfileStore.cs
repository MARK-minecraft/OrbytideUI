using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace NativeAssistantPrototype;

internal sealed record AppProfile(string Id, string Name, bool RequiresPassword);
internal sealed record CreatedAppProfile(AppProfile Profile, byte[] Key, string RecoveryKey);

internal sealed class ProfileStore
{
    public const string DefaultProfileId = "default";
    private const int PasswordIterations = 600_000;
    private const int ProfileKeySize = 32;
    private const int ProfileIndexSchemaVersion = 1;
    private readonly string appRoot = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OrbytideUI");
    private readonly string profilesRoot;
    private readonly string indexPath;
    private readonly JsonSerializerOptions jsonOptions = new() { WriteIndented = true };

    public ProfileStore()
    {
        profilesRoot = Path.Combine(appRoot, "profiles");
        indexPath = Path.Combine(profilesRoot, "profiles.json");
    }

    public IReadOnlyList<AppProfile> GetProfiles()
    {
        Directory.CreateDirectory(profilesRoot);
        RestrictDirectoryAccess(profilesRoot);
        var profiles = new List<AppProfile>
        {
            new(DefaultProfileId, "默认档案", false)
        };
        foreach (var record in ReadRecords())
        {
            profiles.Add(new AppProfile(record.Id, record.Name, true));
        }

        return profiles;
    }

    public string GetDataRoot(AppProfile profile)
    {
        if (profile.Id == DefaultProfileId)
        {
            return appRoot;
        }

        if (!Guid.TryParseExact(profile.Id, "N", out _)
            || ReadRecords().All(record => record.Id != profile.Id))
        {
            throw new InvalidDataException("The selected app profile is not registered.");
        }

        var path = Path.Combine(profilesRoot, profile.Id);
        Directory.CreateDirectory(path);
        RestrictDirectoryAccess(path);
        return path;
    }

    public void DeleteProfile(AppProfile profile)
    {
        if (profile.Id == DefaultProfileId)
        {
            throw new InvalidOperationException("The default app profile cannot be deleted.");
        }

        var records = ReadRecords();
        var index = records.FindIndex(record => record.Id == profile.Id);
        if (index < 0)
        {
            throw new InvalidDataException("The selected app profile is not registered.");
        }

        var profilePath = Path.Combine(profilesRoot, profile.Id);
        var tombstonePath = profilePath + ".deleting-" + Guid.NewGuid().ToString("N");
        var movedDirectory = false;
        if (Directory.Exists(profilePath))
        {
            Directory.Move(profilePath, tombstonePath);
            movedDirectory = true;
        }

        records.RemoveAt(index);
        try
        {
            SaveRecords(records);
        }
        catch
        {
            if (movedDirectory)
            {
                Directory.Move(tombstonePath, profilePath);
            }

            throw;
        }

        if (movedDirectory)
        {
            Directory.Delete(tombstonePath, recursive: true);
        }
    }

    public CreatedAppProfile CreateProfile(string name, string password)
    {
        name = name.Trim();
        if (name.Length is < 1 or > 40)
        {
            throw new ArgumentException("档案名称长度必须为 1 到 40 个字符。", nameof(name));
        }

        if (password.Length < 10)
        {
            throw new ArgumentException("档案密码至少需要 10 个字符。", nameof(password));
        }

        var records = ReadRecords();
        if (string.Equals(name, "默认档案", StringComparison.OrdinalIgnoreCase)
            || records.Any(record => string.Equals(record.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("档案名称已存在。");
        }

        var id = Guid.NewGuid().ToString("N");
        var key = RandomNumberGenerator.GetBytes(ProfileKeySize);
        var passwordSalt = RandomNumberGenerator.GetBytes(16);
        var recoverySalt = RandomNumberGenerator.GetBytes(16);
        var recoveryBytes = RandomNumberGenerator.GetBytes(ProfileKeySize);
        var windowsBinding = RandomNumberGenerator.GetBytes(ProfileKeySize);
        var protectedWindowsBinding = ProtectWindowsBinding(windowsBinding);
        var passwordBaseKey = DeriveKey(password, passwordSalt);
        var passwordWrappingKey = DeriveBoundKey(passwordBaseKey, windowsBinding);
        var passwordEnvelope = WrapKey(passwordWrappingKey, key, id, "password");
        var recoveryBaseKey = DeriveRecoveryKey(recoveryBytes, recoverySalt);
        var recoveryWrappingKey = DeriveBoundKey(recoveryBaseKey, windowsBinding);
        var recoveryEnvelope = WrapKey(recoveryWrappingKey, key, id, "recovery");
        var profilePath = Path.Combine(profilesRoot, id);
        var indexCommitted = false;
        try
        {
            records.Add(new ProfileRecord
            {
                Id = id,
                Name = name,
                WindowsBinding = protectedWindowsBinding,
                PasswordSalt = Convert.ToBase64String(passwordSalt),
                PasswordNonce = Convert.ToBase64String(passwordEnvelope.Nonce),
                PasswordCiphertext = Convert.ToBase64String(passwordEnvelope.Ciphertext),
                PasswordTag = Convert.ToBase64String(passwordEnvelope.Tag),
                RecoverySalt = Convert.ToBase64String(recoverySalt),
                RecoveryNonce = Convert.ToBase64String(recoveryEnvelope.Nonce),
                RecoveryCiphertext = Convert.ToBase64String(recoveryEnvelope.Ciphertext),
                RecoveryTag = Convert.ToBase64String(recoveryEnvelope.Tag)
            });
            Directory.CreateDirectory(profilesRoot);
            RestrictDirectoryAccess(profilesRoot);
            Directory.CreateDirectory(profilePath);
            RestrictDirectoryAccess(profilePath);
            SaveRecords(records);
            indexCommitted = true;
            var profile = new AppProfile(id, name, true);
            return new CreatedAppProfile(profile, key, Convert.ToHexString(recoveryBytes));
        }
        catch
        {
            if (!indexCommitted && Directory.Exists(profilePath))
            {
                Directory.Delete(profilePath, recursive: true);
            }

            CryptographicOperations.ZeroMemory(key);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordSalt);
            CryptographicOperations.ZeroMemory(recoverySalt);
            CryptographicOperations.ZeroMemory(recoveryBytes);
            CryptographicOperations.ZeroMemory(windowsBinding);
            CryptographicOperations.ZeroMemory(passwordBaseKey);
            CryptographicOperations.ZeroMemory(passwordWrappingKey);
            CryptographicOperations.ZeroMemory(recoveryBaseKey);
            CryptographicOperations.ZeroMemory(recoveryWrappingKey);
            ZeroEnvelope(passwordEnvelope);
            ZeroEnvelope(recoveryEnvelope);
        }
    }

    public bool TryUnlock(AppProfile profile, string password, out byte[]? profileKey)
    {
        profileKey = null;
        if (!profile.RequiresPassword)
        {
            return profile.Id == DefaultProfileId;
        }

        var record = ReadRecords().FirstOrDefault(item => item.Id == profile.Id);
        if (record is null)
        {
            return false;
        }

        byte[] salt;
        byte[] protectedWindowsBinding;
        byte[] nonce;
        byte[] ciphertext;
        byte[] tag;
        try
        {
            salt = Convert.FromBase64String(record.PasswordSalt);
            protectedWindowsBinding = Convert.FromBase64String(record.WindowsBinding);
            nonce = Convert.FromBase64String(record.PasswordNonce);
            ciphertext = Convert.FromBase64String(record.PasswordCiphertext);
            tag = Convert.FromBase64String(record.PasswordTag);
        }
        catch (FormatException)
        {
            throw new InvalidDataException("The selected app profile credentials are damaged.");
        }

        var passwordBaseKey = DeriveKey(password, salt);
        CryptographicOperations.ZeroMemory(salt);
        byte[] windowsBinding;
        try
        {
            windowsBinding = UnprotectWindowsBinding(protectedWindowsBinding);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedWindowsBinding);
        }

        var wrappingKey = DeriveBoundKey(passwordBaseKey, windowsBinding);
        CryptographicOperations.ZeroMemory(passwordBaseKey);
        CryptographicOperations.ZeroMemory(windowsBinding);
        try
        {
            try
            {
                profileKey = UnwrapKey(wrappingKey, profile.Id, "password", nonce, ciphertext, tag);
                return true;
            }
            catch (CryptographicException)
            {
                return false;
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(wrappingKey);
            CryptographicOperations.ZeroMemory(nonce);
            CryptographicOperations.ZeroMemory(ciphertext);
            CryptographicOperations.ZeroMemory(tag);
        }
    }

    public bool TryRecover(AppProfile profile, string recoveryKey, string newPassword, out byte[]? profileKey)
    {
        profileKey = null;
        if (newPassword.Length < 10)
        {
            throw new ArgumentException("档案密码至少需要 10 个字符。", nameof(newPassword));
        }

        var record = ReadRecords().FirstOrDefault(item => item.Id == profile.Id);
        if (record is null)
        {
            return false;
        }

        byte[] recoveryBytes;
        try
        {
            if (recoveryKey.Trim().Length != ProfileKeySize * 2
                || recoveryKey.Trim().Any(character => !Uri.IsHexDigit(character)))
            {
                return false;
            }

            recoveryBytes = Convert.FromHexString(recoveryKey.Trim());
        }
        catch (FormatException)
        {
            return false;
        }

        byte[] recoverySalt;
        byte[] protectedWindowsBinding;
        byte[] recoveryNonce;
        byte[] recoveryCiphertext;
        byte[] recoveryTag;
        try
        {
            recoverySalt = Convert.FromBase64String(record.RecoverySalt);
            protectedWindowsBinding = Convert.FromBase64String(record.WindowsBinding);
            recoveryNonce = Convert.FromBase64String(record.RecoveryNonce);
            recoveryCiphertext = Convert.FromBase64String(record.RecoveryCiphertext);
            recoveryTag = Convert.FromBase64String(record.RecoveryTag);
        }
        catch (FormatException)
        {
            CryptographicOperations.ZeroMemory(recoveryBytes);
            throw new InvalidDataException("The app profile recovery data is damaged.");
        }

        byte[] windowsBinding;
        try
        {
            windowsBinding = UnprotectWindowsBinding(protectedWindowsBinding);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedWindowsBinding);
        }

        var recoveryBaseKey = DeriveRecoveryKey(recoveryBytes, recoverySalt);
        var recoveryWrappingKey = DeriveBoundKey(recoveryBaseKey, windowsBinding);
        CryptographicOperations.ZeroMemory(recoveryBytes);
        CryptographicOperations.ZeroMemory(recoverySalt);
        CryptographicOperations.ZeroMemory(recoveryBaseKey);
        CryptographicOperations.ZeroMemory(windowsBinding);
        byte[] key;
        try
        {
            key = UnwrapKey(recoveryWrappingKey, profile.Id, "recovery", recoveryNonce, recoveryCiphertext, recoveryTag);
        }
        catch (CryptographicException)
        {
            CryptographicOperations.ZeroMemory(windowsBinding);
            CryptographicOperations.ZeroMemory(windowsBinding);
            return false;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(recoveryWrappingKey);
            CryptographicOperations.ZeroMemory(recoveryNonce);
            CryptographicOperations.ZeroMemory(recoveryCiphertext);
            CryptographicOperations.ZeroMemory(recoveryTag);
        }

        var newPasswordSalt = RandomNumberGenerator.GetBytes(16);
        var newPasswordBaseKey = DeriveKey(newPassword, newPasswordSalt);
        var newPasswordWrappingKey = DeriveBoundKey(newPasswordBaseKey, windowsBinding);
        CryptographicOperations.ZeroMemory(newPasswordBaseKey);
        CryptographicOperations.ZeroMemory(windowsBinding);
        var passwordEnvelope = WrapKey(newPasswordWrappingKey, key, profile.Id, "password");
        try
        {
            record.PasswordSalt = Convert.ToBase64String(newPasswordSalt);
            record.PasswordNonce = Convert.ToBase64String(passwordEnvelope.Nonce);
            record.PasswordCiphertext = Convert.ToBase64String(passwordEnvelope.Ciphertext);
            record.PasswordTag = Convert.ToBase64String(passwordEnvelope.Tag);
            var records = ReadRecords();
            records[records.FindIndex(item => item.Id == profile.Id)] = record;
            SaveRecords(records);
            profileKey = key;
            return true;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(newPasswordSalt);
            CryptographicOperations.ZeroMemory(newPasswordWrappingKey);
            CryptographicOperations.ZeroMemory(windowsBinding);
            ZeroEnvelope(passwordEnvelope);
        }
    }

    private List<ProfileRecord> ReadRecords()
    {
        if (!File.Exists(indexPath))
        {
            return [];
        }

        try
        {
            var index = JsonSerializer.Deserialize<ProfileIndex>(File.ReadAllText(indexPath))
                ?? throw new InvalidDataException("The app profile index is empty.");
            if (index.SchemaVersion != ProfileIndexSchemaVersion)
            {
                throw new InvalidDataException($"The app profile index uses unsupported schema version {index.SchemaVersion}.");
            }

            var records = index.Profiles;
            if (records.Any(record =>
                    !Guid.TryParseExact(record.Id, "N", out _)
                    || string.IsNullOrWhiteSpace(record.Name)
                    || string.IsNullOrWhiteSpace(record.WindowsBinding)
                    || string.IsNullOrWhiteSpace(record.PasswordSalt)
                    || string.IsNullOrWhiteSpace(record.PasswordNonce)
                    || string.IsNullOrWhiteSpace(record.PasswordCiphertext)
                    || string.IsNullOrWhiteSpace(record.PasswordTag)
                    || string.IsNullOrWhiteSpace(record.RecoverySalt)
                    || string.IsNullOrWhiteSpace(record.RecoveryNonce)
                    || string.IsNullOrWhiteSpace(record.RecoveryCiphertext)
                    || string.IsNullOrWhiteSpace(record.RecoveryTag))
                || records.Select(record => record.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != records.Count
                || records.Select(record => record.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count() != records.Count)
            {
                throw new InvalidDataException("The app profile index contains invalid or duplicate entries.");
            }

            return records;
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The app profile index is not valid JSON.", exception);
        }
    }

    private void SaveRecords(List<ProfileRecord> records)
    {
        var temporaryPath = indexPath + ".tmp";
        File.WriteAllText(temporaryPath, JsonSerializer.Serialize(new ProfileIndex
        {
            SchemaVersion = ProfileIndexSchemaVersion,
            Profiles = records
        }, jsonOptions));
        File.Move(temporaryPath, indexPath, overwrite: true);
    }

    private static byte[] DeriveKey(string password, byte[] salt) => Rfc2898DeriveBytes.Pbkdf2(
        Encoding.UTF8.GetBytes(password),
        salt,
        PasswordIterations,
        HashAlgorithmName.SHA256,
        ProfileKeySize);

    private static byte[] DeriveRecoveryKey(byte[] recoveryKey, byte[] salt)
    {
        var material = new byte[recoveryKey.Length + salt.Length];
        recoveryKey.CopyTo(material, 0);
        salt.CopyTo(material, recoveryKey.Length);
        try
        {
            return SHA256.HashData(material);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    private static byte[] DeriveBoundKey(byte[] passwordKey, byte[] windowsBinding) =>
        HMACSHA256.HashData(passwordKey, windowsBinding);

    private static string ProtectWindowsBinding(byte[] binding) =>
        Convert.ToBase64String(TransformWindowsBinding(binding, protect: true));

    private static byte[] UnprotectWindowsBinding(byte[] protectedBinding)
    {
        try
        {
            return TransformWindowsBinding(protectedBinding, protect: false);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(protectedBinding);
        }
    }

    private static byte[] TransformWindowsBinding(byte[] input, bool protect)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("App profile keys are bound to the current Windows user.");
        }

        var inputPointer = Marshal.AllocHGlobal(input.Length);
        Marshal.Copy(input, 0, inputPointer, input.Length);
        var inputBlob = new DataBlob { Size = input.Length, Data = inputPointer };
        DataBlob outputBlob = default;
        try
        {
            var succeeded = protect
                ? CryptProtectData(ref inputBlob, "OrbytideUI profile binding", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob)
                : CryptUnprotectData(ref inputBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out outputBlob);
            if (!succeeded)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows could not bind the app profile to the current user.");
            }

            var output = new byte[outputBlob.Size];
            Marshal.Copy(outputBlob.Data, output, 0, output.Length);
            return output;
        }
        finally
        {
            for (var index = 0; index < input.Length; index++)
            {
                Marshal.WriteByte(inputPointer, index, 0);
            }

            Marshal.FreeHGlobal(inputPointer);
            if (outputBlob.Data != IntPtr.Zero)
            {
                for (var index = 0; index < outputBlob.Size; index++)
                {
                    Marshal.WriteByte(outputBlob.Data, index, 0);
                }

                _ = LocalFree(outputBlob.Data);
            }
        }
    }

    private static KeyEnvelope WrapKey(byte[] wrappingKey, byte[] key, string profileId, string purpose)
    {
        var nonce = RandomNumberGenerator.GetBytes(12);
        var ciphertext = new byte[key.Length];
        var tag = new byte[16];
        using var aes = new AesGcm(wrappingKey, tag.Length);
        aes.Encrypt(nonce, key, ciphertext, tag, Encoding.UTF8.GetBytes($"OrbytideUI/profile/{profileId}/{purpose}/v1"));
        return new KeyEnvelope(nonce, ciphertext, tag);
    }

    private static byte[] UnwrapKey(
        byte[] wrappingKey,
        string profileId,
        string purpose,
        byte[] nonce,
        byte[] ciphertext,
        byte[] tag)
    {
        var key = new byte[ProfileKeySize];
        try
        {
            using var aes = new AesGcm(wrappingKey, 16);
            aes.Decrypt(nonce, ciphertext, tag, key, Encoding.UTF8.GetBytes($"OrbytideUI/profile/{profileId}/{purpose}/v1"));
            return key;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(key);
            throw;
        }
    }

    private static void ZeroEnvelope(KeyEnvelope envelope)
    {
        CryptographicOperations.ZeroMemory(envelope.Nonce);
        CryptographicOperations.ZeroMemory(envelope.Ciphertext);
        CryptographicOperations.ZeroMemory(envelope.Tag);
    }

    private static void RestrictDirectoryAccess(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = new DirectoryInfo(path);
        var security = directory.GetAccessControl();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var currentUser = WindowsIdentity.GetCurrent().User
            ?? throw new UnauthorizedAccessException("Could not determine the current Windows user.");
        security.SetAccessRule(new FileSystemAccessRule(
            currentUser,
            FileSystemRights.FullControl,
            AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private sealed class ProfileRecord
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string WindowsBinding { get; set; } = string.Empty;
        public string PasswordSalt { get; set; } = string.Empty;
        public string PasswordNonce { get; set; } = string.Empty;
        public string PasswordCiphertext { get; set; } = string.Empty;
        public string PasswordTag { get; set; } = string.Empty;
        public string RecoverySalt { get; set; } = string.Empty;
        public string RecoveryNonce { get; set; } = string.Empty;
        public string RecoveryCiphertext { get; set; } = string.Empty;
        public string RecoveryTag { get; set; } = string.Empty;
    }

    private sealed class ProfileIndex
    {
        public int SchemaVersion { get; set; }
        public List<ProfileRecord> Profiles { get; set; } = [];
    }

    private sealed record KeyEnvelope(byte[] Nonce, byte[] Ciphertext, byte[] Tag);

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob input,
        string description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("crypt32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob input,
        IntPtr description,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr prompt,
        int flags,
        out DataBlob output);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr memory);
}