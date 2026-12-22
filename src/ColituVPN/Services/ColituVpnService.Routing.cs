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

public partial class ColituVpnService
{
    /// <summary>
    /// TUN mode, either chosen or forced because the system proxy can't reach the user's apps
    /// (see <see cref="ProxyModeUnusable"/>).
    /// </summary>
    private bool EffectiveTunMode => Preferences.IsTunMode || ColituHardening.ElevatedAsAnotherUser;

    /// <summary>
    /// A standard account approves the UAC prompt with an administrator's password, so the app
    /// runs as that administrator: the system proxy would be set for the administrator, and the
    /// signed-in user's browsers would go out unprotected while the app says "connected". Only
    /// TUN mode (which covers the whole computer) protects them then.
    /// </summary>
    private bool ProxyModeUnusable()
    {
        if (!ColituHardening.ElevatedAsAnotherUser)
        {
            return false;
        }
        if (!_proxyModeWarned && !Preferences.IsTunMode)
        {
            _proxyModeWarned = true;
            LogConnection("Running as another Windows account than the signed-in user: using TUN mode instead of the system proxy");
            Notice?.Invoke("warn.proxyOtherUser");
        }
        return true;
    }

    private async Task PrepareConnectionModeAsync(string? serverCountry)
    {
        EnsureAdministratorForVpn();
        var preferences = _session.Preferences.Normalize();
        await ApplyRuntimePreferencesAsync(preferences);
        await EnsureColituRoutingAsync(preferences, serverCountry);

        if (!_config.TunModeItem.EnableTun && _config.SystemProxyItem.SysProxyType != ESysProxyType.ForcedChange)
        {
            _restoreSysProxyType ??= _config.SystemProxyItem.SysProxyType;
            _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedChange;
            if (_config.SystemProxyItem.SystemProxyAdvancedProtocol.IsNullOrEmpty())
            {
                _config.SystemProxyItem.SystemProxyAdvancedProtocol = string.Empty;
            }
            await ConfigHandler.SaveConfig(_config);
            LogConnection($"System proxy mode forced for Colitu connection. Previous={_restoreSysProxyType}");
        }
    }

    // The local network stays outside the tunnel unless the kill switch is told to block it.
    internal static bool LocalNetworkBypassed(ColituVpnPreferences preferences) =>
        !(preferences.KillSwitchEnabled && !preferences.KillSwitchAllowLan);

    // Same ranges the kill switch lets through (private, link-local, multicast, broadcast).
    internal static List<string> LocalNetworkRouteExclusions() =>
        [.. ColituKillSwitch.LocalNetworks.Select(net => $"{net.Address}/{net.Prefix}")];

