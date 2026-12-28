using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Konscious.Security.Cryptography;
using nssh.Models;

namespace nssh.Security;

// Version 1: magic(8), memory KiB(4), rounds(4), lanes(4), salt(16), nonce(12),
// ciphertext(variable), tag(16). All header bytes are authenticated as AAD.
public sealed class VaultStore : IDisposable
{
    private static readonly byte[] Magic = "NSSHVA01"u8.ToArray();
    private const int HeaderLength = 48;
    private const int TagLength = 16;
    private const int MemoryKiB = 262144;
    private const int Rounds = 3;
    private const int Lanes = 4;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private byte[] _key;
    private byte[] _salt;
    public string PathName { get; private set; }
    public VaultData Data { get; private set; }

    private VaultStore(string path, byte[] key, byte[] salt, VaultData data)
    { PathName = path; _key = key; _salt = salt; Data = data; }

    private static byte[] Derive(string password, byte[] salt, int memory, int iterations, int lanes)
    {
        if (memory < 32768 || memory > 1048576 || iterations is < 1 or > 20 || lanes is < 1 or > 16)
            throw new InvalidDataException("Unsupported or unsafe KDF parameters.");
        var passBytes = Encoding.UTF8.GetBytes(password);
        try
        {
            using var kdf = new Argon2id(passBytes)
            { Salt = salt, MemorySize = memory, Iterations = iterations, DegreeOfParallelism = lanes };
            return kdf.GetBytes(32);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passBytes);
            // Argon2id used 256 MB. Give it back to the system now.
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, true, true);
        }
    }

    public static async Task<VaultStore> CreateAsync(string path, string password)
    {
        if (File.Exists(path)) throw new IOException("Vault already exists. Choose another file.");
        
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = await Task.Run(() => Derive(password, salt, MemoryKiB, Rounds, Lanes));
        // Safer settings for new vaults. Existing vaults keep their own.
        var data = new VaultData { Options = new VaultOptions { AutoLockMinutes = 15, LockWithWindows = true } };
        var store = new VaultStore(path, key, salt, data);
        try { await store.SaveAsync(); return store; }
        catch { store.Dispose(); throw; }
    }

    public static async Task<VaultStore> OpenAsync(string path, string password)
    {
        var blob = await File.ReadAllBytesAsync(path);
        if (blob.Length < HeaderLength + TagLength) throw new InvalidDataException("Vault file is too short.");
        if (!blob.AsSpan(0, 8).SequenceEqual(Magic))
            throw new InvalidDataException("Not an nssh vault or unsupported vault version.");
        int memory = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(8, 4));
        int rounds = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(12, 4));
        int lanes = BinaryPrimitives.ReadInt32LittleEndian(blob.AsSpan(16, 4));
        byte[] salt = blob.AsSpan(20, 16).ToArray();
        byte[] key = await Task.Run(() => Derive(password, salt, memory, rounds, lanes));
        try
        {
            byte[] plain = new byte[blob.Length - HeaderLength - TagLength];
            using (var aes = new AesGcm(key, TagLength))
                aes.Decrypt(blob.AsSpan(36, 12), blob.AsSpan(HeaderLength, plain.Length),
                    blob.AsSpan(blob.Length - TagLength, TagLength), plain, blob.AsSpan(0, HeaderLength));
            try
            {
                var data = JsonSerializer.Deserialize<VaultData>(plain) ?? throw new InvalidDataException("Vault has no data.");
                return new VaultStore(path, key, salt, data);
            }
            finally { CryptographicOperations.ZeroMemory(plain); }
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }

    public async Task SaveAsync()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        await _gate.WaitAsync();
        try { await SaveCoreAsync(); }
        finally { _gate.Release(); }
    }

    // Caller owns the semaphore, including when changing the password.
    private async Task SaveCoreAsync()
    {
        ObjectDisposedException.ThrowIf(_wiped, this); // Never write a wiped vault over a good one.
        byte[] plain = JsonSerializer.SerializeToUtf8Bytes(Data);
        try
        {
                byte[] header = new byte[HeaderLength];
                Magic.CopyTo(header, 0);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8, 4), MemoryKiB);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12, 4), Rounds);
                BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16, 4), Lanes);
                _salt.CopyTo(header, 20);
                RandomNumberGenerator.Fill(header.AsSpan(36, 12));
                byte[] encrypted = new byte[HeaderLength + plain.Length + TagLength];
                header.CopyTo(encrypted, 0);
                using (var aes = new AesGcm(_key, TagLength))
                    aes.Encrypt(header.AsSpan(36, 12), plain,
                        encrypted.AsSpan(HeaderLength, plain.Length),
                        encrypted.AsSpan(HeaderLength + plain.Length, TagLength), header);
                string fullPath = System.IO.Path.GetFullPath(PathName);
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(fullPath)!);
                string temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    await File.WriteAllBytesAsync(temp, encrypted);
                    if (File.Exists(fullPath)) File.Replace(temp, fullPath, null);
                    else File.Move(temp, fullPath);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public async Task<bool> VerifyPasswordAsync(string password)
    {
        if (string.IsNullOrEmpty(password)) return false;
        var key = await Task.Run(() => Derive(password, _salt, MemoryKiB, Rounds, Lanes));
        try { return CryptographicOperations.FixedTimeEquals(key, _key); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public async Task ChangePasswordAsync(string password)
    {
        
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = await Task.Run(() => Derive(password, salt, MemoryKiB, Rounds, Lanes));
        if (_disposed)
        {
            CryptographicOperations.ZeroMemory(key);
            throw new InvalidOperationException("The vault was locked, so the password was not changed.");
        }
        await _gate.WaitAsync();
        try
        {
            var previousKey = _key;
            var previousSalt = _salt;
            _key = key;
            _salt = salt;
            try { await SaveCoreAsync(); CryptographicOperations.ZeroMemory(previousKey); }
            catch
            {
                CryptographicOperations.ZeroMemory(_key);
                _key = previousKey;
                _salt = previousSalt;
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    private volatile bool _disposed;
    private bool _wiped;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _ = WipeAsync();
    }

    // Saves that already started finish first, so locking cannot damage the file.
    private async Task WipeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            _wiped = true;
            CryptographicOperations.ZeroMemory(_key);
            CryptographicOperations.ZeroMemory(_salt);
            foreach (var credential in Data.Credentials) credential.Wipe();
            Data = new VaultData();
        }
        finally { _gate.Release(); }
    }
}
