using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;
using RenderServer.Application.Options;

namespace RenderServer.Infrastructure.Security;

public sealed class FileSecretStore : ISecretStore
{
    private readonly string _filePath;
    private readonly PasswordHasher<string> _passwordHasher = new();
    private readonly Lock _lock = new();
    private SecretStoreDocument _doc = new();
    private DateTime _lastLoadedWriteTimeUtc = DateTime.MinValue;
    private long _lastLoadedLength = -1;

    public FileSecretStore(IOptions<SecurityOptions> options)
    {
        _filePath = Path.GetFullPath(options.Value.SecretsFilePath);
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        lock (_lock)
        {
            ReloadIfChangedLocked();
        }
    }

    public bool HasDashboardPassword()
    {
        lock (_lock)
        {
            ReloadIfChangedLocked();
            return !string.IsNullOrWhiteSpace(_doc.DashboardPasswordHash);
        }
    }

    public bool VerifyDashboardPassword(string password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return false;
        }

        string? storedHash;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            storedHash = _doc.DashboardPasswordHash;
        }

        if (string.IsNullOrWhiteSpace(storedHash))
        {
            return false;
        }

        var result = _passwordHasher.VerifyHashedPassword("dashboard", storedHash, password);
        return result is PasswordVerificationResult.Success or PasswordVerificationResult.SuccessRehashNeeded;
    }

    public async Task SetDashboardPasswordAsync(string newPassword, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(newPassword) || newPassword.Length < 8)
        {
            throw new ArgumentException("Das Passwort muss mindestens 8 Zeichen lang sein.", nameof(newPassword));
        }

        var hash = _passwordHasher.HashPassword("dashboard", newPassword);
        string json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            _doc.DashboardPasswordHash = hash;
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
    }

    public (bool IsValid, string? KeyId, string? ClientName) ValidateApiKey(string rawApiKey)
    {
        if (string.IsNullOrWhiteSpace(rawApiKey))
        {
            return (false, null, null);
        }

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(rawApiKey.Trim()));

        lock (_lock)
        {
            ReloadIfChangedLocked();
            foreach (var entry in _doc.ApiKeys)
            {
                if (entry.Revoked || string.IsNullOrWhiteSpace(entry.KeyHashHex))
                {
                    continue;
                }

                byte[] expectedHash;
                try
                {
                    expectedHash = Convert.FromHexString(entry.KeyHashHex);
                }
                catch
                {
                    continue;
                }

                if (expectedHash.Length == candidateHash.Length &&
                    CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                {
                    return (true, entry.KeyId, entry.ClientName);
                }
            }
        }

        return (false, null, null);
    }

    public async Task<(string KeyId, string PlaintextKey)> CreateApiKeyAsync(
        string clientName,
        CancellationToken cancellationToken = default)
    {
        var keyId = Guid.NewGuid().ToString("N")[..12];
        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var plaintext = $"rs_{keyId}_{Convert.ToHexStringLower(rawBytes)}";
        var hashHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plaintext)));

        string json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            _doc.ApiKeys.Add(new ApiKeyEntry
            {
                KeyId = keyId,
                ClientName = string.IsNullOrWhiteSpace(clientName) ? "Client" : clientName.Trim(),
                KeyHashHex = hashHex,
                Revoked = false,
                CreatedAtUtc = DateTime.UtcNow
            });
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
        return (keyId, plaintext);
    }

    public async Task<bool> RevokeApiKeyAsync(string keyId, CancellationToken cancellationToken = default)
    {
        string? json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            var entry = _doc.ApiKeys.FirstOrDefault(k => string.Equals(k.KeyId, keyId, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return false;
            }

            entry.Revoked = true;
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
        return true;
    }

    public IReadOnlyList<(string KeyId, string ClientName, bool Revoked, DateTime CreatedAtUtc)> ListApiKeys()
    {
        lock (_lock)
        {
            ReloadIfChangedLocked();
            return _doc.ApiKeys
                .Select(k => (k.KeyId, k.ClientName, k.Revoked, k.CreatedAtUtc))
                .ToList();
        }
    }

    public (bool IsValid, string? TokenId, Guid NodeId, string? NodeName) ValidateNodeToken(string rawToken)
    {
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return (false, null, Guid.Empty, null);
        }

        var candidateHash = SHA256.HashData(Encoding.UTF8.GetBytes(rawToken.Trim()));

        lock (_lock)
        {
            ReloadIfChangedLocked();
            foreach (var entry in _doc.NodeTokens)
            {
                if (entry.Revoked || string.IsNullOrWhiteSpace(entry.TokenHashHex))
                {
                    continue;
                }

                byte[] expectedHash;
                try
                {
                    expectedHash = Convert.FromHexString(entry.TokenHashHex);
                }
                catch
                {
                    continue;
                }

                if (expectedHash.Length == candidateHash.Length &&
                    CryptographicOperations.FixedTimeEquals(candidateHash, expectedHash))
                {
                    return (true, entry.TokenId, entry.NodeId, entry.NodeName);
                }
            }
        }

        return (false, null, Guid.Empty, null);
    }

    public async Task<(string TokenId, string PlaintextToken)> CreateNodeTokenAsync(
        Guid nodeId,
        string nodeName,
        CancellationToken cancellationToken = default)
    {
        var tokenId = Guid.NewGuid().ToString("N")[..12];
        var rawBytes = RandomNumberGenerator.GetBytes(32);
        var plaintext = $"rsn_{tokenId}_{Convert.ToHexStringLower(rawBytes)}";
        var hashHex = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(plaintext)));

        string json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            _doc.NodeTokens.Add(new NodeTokenEntry
            {
                TokenId = tokenId,
                NodeId = nodeId,
                NodeName = string.IsNullOrWhiteSpace(nodeName) ? "RenderNode" : nodeName.Trim(),
                TokenHashHex = hashHex,
                Revoked = false,
                CreatedAtUtc = DateTime.UtcNow
            });
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
        return (tokenId, plaintext);
    }

    public async Task<bool> RevokeNodeTokenAsync(string tokenId, CancellationToken cancellationToken = default)
    {
        string? json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            var entry = _doc.NodeTokens.FirstOrDefault(k => string.Equals(k.TokenId, tokenId, StringComparison.OrdinalIgnoreCase));
            if (entry is null)
            {
                return false;
            }

            entry.Revoked = true;
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
        return true;
    }

    public IReadOnlyList<(string TokenId, Guid NodeId, string NodeName, bool Revoked, DateTime CreatedAtUtc)> ListNodeTokens()
    {
        lock (_lock)
        {
            ReloadIfChangedLocked();
            return _doc.NodeTokens
                .Select(k => (k.TokenId, k.NodeId, k.NodeName, k.Revoked, k.CreatedAtUtc))
                .ToList();
        }
    }

    public string? GetBlenderExecutionPassword()
    {
        string? protectedBase64;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            protectedBase64 = _doc.BlenderExecutionPasswordProtected;
        }

        if (string.IsNullOrWhiteSpace(protectedBase64))
        {
            return null;
        }

        return UnprotectSecret(protectedBase64);
    }

    public async Task SetBlenderExecutionPasswordAsync(
        string password,
        bool useLocalMachineScope = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(password))
        {
            throw new ArgumentException("Das Passwort für das Blender-Ausführungskonto darf nicht leer sein.", nameof(password));
        }

        var protectedBase64 = ProtectSecret(password, useLocalMachineScope);
        string json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            _doc.BlenderExecutionPasswordProtected = protectedBase64;
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
    }

    public async Task ClearBlenderExecutionPasswordAsync(CancellationToken cancellationToken = default)
    {
        string json;
        lock (_lock)
        {
            ReloadIfChangedLocked();
            _doc.BlenderExecutionPasswordProtected = null;
            json = JsonSerializer.Serialize(_doc, JsonOptions);
        }

        await WriteAtomicAsync(json, cancellationToken);
    }

    private const uint CRYPTPROTECT_LOCAL_MACHINE = 0x04;

    private static string ProtectSecret(string plaintext, bool useLocalMachineScope)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI steht nur unter Windows zur Verfügung.");
        }

        var inputBytes = Encoding.UTF8.GetBytes(plaintext);
        var inHandle = GCHandle.Alloc(inputBytes, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var flags = useLocalMachineScope ? CRYPTPROTECT_LOCAL_MACHINE : 0u;
            var inBlob = new DATA_BLOB { cbData = inputBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "RenderServer.BlenderAccount", nint.Zero, nint.Zero, nint.Zero, flags, out outBlob))
            {
                throw new CryptographicException($"CryptProtectData fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            var protectedBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
            return Convert.ToBase64String(protectedBytes);
        }
        finally
        {
            inHandle.Free();
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static string UnprotectSecret(string protectedBase64)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("Windows DPAPI steht nur unter Windows zur Verfügung.");
        }

        var protectedBytes = Convert.FromBase64String(protectedBase64);
        var inHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
        var outBlob = new DATA_BLOB();
        try
        {
            var inBlob = new DATA_BLOB { cbData = protectedBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, 0, out outBlob))
            {
                throw new CryptographicException($"CryptUnprotectData fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
            }

            var plainBytes = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, plainBytes, 0, outBlob.cbData);
            return Encoding.UTF8.GetString(plainBytes);
        }
        finally
        {
            inHandle.Free();
            if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DATA_BLOB
    {
        public int cbData;
        public nint pbData;
    }

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        nint ppszDataDescr,
        nint pOptionalEntropy,
        nint pvReserved,
        nint pPromptStruct,
        uint dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    /// <summary>
    /// Reloads auth.json whenever another process (e.g. CLI --revoke-api-key) modified it on disk.
    /// Must be called while holding _lock.
    /// </summary>
    private void ReloadIfChangedLocked()
    {
        if (!File.Exists(_filePath))
        {
            if (_lastLoadedLength != -1)
            {
                _doc = new SecretStoreDocument();
                _lastLoadedWriteTimeUtc = DateTime.MinValue;
                _lastLoadedLength = -1;
            }

            return;
        }

        var info = new FileInfo(_filePath);
        if (info.LastWriteTimeUtc == _lastLoadedWriteTimeUtc && info.Length == _lastLoadedLength)
        {
            return;
        }

        // Brief retry loop in case an external process is mid-atomic-rename
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                using var fs = new FileStream(_filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(fs, Encoding.UTF8);
                var json = reader.ReadToEnd();
                _doc = JsonSerializer.Deserialize<SecretStoreDocument>(json, JsonOptions) ?? new SecretStoreDocument();
                info.Refresh();
                _lastLoadedWriteTimeUtc = info.LastWriteTimeUtc;
                _lastLoadedLength = info.Length;
                return;
            }
            catch (IOException) when (attempt < 4)
            {
                Thread.Sleep(25);
            }
        }
    }

    private async Task WriteAtomicAsync(string json, CancellationToken cancellationToken)
    {
        var tmp = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, cancellationToken);
        File.Move(tmp, _filePath, overwrite: true);

        lock (_lock)
        {
            if (File.Exists(_filePath))
            {
                var info = new FileInfo(_filePath);
                _lastLoadedWriteTimeUtc = info.LastWriteTimeUtc;
                _lastLoadedLength = info.Length;
            }
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private sealed class SecretStoreDocument
    {
        public string? DashboardPasswordHash { get; set; }
        public string? BlenderExecutionPasswordProtected { get; set; }
        public List<ApiKeyEntry> ApiKeys { get; set; } = [];
        public List<NodeTokenEntry> NodeTokens { get; set; } = [];
    }

    private sealed class ApiKeyEntry
    {
        public string KeyId { get; set; } = string.Empty;
        public string ClientName { get; set; } = string.Empty;
        public string KeyHashHex { get; set; } = string.Empty;
        public bool Revoked { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }

    private sealed class NodeTokenEntry
    {
        public string TokenId { get; set; } = string.Empty;
        public Guid NodeId { get; set; }
        public string NodeName { get; set; } = string.Empty;
        public string TokenHashHex { get; set; } = string.Empty;
        public bool Revoked { get; set; }
        public DateTime CreatedAtUtc { get; set; }
    }
}
