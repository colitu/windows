using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace v2rayN.Services;

/// <summary>
/// The key only this computer holds (Gecko protocol version 1): the panel binds the tickets of a
/// configuration to <see cref="Public"/>, so a stolen configuration opens no session without
/// <see cref="Seed"/>. <see cref="Public"/> is the value of the <c>X-Gecko-Device-Key</c> header.
/// </summary>
public sealed record ColituGeckoDeviceKey(string Seed, string Public)
{
    private static readonly Regex SeedShape = new("^[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);
    private static readonly Regex PublicShape = new("^01[0-9a-f]{64}\\z", RegexOptions.CultureInvariant);

    /// <summary>The line <c>gecko-client -new-device-key</c> writes; null for anything else.</summary>
    public static ColituGeckoDeviceKey? Parse(string? json)
    {
        try
        {
            using var document = JsonDocument.Parse(json ?? "");
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("seed", out var seed) && seed.ValueKind == JsonValueKind.String
                && root.TryGetProperty("public", out var pub) && pub.ValueKind == JsonValueKind.String
                ? Checked(seed.GetString(), pub.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    internal static ColituGeckoDeviceKey? Checked(string? seed, string? pub) =>
        seed != null && pub != null && SeedShape.IsMatch(seed) && PublicShape.IsMatch(pub) ? new ColituGeckoDeviceKey(seed, pub) : null;

    public override string ToString() => "gecko device key (redacted)";
}

/// <summary>
/// What ColituGecko keeps between runs in a file of its own (DPAPI protected for this Windows user):
/// the device key and gecko-client's network memory. The key belongs to the account: signing out
/// drops it (<see cref="ForgetAccount"/>). The memory says nothing about an account and stays.
/// </summary>
internal sealed class ColituGeckoStore
{
    public static ColituGeckoStore Instance { get; } = new(() => ColituHardening.UserConfigPath("colitu-gecko.bin"));

    /// <summary>gecko-client gets this long to make a key; one that hangs must not hold the request.</summary>
    internal static readonly TimeSpan KeyWait = TimeSpan.FromSeconds(3);

    private sealed record Stored(string? Seed = null, string? Public = null, string? Memory = null);

    private readonly Func<string> _path;
    private readonly object _gate = new();
    private Stored? _stored;
    private int _account;

    internal ColituGeckoStore(Func<string> path) => _path = path;

    /// <summary>The account left this computer: whoever holds its Gecko configuration drops it.</summary>
    public event Action? AccountForgotten;

    /// <summary>Counts the accounts that left: an answer asked for under another number is not for this account.</summary>
    public int Account => Volatile.Read(ref _account);

    /// <summary>This computer's key; null when none was made yet or it cannot be opened any more.</summary>
    public ColituGeckoDeviceKey? DeviceKey
    {
        get
        {
            lock (_gate)
            {
                var stored = Read();
                return ColituGeckoDeviceKey.Checked(stored.Seed, stored.Public);
            }
        }
    }

    /// <summary>The stored key, or a new one from <paramref name="make"/> (called without the lock). Null: requests go without one.</summary>
    public ColituGeckoDeviceKey? DeviceKeyOr(Func<ColituGeckoDeviceKey?> make)
    {
        var account = Account;
        if (DeviceKey is { } held)
        {
            return held;
        }
        var made = make();
        lock (_gate)
        {
            if (account != Account)
            {
                return null;
            }
            // Another request made one meanwhile: that one counts.
            if (DeviceKey is { } other)
            {
                return other;
            }
            // A key that could not be stored would leave the next run with tickets bound to nothing.
            return made != null && Write(Read() with { Seed = made.Seed, Public = made.Public }) ? made : null;
        }
    }

    /// <summary>gecko-client's network memory as it gave it (a JSON object); null when there is none.</summary>
    public string? Memory
    {
        get
        {
            lock (_gate)
            {
                return Read().Memory;
            }
        }
        set
        {
            lock (_gate)
            {
                if (value?.Length > ColituGeckoRules.MaxMemoryChars || Read().Memory == value)
                {
                    return;
                }
                Write(Read() with { Memory = value });
            }
        }
    }

    /// <summary>Signed out, or another account signs in: its key goes, so the next account cannot be linked to it.</summary>
    public void ForgetAccount()
    {
        lock (_gate)
        {
            _account++;
            var stored = Read();
            if ((stored.Seed != null || stored.Public != null) && !Write(stored with { Seed = null, Public = null }))
            {
                // Not even an unwritable file may bring the key back.
                _stored = stored with { Seed = null, Public = null };
                try { File.Delete(_path()); } catch { }
            }
        }
        AccountForgotten?.Invoke();
    }

    private Stored Read()
    {
        if (_stored != null)
        {
            return _stored;
        }
        try
        {
            if (File.Exists(_path()))
            {
                var json = ProtectedData.Unprotect(File.ReadAllBytes(_path()), null, DataProtectionScope.CurrentUser);
                return _stored = JsonSerializer.Deserialize<Stored>(json) ?? new Stored();
            }
        }
        catch (Exception ex)
        {
            // Another Windows installation's file or a damaged one: a new key is made.
            Logging.SaveLog($"ColituGeckoStore.Read: {ex.GetType().Name}");
        }
        return _stored = new Stored();
    }

    private bool Write(Stored stored)
    {
        var temp = $"{_path()}.tmp";
        try
        {
            File.WriteAllBytes(temp, ProtectedData.Protect(JsonSerializer.SerializeToUtf8Bytes(stored), null, DataProtectionScope.CurrentUser));
            File.Move(temp, _path(), overwrite: true);
            _stored = stored;
            return true;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituGeckoStore.Write: {ex.GetType().Name}");
            try { File.Delete(temp); } catch { }
            return false;
        }
    }

    /// <summary>A new key from gecko-client (.NET has no Ed25519); null when it is missing, too old or hangs.</summary>
    public static ColituGeckoDeviceKey? MakeKey(string executable)
    {
        if (!File.Exists(executable))
        {
            return null;
        }
        try
        {
            using var process = new Process
            {
                StartInfo = new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = new UTF8Encoding(false),
                    WorkingDirectory = Path.GetDirectoryName(executable)!
                }
            };
            process.StartInfo.ArgumentList.Add("-new-device-key");
            process.Start();
            process.StandardInput.Close();
            process.BeginErrorReadLine();
            var line = process.StandardOutput.ReadLineAsync();
            var key = line.Wait(KeyWait) ? ColituGeckoDeviceKey.Parse(line.Result) : null;
            if (!process.WaitForExit(500))
            {
                process.Kill();
            }
            return key;
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituGeckoStore.MakeKey: {ex.GetType().Name}");
            return null;
        }
    }
}