    private protected virtual async Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences)
    {
        preferences = preferences.Normalize();
        var tun = preferences.IsTunMode || ProxyModeUnusable();
        _config.TunModeItem.EnableTun = tun;
        _config.TunModeItem.AutoRoute = tun;
        // With the kill switch on, its WFP filters stop DNS and other traffic leaving outside the
        // tunnel, and sing-box's strict route would add a second, conflicting set of rules. Without
        // it, strict route is what keeps Windows from also asking the network adapter's DNS server.
        _config.TunModeItem.StrictRoute = tun && !preferences.KillSwitchEnabled;
        // The local network (printers, NAS, casting, the router page) is never routed into the
        // adapter: a routing rule alone left it captured by the TUN, so it hung. Kept in only when
        // the kill switch is told to block the local network (its WFP filters then block it).
        _config.TunModeItem.RouteExcludeAddress = tun && LocalNetworkBypassed(preferences)
            ? LocalNetworkRouteExclusions()
            : null;
        // sing-box runs the TUN adapter for every transport and hands Xray's connections to Xray
        // (as on Linux). Xray's own TUN sets no DNS server on its adapter, so Windows kept asking
        // the network adapter's resolver: the internet provider saw every name without the kill
        // switch, and with it (port 53 blocked outside the tunnel) names did not resolve at all.
        _config.TunModeItem.EnableLegacyProtect = true;

        if (_config.Inbound.Count > 0)
        {
            // The domain/geosite rules need the sniffed name; in TUN mode it is used for routing
            // only, so the connection keeps the address the app resolved and the IP rules
            // (Russian addresses direct, ad-block 0.0.0.0) still see it.
            var inbound = _config.Inbound.First();
            inbound.SniffingEnabled = tun || preferences.DnsLeakProtectionEnabled || inbound.SniffingEnabled;
            inbound.RouteOnly = tun;
        }

        // Ad blocking: lookups go to Colitu's AdGuard Home servers (DoH through the tunnel), which
        // answer 0.0.0.0 for ad and tracker domains. In TUN mode that already stops the apps; in
        // proxy mode the browser hands the domain to the core, so the core resolves it first
        // (IPIfNonMatch) and the 0.0.0.0 rule in BuildColituRoutingRules drops the connection.
        // IPIfNonMatch is also what sends a domain the Russian rules do not name out directly
        // when its address is in Russia (as on iOS and Android).
        _config.SimpleDNSItem ??= new SimpleDNSItem();
        _config.SimpleDNSItem.RemoteDNS = AdBlockActive(preferences)
            ? string.Join(",", ColituAdBlockDohServers)
            : Global.DomainRemoteDNSAddress.First();
        // A lookup that times out answers from the expired cache instead of failing the page.
        _config.SimpleDNSItem.ServeStale = true;
        _config.RoutingBasicItem.DomainStrategy = RoutingDomainStrategy(tun);
        _config.CoreTypeItem = CoreTypes(ColituSplitTunnel.NeedsSingBox(preferences, tun));

        await ConfigHandler.SaveConfig(_config);
    }

    /// <summary>
    /// Which core runs which transport. Hysteria2 always runs on sing-box (Xray does not speak it).
    /// Split tunnelling by app in TUN mode needs sing-box for every transport: only sing-box can tell
    /// which program sent a packet into the TUN adapter on Windows.
    /// </summary>
    internal static List<CoreTypeItem> CoreTypes(bool singBoxForAll)
    {
        var types = new List<CoreTypeItem> { new() { ConfigType = EConfigType.Hysteria2, CoreType = ECoreType.sing_box } };
        if (singBoxForAll)
        {
            // SOCKS: the ColituGecko profile (a SOCKS outbound to gecko-client).
            foreach (var type in new[] { EConfigType.VLESS, EConfigType.Trojan, EConfigType.Shadowsocks, EConfigType.SOCKS })
            {
                types.Add(new CoreTypeItem { ConfigType = type, CoreType = ECoreType.sing_box });
            }
        }
        return types;
    }

    /// <summary>
    /// TUN mode: apps resolve names themselves (through the tunnel's DNS) and the core receives
    /// addresses, so routing needs no lookup of its own. With IPIfNonMatch the core first asked
    /// its DoH resolver about every new domain, and one hanging DoH connection stalled every
    /// connection until the watchdog tore the tunnel down. Proxy mode keeps IPIfNonMatch: there
    /// the browser hands over bare domains, and ad blocking and Russian addresses need the lookup.
    /// </summary>
    internal static string RoutingDomainStrategy(bool tun) => tun ? Global.AsIs : Global.IPIfNonMatch;

    /// <summary>
    /// Colitu's ad-blocking DNS servers, tried in order (<see cref="ColituAdBlock"/>): the panel's
    /// list from the bootstrap, else the one embedded by the build. None: the switch is hidden.
    /// </summary>
    internal static string[] ColituAdBlockDohServers => ColituAdBlock.Servers;

    internal static bool AdBlockAvailable => ColituAdBlock.Available;

    /// <summary>The core resolves through the ad-blocking servers: switched on, a list, and not paused because they stopped answering.</summary>
    internal static bool AdBlockActive(ColituVpnPreferences preferences) =>
        preferences.AdBlockEnabled && AdBlockAvailable && !ColituAdBlock.Health.Paused;

    /// <summary>Ad blocking is on but paused: its servers stopped answering and normal DNS is in use.</summary>
    public static bool AdBlockPaused(ColituVpnPreferences preferences) =>
        preferences.AdBlockEnabled && AdBlockAvailable && ColituAdBlock.Health.Paused;

    internal static string[] ParseAdBlockDohServers(string? value) => ColituAdBlock.Parse(value);

    /// <summary>Whether a node (by its probe host) runs one of <see cref="ColituAdBlockDohServers"/>; the server list tags it.</summary>
    internal static bool HostsAdBlockDns(string? host) =>
        !string.IsNullOrWhiteSpace(host)
        && ColituAdBlockDohServers.Any(url => string.Equals(new Uri(url).Host, host.Trim(), StringComparison.OrdinalIgnoreCase));

    private async Task EnsureColituRoutingAsync(ColituVpnPreferences preferences, string? serverCountry)
    {
        preferences = preferences.Normalize();
        await ConfigHandler.InitBuiltinRouting(_config);
        var items = await AppManager.Instance.RoutingItems() ?? [];
        var activeRouting = items.FirstOrDefault(item => item.IsActive);
        var routing = items.FirstOrDefault(item => string.Equals(item.Remarks, ColituRoutingRemarks, StringComparison.OrdinalIgnoreCase));
        var rules = BuildColituRoutingRules(preferences, serverCountry, EffectiveTunMode);

        routing ??= new RoutingItem
        {
            Id = Guid.NewGuid().ToString("N"),
            Remarks = ColituRoutingRemarks,
            Url = string.Empty,
            Sort = items.Count + 1,
            Enabled = true
        };

        routing.RuleSet = JsonSerializer.Serialize(rules, _jsonOptions);
        routing.RuleNum = rules.Count;
        routing.DomainStrategy = _config.RoutingBasicItem.DomainStrategy;
        routing.DomainStrategy4Singbox = _config.RoutingBasicItem.DomainStrategy4Singbox;
        await SQLiteHelper.Instance.ReplaceAsync(routing);

        if (activeRouting != null
            && activeRouting.Id != routing.Id
            && _session.Preferences.PreviousRoutingId.IsNullOrEmpty())
        {
            lock (_sessionGate)
            {
                _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = activeRouting.Id } };
            }
            SaveState();
        }

        await ConfigHandler.SetDefaultRouting(_config, routing);
        _routingServerCountry = serverCountry;
        LogConnection(preferences.PrivacyModeEnabled
            ? "Routing profile applied: DNS protection, privacy mode (everything but Russian sites through the tunnel), Russian sites direct"
            : "Routing profile applied: DNS protection, Russian sites direct");
    }

    /// <summary>
    /// Russian destinations ALWAYS leave directly from the device, never through the tunnel (owner
    /// decision 2026-11-20): in every mode, for every server (also one in Russia), whatever the
    /// settings. Privacy mode only governs the rest of the traffic. The nodes refuse Russian
    /// destinations as well.
    /// </summary>
    internal static bool RussianSitesDirect() => true;

    /// <summary>Domain matchers of the Russian direct rule: the geosite list plus the suffixes the nodes refuse too.</summary>
    internal static readonly string[] RussianDirectDomains =
    [
        "geosite:category-ru",
        "domain:ru", "domain:su", "domain:xn--p1ai", "domain:xn--d1acj3b", "domain:xn--80asehdb",
        "domain:moscow", "domain:tatar",
        "domain:vk.com", "domain:vk.me", "domain:vkontakte.com", "domain:userapi.com", "domain:vk-cdn.net",
        "domain:vkuser.net", "domain:mycdn.me",
        "domain:yandex.com", "domain:yandex.net", "domain:yastatic.net", "domain:yandex.by", "domain:yandex.kz",
        "domain:ya.cc", "domain:ok.me", "domain:odnoklassniki.com", "domain:tinkoff.com", "domain:tbank.com",
    ];

    /// <param name="tun">TUN mode (app rules only apply there); the preference when not given.</param>
    internal static List<RulesItem> BuildColituRoutingRules(ColituVpnPreferences preferences, string? serverCountry = null, bool? tun = null)
    {
        preferences = preferences.Normalize();
        var ruDirect = RussianSitesDirect();
        var (splitRules, splitRest) = ColituSplitTunnel.BuildRules(preferences, tun ?? preferences.IsTunMode);
        var rules = new List<RulesItem>();

        rules.Add(new RulesItem
        {
            Id = "colitu-dns-protection",
            Remarks = "DNS leak protection",
            OutboundTag = Global.ProxyTag,
            Port = "53",
            Network = "tcp,udp",
            Enabled = preferences.DnsLeakProtectionEnabled
        });

        rules.Add(new RulesItem
        {
            Id = "colitu-ad-block",
            Remarks = "Ad blocking: domains Colitu DNS answers with 0.0.0.0",
            OutboundTag = Global.BlockTag,
            Ip = ["0.0.0.0/32", "::/128"],
            Enabled = AdBlockActive(preferences)
        });

        // The local network (printers, NAS, another PC, the router page) never goes to the server,
        // which cannot reach it: in TUN mode the adapter took it and the connection hung. After the
        // DNS rule, so a resolver on the LAN still gets no names. Off only when the kill switch is
        // told to block the local network.
        rules.Add(new RulesItem
        {
            Id = LanDirectRuleId,
            Remarks = "Local network direct",
            OutboundTag = Global.DirectTag,
            Ip = ["geoip:private"],
            Enabled = LocalNetworkBypassed(preferences)
        });

        // Russian destinations ALWAYS go out directly, as on iOS and Android: banks, Gosuslugi,
        // Wildberries, ... refuse connections from a foreign IP, and the nodes refuse them too. In
        // every mode, for every server, and ahead of the user's split-tunnel lists and every proxy rule.
        // Xray reads these from bin\xray\geo*.dat (XRAY_LOCATION_ASSET, CoreInfoManager), sing-box
        // from bin\srss\*.srs.
        rules.Add(new RulesItem
        {
            Id = "colitu-ru-direct-domain",
            Remarks = "Russian sites direct",
            OutboundTag = Global.DirectTag,
            Domain = [.. RussianDirectDomains],
            Enabled = ruDirect
        });

        rules.Add(new RulesItem
        {
            Id = "colitu-ru-direct-ip",
            Remarks = "Russian IPs direct",
            OutboundTag = Global.DirectTag,
            Ip = ["geoip:ru"],
            Enabled = ruDirect
        });

        // The user's split-tunnel lists: an app or site the user asked to keep in (or out of) the
        // tunnel is decided by the user's choice, except Russian destinations (above).
        rules.AddRange(splitRules);

        if (splitRest != null)
        {
            // "Only selected apps and sites use the VPN": everything else goes direct. Last, so it
            // is also the final rule sing-box reads to resolve names directly.
            rules.Add(splitRest);
        }

        return rules;
    }
}
