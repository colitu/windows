using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using ServiceLib.Handler.Builder;
using ServiceLib.Handler.Fmt;
using ServiceLib.Services.CoreConfig;
using ServiceLib.Handler.SysProxy;
using ServiceLib.Helper;

namespace v2rayN.Services;

public sealed partial class ColituVpnService
{
    // ── Cached connection settings (DPAPI protected: they carry credentials) ──
    private void SaveCachedConfig(string key, ColituVpnConfigResponse config)
    {
        try
        {
            var cache = ReadConfigCache();
            cache[key] = config;
            var json = JsonSerializer.SerializeToUtf8Bytes(cache, _jsonOptions);
            var protectedBytes = System.Security.Cryptography.ProtectedData.Protect(json, null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            var temp = ConfigCachePath() + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, ConfigCachePath(), overwrite: true);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.SaveCachedConfig", ex);
        }
    }

    private ColituVpnConfigResponse? LoadCachedConfig(string key)
    {
        var cache = ReadConfigCache();
        return cache.TryGetValue(key, out var config)
            && config.OfflineGraceUntil is { } grace && grace > DateTimeOffset.UtcNow
            && config.Candidates.Count > 0
            ? config
            : null;
    }

    /// <summary>
    /// "Best server" with the panel unreachable and nothing cached for it (from Russia the panel
    /// is sometimes unreachable for minutes): any server this account connected to before beats
    /// no connection at all. A server the user picked is never swapped for another one.
    /// </summary>
    private ColituVpnConfigResponse? LoadAnyCachedConfig(IReadOnlyCollection<string>? exclude = null)
    {
        var prefix = $"{ColituAuthService.Instance.CurrentUser?.Id ?? "-"}|";
        return ReadConfigCache()
            .Where(item => item.Key.StartsWith(prefix, StringComparison.Ordinal))
            .Select(item => LoadCachedConfig(item.Key))
            // A multihop route is a choice of its own, never what "best server" falls back to;
            // a server that failed during this connect is not tried again from the cache.
            .FirstOrDefault(config => config != null && config.Server?.IsMultihop != true
                && (exclude == null || config.ServerId == null || !exclude.Contains(config.ServerId, StringComparer.OrdinalIgnoreCase)));
    }

    private Dictionary<string, ColituVpnConfigResponse> ReadConfigCache()
    {
        try
        {
            if (!File.Exists(ConfigCachePath())) return [];
            var bytes = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(ConfigCachePath()), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return JsonSerializer.Deserialize<Dictionary<string, ColituVpnConfigResponse>>(bytes, _jsonOptions) ?? [];
        }
        catch
        {
            return [];
        }
    }

    private static string ConfigCachePath() => ColituHardening.UserConfigPath("colitu-config-cache.bin");

    /// <summary>Drops the cached connection settings (they carry the account's server credentials).</summary>
    internal static void DeleteConfigCache()
    {
        try
        {
            if (File.Exists(ConfigCachePath())) File.Delete(ConfigCachePath());
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>The cache shared by every Windows user before 2.4.1; only an offline fallback, so it is dropped.</summary>
    private static void DeleteLegacyConfigCache()
    {
        try
        {
            var legacy = Utils.GetConfigPath("colitu-config-cache.bin");
            if (File.Exists(legacy)) File.Delete(legacy);
        }
        catch
        {
            // Best effort.
        }
    }

    internal static bool IsPlanError(ColituApiException ex) => ex.ErrorCode is "ENTITLEMENT_INACTIVE" or "ENTITLEMENT_EXPIRED";

    /// <summary>The plan's device limit paused this computer: no connecting (and no auto-connect) until the user decides.</summary>
    public ColituDeviceOverLimit? DevicePaused
    {
        get => ColituAuthService.Instance.DevicePaused;
        private set => ColituAuthService.Instance.DevicePaused = value;
    }

    internal static ColituDeviceOverLimit? FindDevicePaused(Exception? ex) => ex switch
    {
        null => null,
        ColituApiException { ErrorCode: "DEVICE_OVER_LIMIT" } api => api.OverLimit ?? new ColituDeviceOverLimit(),
        ColituDevicePausedException paused => paused.Info,
        _ => FindDevicePaused(ex.InnerException)
    };

    private static bool IsDevicePaused(Exception ex) => FindDevicePaused(ex) != null;

    /// <summary>
    /// The paused screen: the kill switch must not hold the internet closed while nothing can connect.
    /// </summary>
    public async Task EnterDevicePausedAsync()
    {
        _userDisconnected = true;
        if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting || KillSwitchEngaged)
        {
            await DisconnectAsync();
        }
        await ReleaseKillSwitchAsync("device paused");
    }

    internal static bool IsNetworkFailure(Exception ex)
    {
        return ex switch
        {
            HttpRequestException or TaskCanceledException or TimeoutException => true,
            ColituApiException api => (int)api.StatusCode >= 500 || api.ErrorCode is "REFRESH_FAILED",
            _ => ex.InnerException != null && IsNetworkFailure(ex.InnerException)
        };
    }
}
