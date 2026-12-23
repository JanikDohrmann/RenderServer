using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using RenderServer.Application.Abstractions;

namespace RenderServer.NodeAgent;

/// <summary>
/// Lightweight local secret store for RenderServer.NodeAgent (no EF Core, no ASP.NET Identity).
/// Stores the node's authentication token and optional Windows Blender execution password using DPAPI on Windows
/// or a chmod-600 file on Linux/macOS.
/// </summary>
public sealed class NodeLocalSecretStore : ISecretStore
{
    private readonly string _tokenFilePath;
    private readonly NodeAgentOptions _options;
    private readonly Lock _lock = new();

    public NodeLocalSecretStore(IOptions<NodeAgentOptions> options)
    {
        _options = options.Value;
        _tokenFilePath = Path.GetFullPath(_options.TokenFilePath);
    }

    public string? GetNodeToken()
    {
        if (!string.IsNullOrWhiteSpace(_options.NodeToken))
        {
            return _options.NodeToken.Trim();
        }

        var doc = ReadDoc();
        return string.IsNullOrWhiteSpace(doc.NodeTokenProtected) ? null : Unprotect(doc.NodeTokenProtected);
    }

    public async Task SetNodeTokenAsync(string token, bool useMachineScope = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(token))
        {
            throw new ArgumentException("Node-Token darf nicht leer sein.", nameof(token));
        }

        var doc = ReadDoc();
        doc.NodeTokenProtected = Protect(token.Trim(), useMachineScope);
        await WriteDocAsync(doc, ct);
    }

    public string? GetBlenderExecutionPassword()
    {
        var doc = ReadDoc();
        return string.IsNullOrWhiteSpace(doc.BlenderPasswordProtected) ? null : Unprotect(doc.BlenderPasswordProtected);
    }

    public async Task SetBlenderExecutionPasswordAsync(string password, bool useLocalMachineScope = false, CancellationToken cancellationToken = default)
    {
        var doc = ReadDoc();
        doc.BlenderPasswordProtected = Protect(password, useLocalMachineScope);
        await WriteDocAsync(doc, cancellationToken);
    }

    public async Task ClearBlenderExecutionPasswordAsync(CancellationToken cancellationToken = default)
    {
        var doc = ReadDoc();
        doc.BlenderPasswordProtected = null;
        await WriteDocAsync(doc, cancellationToken);
    }

    // Controller-only methods not used on NodeAgent
    public bool HasDashboardPassword() => false;
    public bool VerifyDashboardPassword(string password) => false;
    public Task SetDashboardPasswordAsync(string newPassword, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public (bool IsValid, string? KeyId, string? ClientName) ValidateApiKey(string rawApiKey) => (false, null, null);
    public Task<(string KeyId, string PlaintextKey)> CreateApiKeyAsync(string clientName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> RevokeApiKeyAsync(string keyId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IReadOnlyList<(string KeyId, string ClientName, bool Revoked, DateTime CreatedAtUtc)> ListApiKeys() => [];
    public (bool IsValid, string? TokenId, Guid NodeId, string? NodeName) ValidateNodeToken(string rawToken) => (false, null, Guid.Empty, null);
    public Task<(string TokenId, string PlaintextToken)> CreateNodeTokenAsync(Guid nodeId, string nodeName, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> RevokeNodeTokenAsync(string tokenId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public IReadOnlyList<(string TokenId, Guid NodeId, string NodeName, bool Revoked, DateTime CreatedAtUtc)> ListNodeTokens() => [];

    private NodeSecretDoc ReadDoc()
    {
        lock (_lock)
        {
            if (!File.Exists(_tokenFilePath))
            {
                return new NodeSecretDoc();
            }

            try
            {
                var json = File.ReadAllText(_tokenFilePath, Encoding.UTF8);
                return JsonSerializer.Deserialize<NodeSecretDoc>(json) ?? new NodeSecretDoc();
            }
            catch
            {
                return new NodeSecretDoc();
            }
        }
    }

    private static readonly JsonSerializerOptions IndentedJsonOptions = new() { WriteIndented = true };

    private async Task WriteDocAsync(NodeSecretDoc doc, CancellationToken ct)
    {
        var dir = Path.GetDirectoryName(_tokenFilePath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var json = JsonSerializer.Serialize(doc, IndentedJsonOptions);
        var tmp = $"{_tokenFilePath}.{Guid.NewGuid():N}.tmp";
        await File.WriteAllTextAsync(tmp, json, Encoding.UTF8, ct);
        File.Move(tmp, _tokenFilePath, overwrite: true);

        if (!RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            try
            {
                File.SetUnixFileMode(_tokenFilePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch { }
        }
    }

    private const uint CRYPTPROTECT_LOCAL_MACHINE = 0x4;

    private static string Protect(string plaintext, bool machineScope)
    {
        var bytes = Encoding.UTF8.GetBytes(plaintext);
        if (OperatingSystem.IsWindows())
        {
            var inHandle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            var outBlob = new DATA_BLOB();
            try
            {
                var flags = machineScope ? CRYPTPROTECT_LOCAL_MACHINE : 0u;
                var inBlob = new DATA_BLOB { cbData = bytes.Length, pbData = inHandle.AddrOfPinnedObject() };
                if (!CryptProtectData(ref inBlob, "RenderServer.NodeAgent", nint.Zero, nint.Zero, nint.Zero, flags, out outBlob))
                {
                    throw new CryptographicException($"CryptProtectData fehlgeschlagen (Win32-Fehler {Marshal.GetLastWin32Error()}).");
                }

                var protectedBytes = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, protectedBytes, 0, outBlob.cbData);
                var prefix = machineScope ? "dpapi-machine:" : "dpapi-user:";
                return prefix + Convert.ToBase64String(protectedBytes);
            }
            finally
            {
                inHandle.Free();
                if (outBlob.pbData != nint.Zero) LocalFree(outBlob.pbData);
            }
        }

        return "plain:" + Convert.ToBase64String(bytes);
    }

    private static string? Unprotect(string stored)
    {
        try
        {
            if ((stored.StartsWith("dpapi-user:", StringComparison.Ordinal) ||
                 stored.StartsWith("dpapi-machine:", StringComparison.Ordinal)) &&
                OperatingSystem.IsWindows())
            {
                var sepIdx = stored.IndexOf(':');
                var protectedBytes = Convert.FromBase64String(stored[(sepIdx + 1)..]);
                var inHandle = GCHandle.Alloc(protectedBytes, GCHandleType.Pinned);
                var outBlob = new DATA_BLOB();
                try
                {
                    var inBlob = new DATA_BLOB { cbData = protectedBytes.Length, pbData = inHandle.AddrOfPinnedObject() };
                    if (!CryptUnprotectData(ref inBlob, nint.Zero, nint.Zero, nint.Zero, nint.Zero, 0, out outBlob))
                    {
                        return null;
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

            if (stored.StartsWith("plain:", StringComparison.Ordinal))
            {
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored["plain:".Length..]));
            }

            return stored;
        }
        catch
        {
            return null;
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

    private sealed class NodeSecretDoc
    {
        public string? NodeTokenProtected { get; set; }
        public string? BlenderPasswordProtected { get; set; }
    }
}
