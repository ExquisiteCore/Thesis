using System.Runtime.InteropServices;
using System.Text;
using Thesis.Core;
using Thesis.Schema;

namespace Thesis.Application.Ai;

public interface IAiSecretStore
{
    string? ReadApiKey(string provider);
    void SaveApiKey(string provider, string? apiKey);
    bool HasStoredApiKey(string provider);
    string? ResolveEffectiveApiKey(AiProviderSettings settings, out string source);
}

/// <summary>
/// Encrypts API keys per-user via Windows DPAPI (CryptProtectData) outside .thesis.json and workspace.json.
/// Never stores plaintext keys inside project files or exported packages.
/// </summary>
public sealed class LocalAiSecretStore : IAiSecretStore
{
    private readonly string storagePath;
    private readonly bool useDpapi;

    public static string DefaultFilePath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Thesis", "ai-secrets.dat");

    public LocalAiSecretStore(string? storagePath = null, bool? useDpapi = null)
    {
        this.storagePath = storagePath ?? DefaultFilePath;
        this.useDpapi = useDpapi ?? OperatingSystem.IsWindows();
    }

    public string? ReadApiKey(string provider)
    {
        var secrets = LoadAll();
        return secrets.TryGetValue(NormalizeProvider(provider), out var value) && !string.IsNullOrWhiteSpace(value)
            ? value
            : null;
    }

    public bool HasStoredApiKey(string provider) => ReadApiKey(provider) is not null;

    public void SaveApiKey(string provider, string? apiKey)
    {
        var key = NormalizeProvider(provider);
        var secrets = LoadAll();
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            secrets.Remove(key);
        }
        else
        {
            secrets[key] = apiKey.Trim();
        }
        SaveAll(secrets);
    }

    public string? ResolveEffectiveApiKey(AiProviderSettings settings, out string source)
    {
        var stored = ReadApiKey(settings.Provider);
        if (!string.IsNullOrWhiteSpace(stored))
        {
            source = "local";
            return stored;
        }

        var envName = string.Equals(settings.Provider, "deepseek", StringComparison.OrdinalIgnoreCase)
            ? "DEEPSEEK_API_KEY"
            : "OPENAI_API_KEY";
        var fromEnv = Environment.GetEnvironmentVariable(envName);
        if (!string.IsNullOrWhiteSpace(fromEnv))
        {
            source = $"env:{envName}";
            return fromEnv.Trim();
        }

        source = "none";
        return null;
    }

    private Dictionary<string, string> LoadAll()
    {
        if (!File.Exists(storagePath)) return new(StringComparer.OrdinalIgnoreCase);
        try
        {
            var raw = File.ReadAllBytes(storagePath);
            if (raw.Length == 0) return new(StringComparer.OrdinalIgnoreCase);
            var plaintext = useDpapi && OperatingSystem.IsWindows() ? UnprotectWindows(raw) : raw;
            var parsed = ThesisJson.Deserialize<Dictionary<string, string>>(Encoding.UTF8.GetString(plaintext));
            return new Dictionary<string, string>(parsed, StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException or InvalidOperationException)
        {
            return new(StringComparer.OrdinalIgnoreCase);
        }
    }

    private void SaveAll(Dictionary<string, string> secrets)
    {
        var directory = Path.GetDirectoryName(storagePath)!;
        Directory.CreateDirectory(directory);
        var plaintext = Encoding.UTF8.GetBytes(ThesisJson.Serialize(secrets));
        var payload = useDpapi && OperatingSystem.IsWindows() ? ProtectWindows(plaintext) : plaintext;
        using var lease = OutputPathLease.Acquire([storagePath]);
        using var transaction = new FileOutputTransaction();
        var staged = transaction.Stage(storagePath);
        File.WriteAllBytes(staged, payload);
        if (!OperatingSystem.IsWindows())
        {
            try { File.SetUnixFileMode(staged, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        transaction.Commit();
    }

    private static string NormalizeProvider(string provider) =>
        string.IsNullOrWhiteSpace(provider) ? "deepseek" : provider.Trim().ToLowerInvariant();

    private static byte[] ProtectWindows(byte[] plaintext)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        var handle = GCHandle.Alloc(plaintext, GCHandleType.Pinned);
        try
        {
            input.Size = plaintext.Length;
            input.Data = handle.AddrOfPinnedObject();
            if (!CryptProtectData(ref input, "Thesis.AiSecrets", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                throw new InvalidOperationException($"DPAPI CryptProtectData failed: {Marshal.GetLastWin32Error()}");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            handle.Free();
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    private static byte[] UnprotectWindows(byte[] ciphertext)
    {
        var input = new DataBlob();
        var output = new DataBlob();
        var handle = GCHandle.Alloc(ciphertext, GCHandleType.Pinned);
        try
        {
            input.Size = ciphertext.Length;
            input.Data = handle.AddrOfPinnedObject();
            if (!CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CryptProtectUiForbidden, out output))
                throw new InvalidOperationException($"DPAPI CryptUnprotectData failed: {Marshal.GetLastWin32Error()}");
            var result = new byte[output.Size];
            Marshal.Copy(output.Data, result, 0, output.Size);
            return result;
        }
        finally
        {
            handle.Free();
            if (output.Data != IntPtr.Zero) LocalFree(output.Data);
        }
    }

    private const int CryptProtectUiForbidden = 0x1;

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int Size;
        public IntPtr Data;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptProtectData(
        ref DataBlob dataIn,
        string? dataDescription,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CryptUnprotectData(
        ref DataBlob dataIn,
        IntPtr dataDescription,
        IntPtr optionalEntropy,
        IntPtr reserved,
        IntPtr promptStruct,
        int flags,
        out DataBlob dataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern IntPtr LocalFree(IntPtr hMem);
}

public sealed class InMemoryAiSecretStore : IAiSecretStore
{
    private readonly Dictionary<string, string> keys = new(StringComparer.OrdinalIgnoreCase);

    public string? ReadApiKey(string provider) =>
        keys.TryGetValue(provider, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    public bool HasStoredApiKey(string provider) => ReadApiKey(provider) is not null;

    public void SaveApiKey(string provider, string? apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) keys.Remove(provider);
        else keys[provider] = apiKey.Trim();
    }

    public string? ResolveEffectiveApiKey(AiProviderSettings settings, out string source)
    {
        var value = ReadApiKey(settings.Provider);
        source = value is null ? "none" : "memory";
        return value;
    }
}
