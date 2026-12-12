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

public sealed class ColituVpnService : IColituKillSwitchControl
{
    public static ColituVpnService Instance { get; } = new();

    private const string ColituSubId = "colitu-api";
    private const string ColituRoutingRemarks = "Colitu VPN Protection";
    internal const string LanDirectRuleId = "colitu-lan-direct";
    private readonly ColituApiClient _api = ColituApiClient.Instance;
    private readonly Config _config = AppManager.Instance.Config;
    private readonly JsonSerializerOptions _jsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private bool _coreReady;
    private ColituVpnSession _session = new();
    private ESysProxyType? _restoreSysProxyType;
    private string? _lastCoreMessage;
    private volatile bool _credentialsRefused;

    private List<ColituVpnServer> _lastServers = [];
    // TUN ping rule (ColituPingRoute): this exe when only administrators can change it, and the
    // resolved probe addresses of the server list, refreshed at every connect.
    private readonly Lazy<string?> _pingRouteAppPath = new(ColituPingRoute.TrustedAppPath);
    // Kept on disk (admin-only data folder): an automatic connect right after start has no server
    // list yet, and its first config still gets the rule.
    private IReadOnlyList<IPAddress> _pingRouteTargets = ColituPingRoute.LoadTargets(PingTargetsPath());
    private Timer? _watchdog;
    /// <summary>When the last traffic and DNS checks of this session ran (Environment.TickCount64).</summary>
    private long _lastTrafficCheckAt;
    private long _lastDnsCheckAt;
    /// <summary>The last automatic transport switch after a mid-session Hysteria2 stall.</summary>
    private DateTimeOffset? _lastTransportSwitch;
    private volatile bool _autoReconnecting;
    private int _autoReconnectBusy;
    private bool _proxyModeWarned;
    /// <summary>Status saved by the previous run, before this run overwrote the state file.</summary>
    private ColituVpnStatus _previousRunStatus;
    private readonly object _stateLock = new();
    private bool _userDisconnected;
    /// <summary>Whether the core running now was built with sing-box strict route (TUN only).</summary>
    private bool _coreStrictRoute;
    /// <summary>A kill-switch-off release waits for a strict-route restart that could not run yet.</summary>
    private int _strictReleaseRetryRunning;
    private CancellationTokenSource? _connectCts;
    private bool _otherVpnWarned;
    /// <summary>
    /// Adaptive Connect memory per network: last-good server and transport, stalled transports,
    /// penalized servers (all expire). Saved with the state; written by the watchdog (thread pool)
    /// and read while the UI connects.
    /// </summary>
    private readonly ColituAdaptiveMemory _adaptive = new();
    /// <summary>Last ping of each server (failed ones too), with the network it was taken on.</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ColituPingSample> _pings = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>AC4 honest list: unreachable servers (VPN-off rounds) and the ping a row shows.</summary>
    private readonly ColituReachability _reachability = new();
    /// <summary>AC4: the last decision model from the panel (6 h, stale one kept offline).</summary>
    private readonly ColituLmModelStore _lmModel = new(Utils.GetConfigPath("colitu-ac-model.json"));
    /// <summary>AC4: this device's outcomes per (network hash, server, protocol); never leaves the device.</summary>
    private readonly ColituLmHistory _lmHistory = new(Utils.GetConfigPath("colitu-lm-history.json"));
    /// <summary>AC4 exploration seed: a new one per automatic connect, so the list shows what the connect will use.</summary>
    private uint _lmSeed = ColituLm.RandomSeed();
    /// <summary>AC4: the protocol the decision chose for its server (tried first there); null for none.</summary>
    private (string ServerId, string Protocol)? _lmLead;
    /// <summary>Engine of the last automatic order: "ac4" or "ac3".</summary>
    private string _lastOrderEngine = ColituLm.EngineAc3;
    /// <summary>AC4 whitelist mode (mobile operator whitelist detected).</summary>
    private volatile bool _whitelistMode;
    private int _whitelistChecking;
    private long _whitelistCheckedAt;
    private System.Threading.Timer? _whitelistTimer;
    /// <summary>Connects that failed in a row (offline ones too): two start a whitelist check.</summary>
    private int _connectFailuresInRow;
    /// <summary>Servers that failed in connects on this network: three in two countries start a whitelist check (T1).</summary>
    private readonly ColituWhitelistLedger _whitelistLedger = new();
    /// <summary>Network key of the current connect / tunnel: stall marks and penalties are filed under it.</summary>
    private string _networkKey = ColituAdaptiveConnect.NetworkKey("other", null);
    private string? _linkKind;
    private long _linkKindAt;
    /// <summary>The spare path the next core config gets behind the primary; null for none.</summary>
    private volatile ColituSparePlan? _sparePlan;
    /// <summary>Automatic mode: the next ranked server's transports, fetched next to the primary's settings.</summary>
    private ColituSpareServer? _spareServer;
    // CSL alpha (ColituCsl): the current connect's server settings, why it fell back (kept until the
    // next connect), the next core start's plan, what the running config got, the running csl-client.
    private ColituCslConfig? _cslConfig;
    private bool _cslMultihop;
    private volatile string? _cslFailure;
    private volatile ColituCslPlan? _cslPlan;
    private volatile ColituCslApplied? _cslApplied;
    private volatile ColituCslRun? _cslRun;
    // ColituGecko: the panel's last answer (memory only; the configuration is a secret), the request in
    // flight, why the Gecko-only core failed, the next core start's plan, whether the running config got
    // it, the running gecko-client, and when need_config last fetched a new configuration.
    private volatile ColituGeckoConfigResult? _geckoConfig;
    private volatile Task<ColituGeckoConfigResult>? _geckoFetch;
    private volatile string? _geckoFailure;
    private volatile ColituGeckoPlan? _geckoPlan;
    private volatile bool _geckoApplied;
    /// <summary>A config that runs the TUN adapter got gecko-client's direct rules (required in TUN mode).</summary>
    private volatile bool _geckoDirectRule;
    private volatile ColituGeckoRun? _geckoRun;
    private long _geckoRefreshedAt;
    private int _geckoRefreshing;
    private int _geckoOfferChecked;
    /// <summary>This connect runs (or ran) the Gecko-only profile; the next core start of that profile gets gecko-client.</summary>
    private volatile bool _geckoOnly;
    /// <summary>The Gecko step ran in this connect (it is tried once per connect).</summary>
    private bool _geckoTriedThisConnect;
    private readonly ColituGeckoCooldown _geckoCooldown = new();
    /// <summary>The running core's loopback check inbound that reaches the primary only; null without a spare.</summary>
    private volatile ColituVerifyInbound? _verifyInbound;
    /// <summary>The running core's second check inbound, to the spare alone; null without a spare.</summary>
    private volatile ColituVerifyInbound? _spareVerifyInbound;
    /// <summary>The tunnel as a whole (<see cref="ColituWarmSpare.CheckInboundTag"/>), set at every core start.</summary>
    private volatile ColituVerifyInbound? _checkInbound;
    /// <summary>The profile whose config gets the check inbound (not the TUN front of an Xray tunnel).</summary>
    private volatile string? _checkIndexId;
    /// <summary>Adaptive Connect 2.0 mid-session watcher (every transport; spare-aware).</summary>
    private readonly ColituTunnelWatch _watch = new();
    // Transports that keep dropping right after they connect on this network (DPI freezes).
    private readonly ColituFlapGuard _flaps = new();
    private readonly ColituSpareHealth _spareHealth = new();
    private long _lastSpareProbeAt;
    /// <summary>A replacement for a dead spare, waiting for a quiet moment to reload the core.</summary>
    private ColituSparePlan? _pendingSpare;
    /// <summary>When the pending spare swap was first held back (0: not held back); reset by a swap or a new spare target.</summary>
    private long _spareSwapDeferredSince;
    private string? _spareSwapDeferKey;
    /// <summary>Bytes on the physical adapter, sampled every watchdog second (for "the tunnel is quiet").</summary>
    private readonly Queue<(long Tick, long Bytes)> _trafficSamples = new();
    /// <summary>The primary server's transports of the current connect (the same-server spare picks from them).</summary>
    private List<(ColituConfigCandidate Candidate, ProfileItem Profile)> _currentProfiles = [];
    /// <summary>Transports that failed during the current connect (they go last when marks are ignored).</summary>
    private readonly HashSet<string> _failedThisConnect = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The last settings fetch of this connect failed on every API base at the network level (the cached settings, if any, were used).</summary>
    private volatile bool _apiUnreachable;
    /// <summary>The stall marks covered (almost) every transport in this round and are ignored.</summary>
    private bool _marksIgnored;
    /// <summary>
    /// This round's latency probe found no TCP transport of the server answering while the internet
    /// works outside the tunnel: a server outage. Its failed transports get no stall mark (once the
    /// outage ended, the marks put the worst transport first, for 6 h once it carried traffic).
    /// </summary>
    private bool _serverOutageThisRound;
    /// <summary>
    /// This round's TLS probes (TLS-PROBE-SPEC §2) were reset on two distinct ports: the network blocks the
    /// server's address. Every transport of it is skipped, none gets a stall mark.
    /// </summary>
    private bool _ipBlockedThisRound;
    /// <summary>
    /// AC3 hinted start (no round probe): the ip_blocked TLS probes running next to the first transport attempt;
    /// null once used, or on the probed path.
    /// </summary>
    private ColituTlsGate? _tlsGate;
    /// <summary>A measurement run (panel targets, VPN off) is under way.</summary>
    private int _measuring;
    /// <summary>This round's TCP connect times per endpoint (<see cref="ColituTransportOrder.EndpointKey"/>; -1: no answer); empty when not measured.</summary>
    private Dictionary<string, int> _roundLatency = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A manual server where every transport failed: the error offers "Try the fastest server".</summary>
    public bool OfferFastestServer { get; private set; }
    /// <summary>
    /// Environment.TickCount64 of the first missed watcher round of the current outage; 0 none, -1 already
    /// reported as detection_ms.
    /// </summary>
    private long _firstMissTick;
    /// <summary>The detection time (ms) the watcher reported for the current outage; null when none.</summary>
    private int? _lastDetectMs;
    // Context of the open recovery and of the current connect attempt, for the Adaptive Connect events.
    private string? _recNode;
    private string? _recProtocol;
    private string _recReason = "other";
    private int? _recDetectMs;
    private string? _lastDropReason;
    private string? _pendingDropReason;
    private string? _attemptNodeId;
    private string? _attemptProtocol;
    /// <summary>uTLS fingerprint of the transport being tried (FP-SPEC); null for a transport without one.</summary>
    private string? _attemptFingerprint;
    /// <summary>The transport that carried traffic and its fingerprint, for the connect event.</summary>
    private (string Protocol, string? Fingerprint)? _activeFingerprint;
    private bool _attemptAutomatic;
    /// <summary>Learned uTLS fingerprint per network (FP-SPEC §3), kept in the app state.</summary>
    private readonly ColituFpMemory _fpMemory = new();
    /// <summary>Fingerprint retries of this connect, all servers together (FP-SPEC §5: at most 2).</summary>
    private int _fpRetriesThisConnect;
    /// <summary>This round's TLS probe results (FP-SPEC §5 asks them whether a failure is the uTLS hello).</summary>
    private List<ColituTlsResult> _roundTls = [];
    private string? _fpDeviceId;
    /// <summary>What ordered the server of the current automatic connect: "ac4", "ac3" or "panel"; null for a manual connect.</summary>
    private string? _attemptEngine;
    private bool _connectFallback;
    /// <summary>Health checks in a row that carried no traffic through the tunnel.</summary>
    private int _failedChecks;
    /// <summary>DNS checks in a row the tunnel's resolver did not answer.</summary>
    private int _failedDnsChecks;
    /// <summary>The tunnel's resolver answered once this session, so a silence means it hangs (not that the check can't work).</summary>
    private bool _dnsCheckWorks;
    private Timer? _networkChangeDebounce;
    /// <summary><see cref="ColituNetwork.PhysicalNetworkFingerprint"/> when the tunnel was last verified.</summary>
    private volatile string? _verifiedNetwork;
    /// <summary>"No internet" was shown for the current outage; not repeated every check.</summary>
    private bool _offlineNoticeShown;
    /// <summary>Path checks in a row that found no internet at all.</summary>
    private int _offlineVerdicts;
    /// <summary>"Waiting for the network" was logged for the current outage.</summary>
    private bool _waitingForNetwork;
    /// <summary>DNS recoveries (a restart, then a reconnect) in the current 10-minute window.</summary>
    private int _dnsRecoveries;
    private DateTimeOffset _dnsRecoveryWindowStart;
    private string? _activeTransport;
    /// <summary>Names and addresses of the current VPN server; the only hosts kept readable in core log lines.</summary>
    // Replaced, never changed in place: core output threads read it while a connect adds to it.
    private volatile HashSet<string> _serverHosts = new(StringComparer.OrdinalIgnoreCase);
    private int _watchdogBusy;

    /// <summary>The transport the current tunnel runs on (hysteria2, vless-reality, …); for support diagnostics.</summary>
    public string? ConnectedProtocol => Status == ColituVpnStatus.Connected ? _activeTransport : null;

    private ColituVpnService()
    {
        _hold = new ColituKillSwitchHold(this);
        ColituInsights.Instance.Touch();
        // The API path order: RU relays earlier in Russia, the whitelist relay first in whitelist mode.
        ColituEndpointList.RouteContextProvider = () => new ColituRouteContext(_session.ClientCountry, _whitelistMode);
        LoadState();
        // The warm spare goes into the generated core config before the core starts.
        CoreConfigHandler.ClientConfigPostProcessor = PostProcessConfig;
        DeleteLegacyConfigCache();
        StartWatchdog();
        // Instantly, not at the next watchdog tick.
        CoreManager.Instance.CoreExited += OnCoreExited;
        ColituCsl.Instance.Exited += OnCslExited;
        ColituGecko.Instance.Exited += OnGeckoExited;
        ColituGecko.Instance.NeedConfig += OnGeckoNeedConfig;
        ColituGecko.Instance.FloorChanged += OnGeckoFloorChanged;
    }

    public event Action<ColituVpnStatus>? StatusChanged;

    public ColituVpnStatus Status { get; private set; } = ColituVpnStatus.Disconnected;
    /// <summary>The location the user chose; null means "best server".</summary>
    public ColituVpnServer? SelectedServer { get; private set; }
    public string? LastError { get; private set; }
    public DateTimeOffset? ConnectedAt { get; private set; }
    public ColituVpnPreferences Preferences => _session.Preferences.Normalize();

    /// <summary>
    /// Raised with a localization key for events the user should hear about even
    /// when they did not trigger them (automatic reconnects, dropped tunnels).
    /// </summary>
    public event Action<string>? Notice;

    /// <summary>The node the tunnel actually runs through (the panel may pick or fall back).</summary>
    public ColituVpnServer? ConnectedServer { get; private set; }

    /// <summary>Country of the server the current routing profile was built for (decides the Russian-sites rule).</summary>
    private string? _routingServerCountry;

    /// <summary>"Best server": the panel chooses the recommended node.</summary>
    public bool IsAutoSelection => SelectedServer == null
        && (_session.SelectedServerId.IsNullOrEmpty() || string.Equals(_session.SelectionMode, ColituServerSelectionModes.Best, StringComparison.OrdinalIgnoreCase));

    /// <summary>The user picked the virtual "Beyaz Liste" row of <see cref="SavedServerId"/>: connect with vless-ws only.</summary>
    public bool WhitelistSelected => !IsAutoSelection && _session.SelectedWhitelist;

    public string? SavedServerId => IsAutoSelection ? null : SelectedServer?.Id ?? _session.SelectedServerId;

    // ── Simple / Advanced mode ─────────────────────────────────────────────
    /// <summary>Advanced mode: the expert settings are shown. Hidden settings keep their values and keep working.</summary>
    public bool AdvancedMode => Preferences.AdvancedMode;

    /// <summary>
    /// Simple mode only shows this as one line on the home screen: an expert setting changes what
    /// the connection does (split tunnelling, a rotating exit, a multihop route, or the kill switch
    /// holding the internet closed).
    /// </summary>
    public bool AdvancedSettingsActive => AdvancedSettingsOn(Preferences, EffectiveTunMode, RotationActive,
        SelectedServer is { IsMultihop: true }, KillSwitchEngaged && Status != ColituVpnStatus.Connected);

    /// <summary>
    /// The kill switch is on by default on desktop, so it only counts while it holds the internet
    /// closed; split tunnelling, a rotating exit and a chosen multihop route always count.
    /// </summary>
    internal static bool AdvancedSettingsOn(ColituVpnPreferences preferences, bool tun, bool rotation, bool multihopSelected, bool killSwitchHolding) =>
        ColituSplitTunnel.IsActive(preferences, tun) || rotation || multihopSelected || killSwitchHolding;

    /// <summary>Order of the Locations list (<see cref="ColituLocationSort"/>); kept with the other preferences.</summary>
    public string LocationSort => ColituLocationSort.Normalize(Preferences.LocationSort);

    public void SetLocationSort(string mode)
    {
        mode = ColituLocationSort.Normalize(mode);
        if (mode == Preferences.LocationSort)
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { LocationSort = mode } };
        SaveState();
    }

    /// <summary>Starred servers, newest first (<see cref="ColituServerPicks"/>); kept with the other preferences.</summary>
    public IReadOnlyList<string> FavoriteServerIds => Preferences.FavoriteServerIds ?? [];

    /// <summary>The last three servers connected to, newest first.</summary>
    public IReadOnlyList<string> RecentServerIds => Preferences.RecentServerIds ?? [];

    /// <summary>Stars or unstars a server; true when it is a favourite now.</summary>
    public bool ToggleFavoriteServer(string id)
    {
        var favorites = ColituServerPicks.ToggleFavorite(FavoriteServerIds, id, out var added);
        _session = _session with { Preferences = _session.Preferences with { FavoriteServerIds = favorites } };
        SaveState();
        return added;
    }

    /// <summary>Remembers a server the tunnel came up on (saved only when the list changes).</summary>
    public void RememberRecentServer(string? id)
    {
        var recent = ColituServerPicks.AddRecent(RecentServerIds, id);
        if (recent.SequenceEqual(RecentServerIds, StringComparer.OrdinalIgnoreCase))
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { RecentServerIds = recent } };
        SaveState();
    }

    /// <summary>The connection method picked on the home screen ("" = automatic); the next connect tries it first.</summary>
    public string PreferredTransport => Preferences.PreferredTransport;

    public void SetPreferredTransport(string? protocol)
    {
        var normalized = ColituTransportChoice.Normalize(protocol);
        if (normalized == Preferences.PreferredTransport)
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { PreferredTransport = normalized } };
        SaveState();
        LogConnection($"Connection method picked by the user: {(normalized.Length == 0 ? "automatic" : normalized)}");
    }

    /// <summary>Remembers that a tunnel came up on this install (the home invite card may show from now on). Never reset.</summary>
    public void SetInviteCardEligible()
    {
        if (Preferences.InviteCardEligible)
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { InviteCardEligible = true } };
        SaveState();
    }

    /// <summary>Remembers (or forgets, with null) the end of the last Premium seen; only the preference is saved.</summary>
    public void SetPremiumSeenUntil(string? until)
    {
        if (Preferences.PremiumSeenUntil == until)
        {
            return;
        }
        _session = _session with { Preferences = _session.Preferences with { PremiumSeenUntil = until } };
        SaveState();
    }

    /// <summary>The user closed the home invite card: hide it for ColituReferral.CardDismissDays days.</summary>
    public void DismissInviteCard(DateTimeOffset at)
    {
        _session = _session with
        {
            Preferences = _session.Preferences with { InviteCardDismissedAt = at.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture) }
        };
        SaveState();
    }

    /// <summary>
    /// Switches between Simple and Advanced mode: only what the screens show changes (no reconnect).
    /// Going Simple with a multihop route picked, the next connect uses the automatic choice; a live
    /// connection is not touched.
    /// </summary>
    public void SetAdvancedMode(bool advanced)
    {
        _session = _session with { Preferences = _session.Preferences with { AdvancedMode = advanced } };
        SaveState();
        if (!advanced && SelectedServer is { IsMultihop: true })
        {
            LogConnection("Simple mode: the multihop route is no longer the connection target; best server from the next connect");
            SetSelection(null);
        }
    }

    /// <summary>A localization key telling what the connect does right now ("Trying another server…"); null otherwise.</summary>
    public string? ConnectStage { get; private set; }

    /// <summary>
    /// The server "best server" connects to first (rank[0] of <see cref="RankedServers"/>); the
    /// location list and the home card show the same one. Null before the list is loaded.
    /// </summary>
    /// <summary>
    /// Host names and addresses of the servers the app knows (the list and the connected one).
    /// Connection reports keep them readable while other hosts are masked.
    /// </summary>
    public IReadOnlyList<string> KnownServerHosts()
    {
        return _lastServers.Append(ConnectedServer)
            .Select(server => server?.Host)
            .Where(host => !string.IsNullOrWhiteSpace(host))
            .Select(host => host!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public ColituVpnServer? RecommendedServer => RankedServers().FirstOrDefault();

    /// <summary>The order automatic mode tries the servers in on the current network (see <see cref="ColituAdaptiveConnect.Rank"/>).</summary>
    public List<ColituVpnServer> RankedServers() => RankedServers(forConnect: false);

    /// <summary>
    /// With <c>features.ac_engine_4</c> on and a model fetched, the AC4 decision model orders the
    /// servers; otherwise (flag off, no model, unknown model version) the AC 3 rules do, unchanged.
    /// <paramref name="forConnect"/>: the decision is journaled and its protocol leads on its server.
    /// </summary>
    private List<ColituVpnServer> RankedServers(bool forConnect)
    {
        var now = DateTimeOffset.UtcNow;
        var network = CurrentNetworkKey();
        if (AcEngine4Enabled && DecideAc4(network, now, forConnect) is { } ordered)
        {
            return ordered;
        }
        if (forConnect)
        {
            _lastOrderEngine = ColituLm.EngineAc3;
        }
        return ColituAdaptiveConnect.Rank(AutoCandidates(), _pings, _adaptive, network, _session.ClientCountry, now, HintedServers());
    }

    /// <summary>The panel's Adaptive Connect 4 switch for this device (kept while the panel cannot be reached).</summary>
    public bool AcEngine4Enabled => _session.AcEngine4Remote == true;

    /// <summary>AC4 whitelist mode is on (the operator lets only allowed addresses through).</summary>
    public bool WhitelistMode => _whitelistMode;

    /// <summary>Country of this device's network as the panel last saw it with the VPN off.</summary>
    public string? NetworkCountry => _session.ClientCountry;

    /// <summary>The AC4 order, or null when the AC 3 rules apply (no model yet, unknown version).</summary>
    private List<ColituVpnServer>? DecideAc4(string network, DateTimeOffset now, bool forConnect)
    {
        var servers = AutoCandidates();
        // Connected and not measurable pinned: the tunnel ping (display value) stands in, marked "tunnel".
        var tunnelLatency = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int? Latency(ColituVpnServer server)
        {
            if (server.Id == null)
            {
                return null;
            }
            if (_pings.TryGetValue(server.Id, out var sample) && sample.EffectiveMs(network, now) is { } ms)
            {
                return ms;
            }
            if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting && _reachability.TunnelPing(server.Id, now) is { } tunnelMs)
            {
                tunnelLatency.Add(server.Id);
                return tunnelMs;
            }
            return null;
        }
        var pairs = ColituLmPlanner.Candidates(servers, Latency, HintedServers(), (id, protocol) => _lmHistory.Outcomes(network, id, protocol, now),
            _whitelistMode, _session.ClientCountry);
        var input = new ColituLmInput
        {
            Model = ColituLmPlanner.ModelFor(_lmModel.Model, _session.ClientCountry),
            ModelAgeH = _lmModel.AgeH(now),
            EngineEnabled = true,
            Country = _session.ClientCountry ?? "",
            NetworkType = ColituAcSpec.NetworkType(_linkKind),
            WhitelistMode = _whitelistMode,
            Seed = _lmSeed,
            Candidates = pairs.Select(pair => pair.Candidate).ToList()
        };
        var decision = ColituLm.Decide(input);
        if (decision.Engine != ColituLm.EngineAc4)
        {
            // No model yet: AC 3 rules, except that whitelist mode keeps to the whitelist servers.
            var whitelist = _whitelistMode ? ColituLmPlanner.WhitelistOrder(servers, Latency, _session.ClientCountry) : [];
            if (forConnect)
            {
                _lmLead = null;
                _lastOrderEngine = ColituLm.EngineAc3;
                JournalDecision(input, decision, pairs, null, whitelist.Count > 0 ? "ac3_whitelist" : _lmModel.Model == null ? "ac3_no_model" : input.Model == null ? "ac3_model_country" : "ac3_model_version", tunnelLatency);
            }
            return whitelist.Count > 0 ? whitelist : null;
        }
        var (order, lead) = ColituLmPlanner.Order(decision, pairs);
        // A server that just carried nothing on this network (penalized for 30 minutes) goes last:
        // the model alone put the same dead server first on every reconnect and auto-connect.
        var demoted = ColituTransportOrder.PenalizedLast(order, item => item.Id != null && _adaptive.IsPenalized(network, item.Id, now));
        if (!ReferenceEquals(demoted, order))
        {
            if (forConnect)
            {
                LogConnection($"Adaptive Connect 4: penalized server(s) moved last ({string.Join(", ", order.Where(item => item.Id != null && _adaptive.IsPenalized(network, item.Id, now)).Select(item => item.Id))})");
            }
            if (lead != null && !string.Equals(demoted.FirstOrDefault()?.Id, order.FirstOrDefault()?.Id, StringComparison.OrdinalIgnoreCase))
            {
                lead = null;
            }
            order = demoted;
        }
        if (forConnect)
        {
            _lastOrderEngine = ColituLm.EngineAc4;
            _lmLead = order.FirstOrDefault()?.Id is { } first && lead != null ? (first, lead) : null;
            var reason = decision.Choice == null ? "no_eligible" : decision.Explored ? "explore" : _whitelistMode && !decision.WhitelistNone ? "whitelist" : "score";
            JournalDecision(input, decision, pairs, decision.Choice, reason, tunnelLatency);
            if (decision.Stale)
            {
                _ = RefreshAcModelIfDueAsync();
            }
        }
        return order;
    }

    private void JournalDecision(ColituLmInput input, ColituLmDecision decision, IReadOnlyList<(ColituLmCandidate Candidate, ColituVpnServer Server)> pairs, int? choice, string reason,
        IReadOnlySet<string>? tunnelLatency = null)
    {
        ColituEngineJournal.Instance.Add(ColituEngineJournal.Decision, new
        {
            engine = decision.Engine,
            reason,
            model_version = input.Model?.Version,
            model_generated_at = input.Model?.GeneratedAt,
            model_city = input.Model?.City,
            model_age_h = Math.Round(input.ModelAgeH, 2),
            stale = decision.Stale,
            explored = decision.Explored,
            whitelist_mode = input.WhitelistMode,
            whitelist_none = decision.WhitelistNone,
            flags = new { ac_engine_4 = AcEngine4Enabled, adaptive_connect_3 = _session.AdaptiveConnect3Remote },
            country = input.Country,
            network_type = input.NetworkType,
            seed = input.Seed,
            candidates = pairs.Select((pair, index) => new
            {
                node_id = pair.Candidate.NodeId,
                protocol = pair.Candidate.Protocol,
                entry = pair.Candidate.EntryCountry,
                exit = pair.Candidate.ExitCountry,
                latency_ms = pair.Candidate.LatencyMs,
                latency_source = tunnelLatency?.Contains(pair.Candidate.NodeId) == true ? "tunnel" : null,
                history = pair.Candidate.History?.Count ?? 0,
                scope = input.Model?.ScopeOf(input.Country, pair.Candidate.NodeId),
                scored = decision.Candidates is { } scored && index < scored.Count ? scored[index] : null
            }).ToList(),
            ranking = decision.Ranking,
            choice = choice is { } chosen && chosen < pairs.Count ? new { node_id = pairs[chosen].Candidate.NodeId, protocol = pairs[chosen].Candidate.Protocol } : null
        });
    }

    /// <summary>
    /// The <c>engine</c> section of the support report: the journal, the servers the list hides now,
    /// the model version and the switches (masked and size-limited by <see cref="ColituDiagnosticsEngine"/>).
    /// </summary>
    public System.Text.Json.Nodes.JsonObject? EngineDiagnostics()
    {
        var now = DateTimeOffset.UtcNow;
        var hidden = HiddenServerIds(_lastServers.Select(server => server.Id));
        var hiddenNow = _lastServers
            .Where(server => server.Id != null && hidden.Contains(server.Id))
            .Select(server => (object)new
            {
                kind = "hidden_now",
                node_id = server.Id,
                name = server.Name,
                country = server.CountryCode,
                multihop = server.IsMultihop,
                reason = "unreachable_vpn_off"
            })
            .ToList();
        var model = _lmModel.Model;
        var flags = new Dictionary<string, object?>
        {
            ["ac_engine_4"] = AcEngine4Enabled,
            ["adaptive_connect_3"] = _session.AdaptiveConnect3Remote,
            ["whitelist_mode"] = _whitelistMode,
            ["engine"] = AcEngine4Enabled && model?.Version == ColituLm.FormatVersion ? ColituLm.EngineAc4 : ColituLm.EngineAc3,
            ["model_country"] = model?.Country,
            ["model_city"] = model?.City,
            ["prior_scope_city"] = model?.ScopeCounts(model.Country).City,
            ["prior_scope_country"] = model?.ScopeCounts(model.Country).Country,
            ["model_age_h"] = model == null ? null : Math.Round(_lmModel.AgeH(now), 2),
            ["model_stale"] = model != null && _lmModel.AgeH(now) > ColituLm.StaleAfterH,
            ["explore"] = model?.Explore,
            ["halflife_h"] = model?.HalflifeH,
            ["network_type"] = ColituAcSpec.NetworkType(_linkKind),
            ["network_country"] = _session.ClientCountry,
            ["history_records"] = _lmHistory.Count,
            ["servers"] = _lastServers.Count,
            ["whitelist_servers"] = _lastServers.Count(server => server.WhitelistOk),
            ["status"] = Status.ToString()
        };
        var version = model == null ? null
            : $"{model.Version}{(model.GeneratedAt is { Length: > 0 } at ? $" {at}" : "")}{(model.City is { Length: > 0 } city ? $" {model.Country}/{city}" : "")}";
        return ColituDiagnosticsEngine.Build(ColituEngineJournal.Instance.Snapshot(), hiddenNow, version, flags, KnownServerHosts());
    }

    /// <summary>One outcome of this device with a server and protocol on the current network (AC4 history + journal).</summary>
    private void RecordLmOutcome(string? serverId, string? protocol, bool ok, string? reason = null)
    {
        if (string.IsNullOrWhiteSpace(serverId) || string.IsNullOrWhiteSpace(protocol) || ColituAcSpec.NodeId(serverId) == null)
        {
            return;
        }
        _lmHistory.Record(_networkKey, serverId, protocol, ok, DateTimeOffset.UtcNow);
        ColituEngineJournal.Instance.Add(ColituEngineJournal.Outcome, new { node_id = serverId, protocol, outcome = ok ? "ok" : "fail", reason });
    }

    /// <summary>No core runs, so a request leaves from this device's own network (the status alone cannot tell: Error and early Connecting have no tunnel either).</summary>
    private static bool TunnelOff => !CoreManager.Instance.IsCoreRunning;

    /// <summary>Fetches the AC4 model when it is due (none, older than 6 h, another country); never throws.</summary>
    private async Task RefreshAcModelIfDueAsync()
    {
        // With the VPN off the panel takes the country from the request; through the tunnel from the
        // token, and without one it would only see the exit: the last model stays.
        var vpnOff = TunnelOff;
        var networkToken = vpnOff ? null : CurrentNetworkToken();
        if (!AcEngine4Enabled || (!vpnOff && networkToken == null) || !_lmModel.TakeFetchSlot(DateTimeOffset.UtcNow, _session.ClientCountry))
        {
            return;
        }
        try
        {
            var model = await _api.GetAcModelAsync(networkToken);
            if (model != null)
            {
                _lmModel.Set(model, DateTimeOffset.UtcNow);
                LogConnection($"Adaptive Connect 4 model fetched: version {model.Version}, country {(model.Country is { Length: > 0 } c ? c : "-")}{(model.City is { Length: > 0 } city ? $", city {city}" : "")}, generated {model.GeneratedAt}");
            }
        }
        catch (Exception ex)
        {
            LogConnection($"Adaptive Connect 4 model fetch failed ({ex.GetType().Name}); {(_lmModel.Model != null ? "the stale model stays" : "AC 3 rules until it comes")}");
        }
    }

    /// <summary>
    /// A connect failed: three failed servers in two countries (T1, if the check did not run inside the
    /// connect), else the second failed connect in a row, start a whitelist check (AC4, VPN off by then).
    /// </summary>
    private void NoteConnectFailure()
    {
        var inRow = Interlocked.Increment(ref _connectFailuresInRow);
        if (!AcEngine4Enabled)
        {
            return;
        }
        if (WhitelistServersDue())
        {
            _ = Task.Run(() => CheckWhitelistAsync("servers failed in a connect", afterFailures: true, trigger: "servers"));
        }
        else if (inRow >= 2)
        {
            _ = Task.Run(() => CheckWhitelistAsync("two connection failures in a row", afterFailures: true));
        }
    }

    /// <summary>T1 holds on this network (AC4, not in whitelist mode yet) and the 60 s debounce lets a check run now (slot taken).</summary>
    private bool WhitelistServersDue()
    {
        var network = CurrentNetworkKey();
        return AcEngine4Enabled && !_whitelistMode && _whitelistLedger.ServersDue(network) && _whitelistLedger.TryTakeCheck(network, DateTimeOffset.UtcNow);
    }

    /// <summary>A server carried nothing in a connect: into the whitelist ledger when the failure blames the server or the network.</summary>
    private void NoteWhitelistServerFailure(Exception ex, string? serverId, ColituVpnServer? server)
    {
        var network = CurrentNetworkKey();
        var kind = ColituWhitelistLedger.Classify(ex, _credentialsRefused,
            networkChanged: !string.Equals(network, _networkKey, StringComparison.Ordinal), hasNetwork: ColituNetwork.HasPhysicalNetwork());
        var country = server != null ? ColituLmPlanner.Countries(server).Entry : "";
        // A network that changed during the attempt starts its own (empty) ledger.
        if (_whitelistLedger.Note(network, serverId, country, kind))
        {
            LogConnection($"Whitelist ledger: server {serverId} ({(country.Length > 0 ? country : "-")}) failed, {_whitelistLedger.Count} on this network");
        }
    }

    /// <summary>
    /// One whitelist check (≤ 4 s, TCP 443 to the foreign and domestic sets, outside the tunnel). On
    /// entering whitelist mode: a notice, the ac-event, a re-check every 5 minutes and, after failed
    /// connects in automatic mode, a connect to the best whitelist server. Without any flagged server
    /// only the notice and the log. It ends when the foreign set works again. Never throws.
    /// <paramref name="trigger"/>: "servers" (T1) or "pings" (T2), already debounced by the ledger.
    /// <paramref name="inConnect"/>: run by the automatic connect itself (T1); it switches to the whitelist
    /// servers on its own, so no second connect starts here. Returns true when whitelist mode was entered
    /// and at least one whitelist server is there.
    /// </summary>
    private async Task<bool> CheckWhitelistAsync(string reason, bool afterFailures, string? trigger = null, bool inConnect = false)
    {
        if (!AcEngine4Enabled || (Status == ColituVpnStatus.Connecting && !inConnect) || Interlocked.Exchange(ref _whitelistChecking, 1) == 1)
        {
            return false;
        }
        try
        {
            var nowTicks = Environment.TickCount64;
            // Outside the 5-minute re-check, at most one check a minute (ping rounds can be frequent).
            if (!afterFailures && trigger == null && reason != "re-check" && nowTicks - Interlocked.Read(ref _whitelistCheckedAt) < 60_000)
            {
                return false;
            }
            Interlocked.Exchange(ref _whitelistCheckedAt, nowTicks);
            var domestic = ColituWhitelist.DomesticSet(_session.WhitelistProbe, _session.ClientCountry);
            if (domestic.Count == 0)
            {
                LogConnection($"Whitelist check skipped ({reason}): no domestic hosts for country {(_session.ClientCountry ?? "-")}");
                return false;
            }
            var foreign = ColituWhitelist.ForeignSet(_lastServers, server => DisplayPing(server.Id));
            var vpnUp = Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting;
            var check = await ColituWhitelist.CheckAsync(foreign, domestic, ColituNetwork.ProbeInterfaceIndex(), requirePin: vpnUp);
            if (check == null)
            {
                LogConnection($"Whitelist check skipped ({reason}): the probes cannot be kept outside the tunnel");
                return false;
            }
            var was = _whitelistMode;
            var next = ColituWhitelist.NextState(was, check);
            LogConnection($"Whitelist check ({reason}{(trigger != null ? $", trigger {trigger}" : "")}): foreign {check.ForeignOk}/{check.ForeignTotal}, domestic {check.DomesticOk}/{check.DomesticTotal}, {check.Ms} ms -> {(next ? "whitelist mode" : "normal")}");
            ColituEngineJournal.Instance.Add(ColituEngineJournal.Whitelist, new
            {
                reason,
                trigger,
                foreign_ok = check.ForeignOk,
                foreign_total = check.ForeignTotal,
                domestic_ok = check.DomesticOk,
                domestic_total = check.DomesticTotal,
                ms = check.Ms,
                was,
                state = next ? "on" : "off",
                flag = check.Flag(next)
            });
            // Entering whitelist mode clears the ledger; "normal" needs one more failed server for T1.
            _whitelistLedger.CheckDone(CurrentNetworkKey(), next);
            if (next == was)
            {
                return false;
            }
            _whitelistMode = next;
            ColituInsights.Instance.AddEvent(new ColituAcEvent
            {
                Kind = "whitelist",
                State = next ? "on" : "off",
                ForeignOk = check.ForeignOk,
                ForeignTotal = check.ForeignTotal,
                DomesticOk = check.DomesticOk,
                DomesticTotal = check.DomesticTotal,
                Ms = check.Ms
            });
            if (!next)
            {
                _whitelistTimer?.Dispose();
                _whitelistTimer = null;
                LogConnection("Whitelist mode ended: the foreign hosts answer again");
                StatusChanged?.Invoke(Status);
                return false;
            }
            _whitelistTimer?.Dispose();
            _whitelistTimer = new System.Threading.Timer(_ => _ = CheckWhitelistAsync("re-check", afterFailures: false), null, ColituWhitelist.RecheckEvery, ColituWhitelist.RecheckEvery);
            var flagged = _lastServers.Count(server => server.WhitelistOk && server.Available
                && (!server.IsMultihop || ColituLmPlanner.WhitelistRoute(server, _session.ClientCountry)));
            if (flagged == 0)
            {
                LogConnection("Whitelist mode: no server is flagged whitelist_ok; notice only");
                Notice?.Invoke("notice.whitelistNone");
                return false;
            }
            LogConnection($"Whitelist mode: automatic mode uses the {flagged} whitelist server(s), bridges first");
            Notice?.Invoke("notice.whitelistOn");
            if (inConnect)
            {
                // The running automatic connect goes on with the whitelist servers itself (same user action).
                return true;
            }
            if (afterFailures && IsAutoSelection && !_userDisconnected && Status is ColituVpnStatus.Error or ColituVpnStatus.Disconnected)
            {
                try
                {
                    await ConnectAsync(null);
                }
                catch (Exception ex)
                {
                    LogConnection($"Whitelist mode: connecting to a whitelist server failed ({ex.GetType().Name})");
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Whitelist check failed: {ex.GetType().Name}");
            return false;
        }
        finally
        {
            Interlocked.Exchange(ref _whitelistChecking, 0);
        }
    }

    /// <summary>Servers the panel hints as blocked in this country, for the network the hints came on.</summary>
    private IReadOnlyCollection<string> HintedServers()
    {
        IReadOnlyCollection<string> blocked = string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsServers ?? [] : [];
        return blocked.Count == 0 ? blocked : ColituLocationSort.AddressBlocked(_lastServers, blocked, _whitelistMode);
    }

    /// <summary>
    /// Pings every location with a probe address (see <see cref="ColituLatency"/>) and keeps the
    /// results, failed ones too, for the automatic order. Returns the successful pings by server id.
    /// </summary>
    public async Task<Dictionary<string, int>> MeasurePingsAsync(IReadOnlyCollection<ColituVpnServer> servers)
    {
        var connected = Status is ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting;
        // Only a round taken with nothing of the VPN up decides which servers are unreachable.
        var vpnOff = Status == ColituVpnStatus.Disconnected;
        if (connected && ColituNetwork.ProbeInterfaceIndex() is not > 0)
        {
            // With the tunnel up a probe that cannot be pinned to the physical adapter goes through the
            // tunnel and measures the distance to the exit, not to the server: the exit's own country
            // would look closest. The list shows the last VPN-off pings instead (ColituReachability).
            LogConnection("Pings skipped while connected: no physical adapter to measure outside the tunnel");
            await MeasureTunnelPingsAsync(ColituLatency.ProbeTargets(servers));
            return [];
        }
        var network = CurrentNetworkKey();
        // Connected: every probe must be pinned to the physical adapter (a socket that cannot be is
        // not dialled), and in TUN mode the core sends any probe of this app that still reaches the
        // adapter straight out (ColituPingRoute). The numbers are this PC's own path to the servers.
        var round = await ColituLatency.MeasureRoundAsync(servers, requirePin: connected);
        var measured = round.Ms;
        var at = DateTimeOffset.UtcNow;
        await RefreshPingRouteTargetsAsync(servers, TimeSpan.FromSeconds(1));
        if (connected)
        {
            LogConnection($"Pings measured while connected, direct (outside the tunnel) via adapter #{round.InterfaceIndex}{(EffectiveTunMode ? ", TUN ping route" : "")}: {measured.Count} ok, {round.Unpinned.Count} not pinned (kept old values){(round.Errors is { Count: > 0 } ? $", failed: {round.ErrorSummary()}" : "")}");
        }
        var dialled = new Dictionary<string, int?>(StringComparer.OrdinalIgnoreCase);
        foreach (var server in ColituLatency.ProbeTargets(servers))
        {
            if (round.Unpinned.Contains(server.Id!))
            {
                // Not measured: keep the previous sample instead of recording a failure.
                continue;
            }
            dialled[server.Id!] = measured.TryGetValue(server.Id!, out var dialledMs) ? dialledMs : null;
            _pings[server.Id!] = new ColituPingSample(measured.TryGetValue(server.Id!, out var ms) ? ms : null, at, network);
            // Every measurement is a probe event (the last one of each hour per node is kept); routes are not nodes.
            if (!server.IsMultihop)
            {
                ColituInsights.Instance.AddEvent(new ColituAcEvent
                {
                    Kind = "probe",
                    NodeId = server.Id,
                    Outcome = measured.ContainsKey(server.Id!) ? "ok" : "fail",
                    Ms = measured.TryGetValue(server.Id!, out var probeMs) ? probeMs : null
                });
            }
        }
        _reachability.RecordRound(dialled, vpnOff, at);
        var failedCount = dialled.Count(item => item.Value == null);
        ColituEngineJournal.Instance.Add(ColituEngineJournal.PingRound, new
        {
            vpn_off = vpnOff,
            connected,
            total = dialled.Count,
            ok = dialled.Count - failedCount,
            failed = failedCount,
            unpinned = round.Unpinned.Count,
            path = "pinned",
            errors = round.Errors is { Count: > 0 } ? round.ErrorSummary() : null
        }, at);
        if (connected)
        {
            // Not measurable pinned to the adapter and no VPN-off ping of the last 30 min: a display-only
            // ping through the tunnel, so the row does not say "— ms" for a server that is alive.
            await MeasureTunnelPingsAsync(ColituLatency.ProbeTargets(servers)
                .Where(server => _reachability.NeedsTunnelPing(server.Id, measured.ContainsKey(server.Id!), at)).ToList());
        }
        if (vpnOff)
        {
            var hidden = _reachability.Hidden(dialled.Keys, ReachabilityKeep());
            if (hidden.Count > 0)
            {
                LogConnection($"Unreachable with the VPN off (hidden from the list and the automatic choice): {hidden.Count}/{dialled.Count}");
                ColituEngineJournal.Instance.Add(ColituEngineJournal.Hidden, new { reason = "unreachable_vpn_off", servers = hidden.Order(StringComparer.OrdinalIgnoreCase).ToList(), of = dialled.Count }, at);
            }
            // TLS-PROBE-SPEC §3: the panel's measurement targets, at most every interval_h per network.
            _ = RunMeasureTargetsIfDueAsync();
            // T2: no foreign server answered (four or more, two countries or more): checked before any connect.
            if (AcEngine4Enabled && !_whitelistMode && ColituWhitelistLedger.PingsDue(servers, dialled) && _whitelistLedger.TryTakeCheck(network, at))
            {
                _ = CheckWhitelistAsync("no foreign server answered the pings with the VPN off", afterFailures: false, trigger: "pings");
            }
            // Most servers fail with the VPN off: the network may let only whitelisted addresses through.
            else if (AcEngine4Enabled && dialled.Count >= 2 && failedCount * 2 >= dialled.Count)
            {
                _ = CheckWhitelistAsync("most servers unreachable with the VPN off", afterFailures: false);
            }
        }
        return measured;
    }

    /// <summary>
    /// TLS-PROBE-SPEC §3: with the VPN off (not connected, not connecting) and targets from the panel, at most once
    /// per interval_h on this network: every target TLS-probed in parallel outside the tunnel, the whole run ≤ 8 s,
    /// one probe event each (measure:true). Cellular too. Only while the panel takes the events. Never throws.
    /// </summary>
    private async Task RunMeasureTargetsIfDueAsync()
    {
        try
        {
            var targets = _session.MeasureTargets;
            if (targets == null || !ColituInsights.Instance.TlsProbeEvents)
            {
                return;
            }
            var network = CurrentNetworkKey();
            var now = DateTimeOffset.UtcNow;
            var vpnOn = Status != ColituVpnStatus.Disconnected || !TunnelOff;
            TimeSpan? since = _session.MeasureRuns is { } runs && runs.TryGetValue(network, out var last) ? now - last : null;
            if (!ColituIpBlock.MeasureDue(vpnOn, targets.Targets.Count, since, targets.IntervalH) || Interlocked.Exchange(ref _measuring, 1) == 1)
            {
                return;
            }
            try
            {
                var remembered = (_session.MeasureRuns ?? []).Where(item => item.Key != network)
                    .OrderByDescending(item => item.Value).Take(31)
                    .ToDictionary(item => item.Key, item => item.Value);
                remembered[network] = now;
                _session = _session with { MeasureRuns = remembered };
                SaveState();
                using var budget = new CancellationTokenSource(ColituIpBlock.MeasureRunMs);
                var index = ColituNetwork.PhysicalInterfaceIndex();
                var results = await Task.WhenAll(targets.Targets.Select(async target =>
                    (Target: target, Result: await ColituTlsProbe.ProbeHostAsync(target.Host, target.Port, target.Sni, index, requirePin: false, budget.Token))));
                if (Status != ColituVpnStatus.Disconnected || !TunnelOff)
                {
                    // A connect started meanwhile: never a measurement taken next to (or through) the tunnel.
                    LogConnection("TLS measurement: the VPN started during the run, results dropped");
                    return;
                }
                foreach (var (target, result) in results)
                {
                    if (result != null)
                    {
                        ColituInsights.Instance.AddEvent(ColituTlsProbe.Event(target.NodeId, target.Protocol, result, measure: true));
                    }
                }
                LogConnection($"TLS measurement: {string.Join(", ", results.Where(item => item.Result != null).GroupBy(item => item.Result!.Class).Select(group => $"{group.Key} {group.Count()}"))} of {targets.Targets.Count}");
            }
            finally
            {
                Interlocked.Exchange(ref _measuring, 0);
            }
        }
        catch (Exception ex)
        {
            LogConnection($"TLS measurement failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Display-only pings through the tunnel (<see cref="ColituTunnelPing"/>) for servers without any
    /// other ping while connected. Recorded with the "tunnel" mark: shown in the list, used as the AC4
    /// latency feature (journaled as tunnel), never in the hiding decision. Never throws.
    /// </summary>
    private async Task MeasureTunnelPingsAsync(IReadOnlyCollection<ColituVpnServer> targets)
    {
        var now = DateTimeOffset.UtcNow;
        var needed = targets.Where(server => !_reachability.HasRecentOffPing(server.Id, now)).ToList();
        if (needed.Count == 0 || Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Reconnecting))
        {
            return;
        }
        try
        {
            var (port, credentials) = TunnelCheckTarget();
            var results = await ColituTunnelPing.MeasureAsync(needed, port, credentials).WaitAsync(TimeSpan.FromSeconds(15));
            var at = DateTimeOffset.UtcNow;
            _reachability.RecordTunnel(results, at);
            var ok = results.Count(result => result.Value != null);
            LogConnection($"Pinned pings missed {needed.Count} server(s) without a VPN-off ping of the last 30 min: measured through the tunnel (display only, never hides): {ok} ok");
            ColituEngineJournal.Instance.Add(ColituEngineJournal.PingRound, new
            {
                vpn_off = false,
                connected = true,
                path = "tunnel",
                total = results.Count,
                ok,
                failed = results.Count - ok
            }, at);
        }
        catch (Exception ex)
        {
            LogConnection($"Pings through the tunnel failed: {ex.GetType().Name}");
        }
    }

    /// <summary>The ping a location row shows (see <see cref="ColituReachability.DisplayPing"/>); null shows "— ms".</summary>
    public int? DisplayPing(string? serverId) =>
        _reachability.DisplayPing(serverId, Status != ColituVpnStatus.Disconnected, DateTimeOffset.UtcNow);

    /// <summary>
    /// Servers (and routes) the list hides: unreachable in two VPN-off rounds in a row, after the
    /// safeguards; never the connected server or the one being connected to / picked.
    /// </summary>
    public HashSet<string> HiddenServerIds(IEnumerable<string?> ids, IEnumerable<string?>? keep = null) =>
        _reachability.Hidden(ids, ReachabilityKeep().Concat(keep ?? []));

    /// <summary>The connected server and the one being connected to: never hidden.</summary>
    private List<string?> ReachabilityKeep() =>
    [
        ConnectedServer?.Id,
        Status is ColituVpnStatus.Disconnected ? null : SelectedServer?.Id,
        SavedServerId,
        .. ColituLocationSort.WhitelistKeepVisible(_lastServers, _whitelistMode)
    ];

    /// <summary>What the automatic choice ranks: the list without the unreachable servers (<see cref="ColituReachability"/>).</summary>
    private List<ColituVpnServer> AutoCandidates() =>
        _reachability.Visible(_lastServers, server => server.Id, [ConnectedServer?.Id, .. ColituLocationSort.WhitelistKeepVisible(_lastServers, _whitelistMode)]);

    /// <summary>
    /// A connect that starts before the first server list (the PC was shut down while connected):
    /// without a list the panel chooses, knowing nothing of what is blocked on this network, and keeps
    /// that server for 24 h. The list is waited for at most 4 s; after that the panel chooses as before.
    /// </summary>
    private async Task EnsureServerListAsync(CancellationToken token)
    {
        try
        {
            await GetServersAsync().WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogConnection($"Server list before connecting failed ({ex.GetType().Name})");
        }
    }

    /// <summary>
    /// Automatic mode ranks the servers by ping, and a ping is only believed for ten minutes on the
    /// network it was taken on. After a network change or a long pause most of them are stale and the
    /// order silently fell back to the panel's: a far server could come first. Measure again (at most
    /// 4 s) before ranking, outside the tunnel and while nothing blocks the probes.
    /// </summary>
    private async Task EnsureFreshPingsAsync(CancellationToken token)
    {
        try
        {
            var now = DateTimeOffset.UtcNow;
            var candidates = _lastServers.Where(item => !item.IsMultihop && ColituLatency.CanProbe(item)).ToList();
            if (candidates.Count == 0)
            {
                return;
            }
            var fresh = candidates.Count(item => _pings.TryGetValue(item.Id!, out var sample) && sample.IsFresh(_networkKey, now));
            if (fresh * 2 >= candidates.Count)
            {
                return;
            }
            LogConnection($"Pings are stale on this network ({fresh}/{candidates.Count} fresh); measuring before choosing the best server");
            await MeasurePingsAsync(candidates).WaitAsync(TimeSpan.FromSeconds(4), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogConnection($"Measuring pings before connecting failed: {ex.Message}");
        }
    }

    /// <summary>"&lt;link&gt;|&lt;client_network&gt;" of the network this PC is on now; the link kind is looked up at most every 5 s.</summary>
    private string CurrentNetworkKey()
    {
        var now = Environment.TickCount64;
        if (_linkKind == null || now - Interlocked.Read(ref _linkKindAt) > 5000)
        {
            _linkKind = ColituNetwork.LinkKind();
            Interlocked.Exchange(ref _linkKindAt, now);
        }
        return ColituAdaptiveConnect.NetworkKey(_linkKind, _session.ClientNetwork);
    }

    /// <summary>Saves the panel's view of this device's network; values fetched through the VPN never overwrite.</summary>
    private void RememberClientNetwork(ColituServersResponse servers)
    {
        var place = ColituAdaptiveConnect.ListPlace(TunnelOff, servers.ClientCountry, servers.ClientNetwork);
        var country = place.Country.NullIfEmpty() ?? _session.ClientCountry;
        var network = ColituAdaptiveConnect.ResolveClientNetwork(place.Network, _session.ClientNetwork);
        var session = _session with { ClientCountry = country, ClientNetwork = network };
        if (servers.AdaptiveConnect3 is { } ac3)
        {
            // Through the VPN too: the switch belongs to the device, not to the network.
            session = session with { AdaptiveConnect3Remote = ac3 };
            ColituAdaptiveConnect3.SetRemote(ac3);
        }
        if (servers.AcEngine4 is { } ac4)
        {
            session = session with { AcEngine4Remote = ac4 };
        }
        if (servers.WhitelistProbe.Count > 0)
        {
            session = session with { WhitelistProbe = servers.WhitelistProbe };
        }
        // TLS probe events only while the last list said the panel takes their fields (an older panel refuses the whole report).
        ColituInsights.Instance.TlsProbeEvents = servers.TlsProbeEvents;
        ColituInsights.Instance.FingerprintEvents = servers.FingerprintEvents;
        if (servers.FingerprintPolicy == null)
        {
            // An old panel: the endpoint's own fingerprint, as before.
            session = session with { FingerprintPolicy = null };
        }
        else if (place.Network.IsNotEmpty() || _session.FingerprintPolicy == null)
        {
            // Through the tunnel the panel sees a foreign network: the policy of this network stays.
            session = session with { FingerprintPolicy = servers.FingerprintPolicy };
        }
        if (place.Network.IsNotEmpty() || servers.MeasureTargets != null)
        {
            // Fetched with the VPN off the list is the truth (absent = nothing to measure); through the tunnel the
            // panel sees a foreign address and sends none, so the last list stays.
            session = session with { MeasureTargets = servers.MeasureTargets };
        }
        if (place.Network.IsNotEmpty())
        {
            // Fetched with the VPN off: the token and the hints belong to this network (no hints = none blocked).
            session = session with
            {
                NetworkHintsBlocked = servers.NetworkHintsBlocked,
                NetworkHintsPreferred = servers.NetworkHintsPreferred,
                NetworkHintsServers = servers.NetworkHintsServers,
                NetworkHintsNetwork = place.Network
            };
            if (servers.NetworkToken.IsNotEmpty())
            {
                session = session with
                {
                    NetworkToken = servers.NetworkToken,
                    NetworkTokenNetwork = place.Network,
                    NetworkTokenAt = DateTimeOffset.UtcNow,
                    NetworkTokenPlace = ColituNetwork.PhysicalNetworkFingerprint()
                };
            }
        }
        if (session == _session)
        {
            return;
        }
        _session = session;
        SaveState();
    }

    /// <summary>The panel's tokens are valid for 48 h.</summary>
    private static readonly TimeSpan NetworkTokenValidFor = TimeSpan.FromHours(48);

    /// <summary>The network token for the network this PC is on (the last one seen with the VPN off), unless expired.</summary>
    private string? CurrentNetworkToken() =>
        _session.NetworkToken.IsNotEmpty() && string.Equals(_session.NetworkTokenNetwork, _session.ClientNetwork, StringComparison.Ordinal)
        && _session.NetworkTokenAt is { } at && DateTimeOffset.UtcNow - at < NetworkTokenValidFor
            ? _session.NetworkToken
            : null;

    /// <summary>
    /// The token sent with <c>GET /servers</c>: through WARP or a multihop exit the panel sees a foreign IP,
    /// and a valid RU token keeps the country (and the RU-only whitelist entry). Only the token of the
    /// physical network this PC is on now; after a network change none, never the old one.
    /// </summary>
    private string? ServersNetworkToken() => ServersNetworkToken(_session, ColituNetwork.PhysicalNetworkFingerprint(), DateTimeOffset.UtcNow);

    internal static string? ServersNetworkToken(ColituVpnSession session, string? currentPlace, DateTimeOffset now) =>
        session.NetworkToken.IsNotEmpty() && session.NetworkTokenNetwork.IsNotEmpty()
        && string.Equals(session.NetworkTokenNetwork, session.ClientNetwork, StringComparison.Ordinal)
        && session.NetworkTokenAt is { } at && now - at < NetworkTokenValidFor
        && session.NetworkTokenPlace.IsNotEmpty() && string.Equals(session.NetworkTokenPlace, currentPlace, StringComparison.Ordinal)
            ? session.NetworkToken
            : null;

    /// <summary>Protocols the panel's hints call blocked on the current network.</summary>
    private IReadOnlyCollection<string> HintedBlockedList() =>
        string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsBlocked ?? [] : [];

    private bool HintedBlocked(string protocol) =>
        ColituAdaptiveConnect.HintSaysBlocked(HintedBlockedList(), protocol, _adaptive, _networkKey, DateTimeOffset.UtcNow);

    /// <summary>Protocols the panel's hints call preferred on the current network (same network binding as the blocked ones).</summary>
    private IReadOnlyList<string> HintedPreferredList() =>
        string.Equals(_session.NetworkHintsNetwork, _session.ClientNetwork, StringComparison.Ordinal) ? _session.NetworkHintsPreferred ?? [] : [];

    /// <summary>Asks the panel's bootstrap for the ad-blocking resolvers (<see cref="ColituAdBlock"/>); failures keep the last list.</summary>
    private async Task RefreshAdBlockAsync()
    {
        try
        {
            var bootstrap = await ColituAuthService.Instance.GetAuthorizedJsonAsync<JsonElement>("/client/bootstrap");
            if (ColituAdBlock.Remember(bootstrap))
            {
                LogConnection($"Ad-blocking resolvers from the panel: {ColituAdBlock.Servers.Length}");
            }
        }
        catch (Exception ex)
        {
            LogConnection($"Bootstrap for the ad-blocking resolvers failed ({ex.GetType().Name}); the last list stays");
        }
    }

    public async Task<ColituServersResponse> GetServersAsync()
    {
        try
        {
            var servers = await _api.GetServersAsync(ServersNetworkToken());
            RememberClientNetwork(servers);
            // Routes are looked up by id like nodes: a saved choice may be one of them.
            _lastServers = servers.Servers.Concat(servers.Multihop).ToList();
            _multihopRoutes = servers.Multihop;
            // Never blocks the caller: the recovery set follows the server list (VPN on or off).
            _ = RefreshRecoverySetIfDueAsync();
            // The ad-blocking resolvers come with the bootstrap; kept for the next connect.
            _ = RefreshAdBlockAsync();
            // Adaptive Connect 4: the decision model (6 h cache, only with the switch on).
            _ = RefreshAcModelIfDueAsync();
            // ColituGecko: whether the protocol menu offers it (once per app run, in the background).
            CheckGeckoOfferInBackground();
            if (!IsAutoSelection && SelectedServer == null && _session.SelectedServerId.IsNotEmpty())
            {
                SelectedServer = _lastServers.FirstOrDefault(s => string.Equals(s.Id, _session.SelectedServerId, StringComparison.OrdinalIgnoreCase));
            }
            if (Rotation == null)
            {
                // Known before the first connect: a rotation restricts the transports to VLESS.
                _ = TryLoadRotationAsync();
            }
            return servers;
        }
        catch (ColituApiException ex) when (IsPlanError(ex))
        {
            return new ColituServersResponse { PlanRequired = true };
        }
    }

    // ── Multihop routes and the rotating exit IP ───────────────────────────
    private List<ColituVpnServer> _multihopRoutes = [];

    /// <summary>The double-VPN routes of the last server list.</summary>
    public IReadOnlyList<ColituVpnServer> MultihopRoutes => _multihopRoutes;

    /// <summary>The account's rotating-IP preference; null until it was fetched.</summary>
    public ColituRotationPreference? Rotation { get; private set; }

    /// <summary>The exit rotates on a schedule (VLESS only, so the connection avoids Hysteria2).</summary>
    public bool RotationActive => Rotation?.Active == true;

    /// <summary>The connected tunnel is a multihop route.</summary>
    public bool OnMultihopRoute => Status == ColituVpnStatus.Connected && ConnectedServer is { IsMultihop: true };

    public async Task<ColituRotationPreference> LoadRotationAsync(CancellationToken token = default)
    {
        var preference = await _api.GetRotationAsync(token);
        Rotation = preference;
        return preference;
    }

    private async Task TryLoadRotationAsync()
    {
        try
        {
            await LoadRotationAsync();
        }
        catch (Exception ex)
        {
            // An older panel has no rotation; the preference is simply unknown (off).
            LogConnection($"Rotation preference not loaded: {ex.GetType().Name}");
        }
    }

    public async Task<ColituRotationPreference> SaveRotationAsync(int intervalSeconds, IEnumerable<string> countries, CancellationToken token = default)
    {
        var preference = await _api.SetRotationAsync(intervalSeconds, countries, token);
        Rotation = preference;
        return preference;
    }

    /// <summary>
    /// Rotation status of the node this device is connected to; null when not connected to a
    /// node (a multihop route has fixed ends and does not rotate).
    /// </summary>
    public async Task<ColituRotationStatus?> GetRotationStatusAsync(CancellationToken token = default)
    {
        if (Status != ColituVpnStatus.Connected || ConnectedServer is not { IsMultihop: false, Id: { Length: > 0 } nodeId })
        {
            return null;
        }
        return await _api.GetRotationStatusAsync(nodeId, token);
    }

    public async Task<ColituStatsResponse?> GetStatsAsync()
    {
        try
        {
            return await _api.GetStatsAsync();
        }
        catch (ColituApiException ex) when (IsPlanError(ex))
        {
            return null;
        }
    }

    /// <summary>Connects to <paramref name="server"/>, or to the panel's recommended node when null.</summary>
    public async Task ConnectAsync(ColituVpnServer? server)
    {
        await _connectionLock.WaitAsync();
        try
        {
            _userDisconnected = false;
            var insightWatch = Stopwatch.StartNew();
            try
            {
                await ConnectCoreAsync(server);
            }
            catch (ColituConnectException ex) when (!ex.Offline)
            {
                // A real failure (not "this computer has no internet"); plan and paused-device errors are not counted.
                ColituInsights.Instance.ConnectFinished(false, insightWatch.ElapsedMilliseconds);
                ColituInsights.Instance.FunctionalCheck(false);
                NoteConnectFailure();
                throw;
            }
            catch (ColituConnectException)
            {
                // "No internet" too: under an operator whitelist the direct internet check fails as well.
                NoteConnectFailure();
                throw;
            }
            if (Status == ColituVpnStatus.Connected)
            {
                _connectFailuresInRow = 0;
                _whitelistLedger.Reset();
                // A cancelled attempt ends Disconnected and counts as nothing.
                ColituInsights.Instance.ConnectFinished(true, insightWatch.ElapsedMilliseconds);
                // Connected means internet was verified through the tunnel: one check per connect,
                // not one per transport tried (blocked transports made it look like ~50 %).
                ColituInsights.Instance.FunctionalCheck(true);
                ColituInsights.Instance.AddFeatures(ColituInsightSpec.FeaturesOf(Preferences, manualServer: server != null, multihop: ConnectedServer is { IsMultihop: true }));
            }
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>Resets the per-session health counters when a new tunnel comes up.</summary>
    private void ResetHealthChecks()
    {
        _watch.Reset();
        _spareHealth.Reset();
        _lastSpareProbeAt = Environment.TickCount64;
        _failedChecks = 0;
        _failedDnsChecks = 0;
        _dnsCheckWorks = false;
        _firstMissTick = 0;
        _offlineNoticeShown = false;
        _offlineVerdicts = 0;
        _waitingForNetwork = false;
        // First traffic check 10 s (Hysteria2: 5 s) after the connect, first DNS check after 30 s.
        _lastTrafficCheckAt = _lastDnsCheckAt = Environment.TickCount64;
    }

    /// <summary>Connects with the saved choice (a specific location or the best server).</summary>
    public async Task ConnectSavedAsync()
    {
        if (!IsAutoSelection && SelectedServer == null && _session.SelectedServerId.IsNotEmpty() && FindServer(_session.SelectedServerId) == null)
        {
            // Auto-connect starts before the server list: a saved location is then not known yet,
            // and connecting "best server" instead would silently take the user elsewhere. The
            // panel gets a few seconds; only without an answer does the best server stand in.
            try
            {
                await GetServersAsync().WaitAsync(SavedServerLookup);
            }
            catch (Exception ex)
            {
                LogConnection($"Saved location not known yet and the server list did not come ({ex.GetType().Name}); best server instead");
            }
        }
        await ConnectAsync(IsAutoSelection ? null : SelectedServer ?? FindServer(_session.SelectedServerId));
    }

    /// <summary>How long a connect waits for the server list to find the saved location.</summary>
    internal static TimeSpan SavedServerLookup { get; set; } = TimeSpan.FromSeconds(4);

    private ColituVpnServer? FindServer(string? id)
    {
        return id.IsNullOrEmpty()
            ? null
            : _lastServers.FirstOrDefault(s => string.Equals(s.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    /// <param name="quick">
    /// An automatic reconnect: no preference call and at most 3 s for the panel's settings before
    /// the cached ones are used (the panel took up to 8 s while the kill switch held the internet
    /// closed). See <see cref="FetchConfigAsync"/>.
    /// </param>
    private async Task ConnectCoreAsync(ColituVpnServer? server, bool quick = false)
    {
        if (server is { Available: false })
        {
            throw new ColituConnectException(Loc.I["err.unreachable"]);
        }

        EnsureAdministratorForVpn();
        await EnsureCoreReadyAsync();
        _connectCts?.Cancel();
        var attempt = _connectCts = new CancellationTokenSource();
        var token = attempt.Token;
        _serverHosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var killSwitchEngagedHere = false;
        // Unknown until this attempt's settings are imported: the kill switch pins the cores to them.
        _killSwitchServers = null;
        _killSwitchPortHopping = false;
        ConnectStage = null;
        _sparePlan = null;
        _spareServer = null;
        _pendingSpare = null;
        // CSL alpha is tried again at every connect.
        _cslConfig = null;
        _cslFailure = null;
        _geckoFailure = null;
        _geckoOnly = false;
        _geckoPlan = null;
        _geckoTriedThisConnect = false;
        ResetSpareSwapDeferral();
        _failedThisConnect.Clear();
        _fpRetriesThisConnect = 0;
        _activeFingerprint = null;
        _attemptFingerprint = null;
        _lmLead = null;
        _apiUnreachable = false;
        OfferFastestServer = false;
        _hold.ConnectStarted();
        SetStatus(ColituVpnStatus.Connecting);
        LastError = null;
        _lastCoreMessage = null;
        _credentialsRefused = false;
        SaveState();
        // "Best server": this app ranks the servers itself and moves on to the next one when one
        // carries no traffic on this network. A server the user picked is never switched.
        var automatic = server == null;
        _attemptAutomatic = automatic;
        var connectWatch = Stopwatch.StartNew();
        _connectFallback = false;
        _attemptNodeId = NodeIdOf(server);
        _attemptProtocol = null;
        _attemptEngine = null;
        // ColituGecko picked in the protocol menu: a Gecko-only connection, whatever the server.
        var geckoPicked = false;

        try
        {
            LogConnection($"Connecting to {(server == null ? "best server" : $"server id={server.Id}, name={server.Name}")}");
            // Wi-Fi just reconnected (or the PC woke up): give the adapter a moment to get its
            // address and route instead of failing every transport in a row.
            for (var waited = 0; waited < 20 && !(ColituNetwork.HasPhysicalNetwork() && ColituNetwork.HasDefaultRoute()); waited++)
            {
                await Task.Delay(1000, token);
            }
            _linkKind = null;
            _networkKey = CurrentNetworkKey();
            if (EffectiveTunMode && !_otherVpnWarned && ColituNetwork.CompetingVpnAdapter() is { } other)
            {
                _otherVpnWarned = true;
                LogConnection($"Another VPN adapter holds a default route: {other}");
                Notice?.Invoke("warn.otherVpn");
            }
            if (automatic && _lastServers.Count == 0)
            {
                await EnsureServerListAsync(token);
            }
            if (automatic && !quick && !KillSwitchEngaged)
            {
                await EnsureFreshPingsAsync(token);
            }
            if (EffectiveTunMode)
            {
                // Addresses for the TUN ping rule; the resolver's cache usually has them from the last pings.
                await RefreshPingRouteTargetsAsync(_lastServers, TimeSpan.FromSeconds(3), token);
            }
            if (Preferences.KillSwitchEnabled)
            {
                // The kill switch blocks DNS outside the tunnel, and Windows resolves names in the
                // system DNS client, not in this app: look the panel up now (the last good
                // addresses stay when it is already armed) and dial those addresses later.
                await RefreshAppPinsAsync(token);
                // Armed before the first packet of the session (TUN and proxy mode): this app may
                // reach the panel and resolve the server, nothing else gets out until the tunnel is up.
                var wasEngaged = KillSwitchEngaged;
                var engaged = await EngageKillSwitchAsync(EffectiveTunMode ? "TUN connecting" : "proxy connecting");
                killSwitchEngagedHere = engaged && !wasEngaged;
                if (!engaged && EffectiveTunMode)
                {
                    Notice?.Invoke("err.killSwitch");
                }
            }

            ColituVpnServer? connected = null;
            ColituRecoverySet? recovery = null;
            geckoPicked = GeckoPicked;
            if (!geckoPicked && !WhitelistSelected && string.Equals(Preferences.PreferredTransport, ColituGeckoRules.Protocol, StringComparison.Ordinal))
            {
                LogConnection("ColituGecko is picked but the panel does not offer it to this account: automatic");
            }
            // Adaptive Connect's steps: normal servers → Gecko-only → Whitelist (ColituConnectSteps).
            var steps = ColituConnectSteps.Plan(geckoPicked, automatic, automatic && _whitelistMode, GeckoOffer);
            if (steps.Contains(ColituConnectSteps.Gecko))
            {
                // Never waited for here; the Gecko step waits for it (at most 6 s) when nothing is cached.
                StartGeckoConfigFetch(token);
            }
            LogConnection($"Connect steps: {string.Join(" > ", steps)}");
            var geckoConnected = steps[0] == ColituConnectSteps.Gecko
                && await TryGeckoStepAsync(geckoPicked, geckoPicked ? "picked by the user" : "whitelist mode, before the whitelist servers", token);
            if (!geckoConnected)
            {
                try
                {
                    if (automatic)
                    {
                        // A new exploration draw per automatic connect (the list showed the previous one).
                        _lmSeed = ColituLm.RandomSeed();
                    }
                    var ranked = automatic ? RankedServers(forConnect: true) : [];
                    var orderSource = automatic && _lastOrderEngine == ColituLm.EngineAc4 ? "ac4" : "app";
                    if (automatic && ranked.Count > 1 && orderSource != "ac4")
                    {
                        // The Go decision engine orders the candidates; the app's own order is the fallback.
                        (ranked, orderSource) = await ColituEngine.Instance.DecideOrderAsync("rank",
                            ColituEngine.RankRequest(AutoCandidates(), _pings, _adaptive, CurrentNetworkKey(), _session.ClientCountry, DateTimeOffset.UtcNow),
                            ranked, item => item.Id);
                    }
                    if (automatic)
                    {
                        EmitChoiceEvent(ranked);
                    }
                    if (automatic)
                    {
                        LogConnection(ranked.Count == 0
                            ? "Automatic order: no server list yet; the panel chooses"
                            : $"Automatic order ({orderSource}): {string.Join(" > ", ranked.Take(5).Select(item => item.Id))}");
                    }
                    // Servers that carried nothing during this connect: not tried again, and excluded when
                    // the panel chooses.
                    var failed = new List<string>();
                    // Parallel connect: only the spare on the next server carried traffic, so it leads the next round.
                    ColituSpareServerWins? swap = null;
                    // Adaptive Connect 3.0: once set, the recovery set's servers replace the panel (API
                    // unreachable, no usable cache); the last server failure is what the connect ends with.
                    Exception? lastServerFailure = null;
                    // A spare that proved it carries traffic may still be followed once after the budget ran out.
                    var lateSwapUsed = false;
                    // Whitelist trigger T1: once the check inside this connect finds an operator whitelist, the
                    // connect goes on with the whitelist servers and a fresh server budget (same user action).
                    var whitelistSwitched = false;
                    var budgetFrom = TimeSpan.Zero;
                    var roundBase = 0;
                    TimeSpan Budgeted() => connectWatch.Elapsed - budgetFrom;
                    for (var round = 1; ; round++)
                    {
                        var wasSwap = swap != null;
                        var viaRecovery = recovery != null && !wasSwap;
                        // A server penalized on this network (both paths just died there) goes last, not first again.
                        var recoveryEnvelope = viaRecovery ? recovery!.NextServer(failed, PenalizedRecoveryServers(recovery!)) : null;
                        if (viaRecovery && recoveryEnvelope == null)
                        {
                            LogConnection($"Recovery set: all {recovery!.Configs.Count} server(s) tried, giving up");
                            throw lastServerFailure ?? new ColituConnectException(Loc.I["err.noServers"]);
                        }
                        var target = swap != null
                            ? FindServer(swap.Spare.ServerId) ?? swap.Spare.Config.Server ?? new ColituVpnServer { Id = swap.Spare.ServerId }
                            : viaRecovery
                            ? null
                            : automatic
                            ? ranked.FirstOrDefault(item => !failed.Contains(item.Id!, StringComparer.OrdinalIgnoreCase))
                            : server;
                        if (automatic)
                        {
                            // Per connect: the server of this round was ordered by the model or the app's rules, or chosen by the panel.
                            _attemptEngine = ColituAcSpec.EngineOfRound(ranked.Count, panelChose: target == null && !viaRecovery && !wasSwap, _lastOrderEngine == ColituLm.EngineAc4);
                        }
                        if (round > 1)
                        {
                            // First try = the first round, whichever of its pair (primary or spare) carried traffic.
                            if (!(wasSwap && round == 2)) _connectFallback = true;
                            ConnectStage = "connect.tryingOther";
                            StatusChanged?.Invoke(Status);
                            LogConnection($"Trying another server ({(viaRecovery ? $"recovery set, id={recoveryEnvelope!.Server?.Id}" : target == null ? "the panel chooses" : $"id={target.Id}")}, {connectWatch.ElapsedMilliseconds} ms into the connect)");
                        }
                        var configTask = swap != null ? Task.FromResult(swap.Spare.Config)
                            : viaRecovery ? FetchRecoveryConfigAsync(recoveryEnvelope!, token)
                            : FetchConfigAsync(target, token, quick, automatic, failed, preferenceSent: round > 1);
                        // Started after the primary's request reset the panel connections; never awaited.
                        // No new spare in the last round: a second spare winning would end the connect as failed.
                        var spareTask = lateSwapUsed ? null : viaRecovery ? StartRecoverySpare(recovery!, recoveryEnvelope!, failed, token) : StartSpareFetch(automatic, ranked, target, failed, token);
                        ColituVpnConfigResponse config;
                        try
                        {
                            config = await configTask;
                        }
                        catch (Exception ex) when (viaRecovery && !token.IsCancellationRequested)
                        {
                            // Its settings could not be turned into a connection (e.g. a rotating exit needs VLESS).
                            var skipped = recoveryEnvelope!.Server?.Id;
                            LogConnection($"Recovery server {skipped} unusable ({ex.GetType().Name}: {ex.Message}); trying the next one");
                            failed.Add(skipped!);
                            lastServerFailure = ex;
                            continue;
                        }
                        catch (Exception ex) when (!viaRecovery && !wasSwap && !token.IsCancellationRequested
                            && ColituAdaptiveConnect3.ShouldUseRecovery(automatic, _apiUnreachable && ColituRecoverySet.IsApiUnreachable(ex), cacheUsable: false))
                        {
                            // Every API base failed at the network level and nothing cached is left to try.
                            recovery = BeginRecovery();
                            if (recovery == null)
                            {
                                throw;
                            }
                            lastServerFailure = ex;
                            continue;
                        }
                        var forcedFirst = swap?.Protocol;
                        swap = null;
                        token.ThrowIfCancellationRequested();
                        if (config.ServerId.IsNotEmpty() && target?.Id is { } requested && !string.Equals(config.ServerId, requested, StringComparison.OrdinalIgnoreCase))
                        {
                            // The panel falls back to another healthy node when the preferred one is unavailable.
                            LogConnection($"Panel selected fallback node {config.ServerId} instead of {requested}");
                        }

                        connected = FindServer(config.ServerId) ?? config.Server ?? target;
                        var connectedId = config.ServerId ?? connected?.Id;
                        _cslConfig = config.Csl;
                        _cslMultihop = connected is { IsMultihop: true } || config.Server is { IsMultihop: true };
                        _attemptNodeId = connected is { IsMultihop: true } ? null : ColituAcSpec.NodeId(connectedId) ?? _attemptNodeId;
                        try
                        {
                            await ColituApiClient.PinDialHostsAsync(config, token);
                            var profiles = await ImportConfigAsync(config, connected);
                            if (forcedFirst != null && profiles.FindIndex(item => item.Candidate.Protocol == forcedFirst) is > 0 and var first)
                            {
                                // It just carried traffic as the spare: it leads.
                                var winner = profiles[first];
                                profiles.RemoveAt(first);
                                profiles.Insert(0, winner);
                            }
                            _currentProfiles = profiles;
                            await PrepareConnectionModeAsync(config.Server?.CountryCode ?? connected?.CountryCode);
                            // Whatever arrived by now (or was cached); the connect never waits for the spare.
                            _spareServer = TakeSpareServer(spareTask, connectedId);
                            _killSwitchServers = profiles.Select(item => (item.Profile.Address ?? "", item.Profile.Port, item.Candidate.Protocol)).ToList();
                            _killSwitchPortHopping = profiles.Any(item => UsesPortHopping(item.Profile));
                            if (_spareServer is { } spareServer)
                            {
                                // The spare server is allowed exactly like the primary (every transport it offers).
                                _killSwitchServers.AddRange(spareServer.Items.Select(item => (item.Item.Address ?? "", item.Item.Port, item.Protocol)));
                                _killSwitchPortHopping |= spareServer.Items.Any(item => UsesPortHopping(item.Item));
                            }
                            if (Preferences.KillSwitchEnabled)
                            {
                                // Now the servers are known: the cores may reach exactly them (or everything when
                                // direct routing is on). Replaces the filters in one transaction.
                                if (!await EngageKillSwitchAsync(EffectiveTunMode ? "TUN connecting, server known" : "proxy connecting, server known") && EffectiveTunMode)
                                {
                                    // No WFP filters: let sing-box's strict route keep DNS inside the tunnel instead.
                                    _config.TunModeItem.StrictRoute = true;
                                }
                            }
                            // Automatic mode: about 20 s per server and 45 s for the whole connect.
                            TimeSpan? serverBudget = automatic ? ServerBudget(Budgeted()) : null;
                            // Per server: a refusal seen on the previous server says nothing about this one.
                            _credentialsRefused = false;
                            var serverWatch = Stopwatch.StartNew();
                            try
                            {
                                await StartFirstWorkingProfileAsync(profiles, config, connected, token, serverBudget);
                            }
                            catch (Exception ex) when ((_credentialsRefused || config.CredentialsPending) && !_serverOutageThisRound && !_ipBlockedThisRound
                                && ex is not (OperationCanceledException or ColituSpareServerWins))
                            {
                                // The panel creates this device's credentials for a server the first time it is
                                // chosen and pushes them to the node at once; credentials_pending says the node
                                // had not confirmed them when the settings were sent. The same server is tried
                                // again every 2 s until it takes them (a picked server longer than an automatic one).
                                // Not in a server outage: no port answered, new credentials cannot help. The retries
                                // get what is left of this server's budget, not a second full one.
                                var left = serverBudget is { } budget ? budget - serverWatch.Elapsed : (TimeSpan?)null;
                                await RetryWhileCredentialsSettleAsync(profiles, config, connected, token,
                                    left is { } rest && rest < TimeSpan.FromSeconds(5) ? TimeSpan.FromSeconds(5) : left, automatic);
                            }
                            break;
                        }
                        catch (ColituSpareServerWins wins) when (ShouldFollowSpare(Budgeted(), lateSwapUsed))
                        {
                            // Roles swap: the spare's server and transport lead the next round (one quick reload).
                            // Past the budget this happens once, and the connect ends on that proven server.
                            lateSwapUsed |= Budgeted() >= ConnectBudget;
                            swap = wins;
                            await StopCoreAsync();
                        }
                        catch (Exception ex) when (automatic && IsServerFailure(ex) && connectedId.IsNotEmpty())
                        {
                            // Every transport of this server failed on this network: it goes last here for
                            // 30 minutes, and the next ranked server gets its turn.
                            _adaptive.Penalize(_networkKey, connectedId, DateTimeOffset.UtcNow);
                            failed.Add(connectedId!);
                            if (target?.Id is { Length: > 0 } targetId && !failed.Contains(targetId, StringComparer.OrdinalIgnoreCase))
                            {
                                failed.Add(targetId);
                            }
                            SaveState();
                            lastServerFailure = ex;
                            NoteWhitelistServerFailure(ex, connectedId, connected ?? target);
                            if (recovery == null && !whitelistSwitched && WhitelistServersDue())
                            {
                                // T1: the third failed server (two countries or more) on this network. The check runs
                                // now, with this server's core stopped, before the next normal server is started.
                                await StopCoreAsync();
                                LogConnection($"Server {connectedId} carried no traffic ({ex.Message}); {_whitelistLedger.Count} servers failed on this network, checking for an operator whitelist");
                                if (await CheckWhitelistAsync("servers failed in a connect", afterFailures: true, trigger: "servers", inConnect: true)
                                    && RankedServers(forConnect: true) is { Count: > 0 } whitelistOrder)
                                {
                                    token.ThrowIfCancellationRequested();
                                    // Adaptive Connect: normal → Gecko → Whitelist. Gecko gets its one try before the whitelist servers.
                                    if (ColituConnectSteps.After(steps, ColituConnectSteps.Normal) == ColituConnectSteps.Gecko
                                        && await TryGeckoStepAsync(manual: false, "operator whitelist found, before the whitelist servers", token))
                                    {
                                        geckoConnected = true;
                                        break;
                                    }
                                    whitelistSwitched = true;
                                    ranked = whitelistOrder;
                                    orderSource = _lastOrderEngine == ColituLm.EngineAc4 ? "ac4" : "app";
                                    EmitChoiceEvent(ranked);
                                    LogConnection($"Whitelist mode: this connect goes on with the whitelist servers ({orderSource}): {string.Join(" > ", ranked.Take(5).Select(item => item.Id))}");
                                    budgetFrom = connectWatch.Elapsed;
                                    roundBase = round;
                                    continue;
                                }
                                token.ThrowIfCancellationRequested();
                            }
                            if (recovery != null)
                            {
                                // The set has at most four servers; the loop ends when none is left.
                                LogConnection($"Server {connectedId} carried no traffic on this network ({ex.Message}); penalized for 30 minutes, trying the next recovery server");
                                await StopCoreAsync();
                                continue;
                            }
                            if (round - roundBase >= ColituAdaptiveConnect.MaxServersPerConnect || Budgeted() > NextServerDeadline)
                            {
                                // The settings that failed came from the cache because the panel was unreachable:
                                // the cache is spent, so the recovery set is the last resort.
                                if (ColituAdaptiveConnect3.ShouldUseRecovery(automatic, _apiUnreachable, cacheUsable: false) && BeginRecovery() is { } begun)
                                {
                                    recovery = begun;
                                    await StopCoreAsync();
                                    continue;
                                }
                                LogConnection($"Server {connectedId} carried no traffic ({ex.Message}); {round} server(s) tried in {connectWatch.ElapsedMilliseconds} ms, giving up");
                                throw;
                            }
                            LogConnection($"Server {connectedId} carried no traffic on this network ({ex.Message}); penalized for 30 minutes, trying the next one");
                            await StopCoreAsync();
                        }
                    }
                }
                catch (Exception ex) when (automatic && !_geckoTriedThisConnect && steps.Contains(ColituConnectSteps.Gecko)
                    && !token.IsCancellationRequested && GeckoMayFollow(ex))
                {
                    // Every normal server failed: Gecko is the next step (once per connect); if it fails too, the connect ends with the servers' failure.
                    LogConnection($"Every server failed ({ex.GetType().Name}); ColituGecko is the next step");
                    if (!await TryGeckoStepAsync(manual: false, "every server failed", token))
                    {
                        throw;
                    }
                    geckoConnected = true;
                }
            }
            if (geckoConnected)
            {
                // Gecko picks its exit itself: there is no server to show or to remember.
                connected = null;
                recovery = null;
            }

            await SettleCslAsync(connected, token);
            ConnectedServer = connected;
            ConnectedAt = DateTimeOffset.Now;
            ConnectStage = null;
            if (recovery != null)
            {
                LogConnection($"Connected through the recovery set (server {connected?.Id}); the server list, settings and recovery set are refreshed through the tunnel");
                _ = RefreshAfterRecoveryAsync();
            }
            if (connected is { IsMultihop: false, Id.Length: > 0 })
            {
                var now = DateTimeOffset.UtcNow;
                // A server the user picked by hand is not "the one that works best here": only the automatic
                // choice (and a recovery) makes a server lead the next automatic order.
                if (automatic)
                {
                    _adaptive.RememberGoodServer(_networkKey, connected.Id, now);
                }
                _adaptive.RememberGoodTransport(_networkKey, connected.Id, _activeTransport, now);
                RecordLmOutcome(connected.Id, _activeTransport, ok: true);
            }
            ResetHealthChecks();
            _hold.Connected();
            await ApplyKillSwitchForConnectedTunnelAsync();
            SetStatus(ColituVpnStatus.Connected);
            CheckCslStillRunning();
            CheckGeckoStillRunning();
            CheckGeckoOfferInBackground();
            EmitConnectEvent(true, connectWatch.ElapsedMilliseconds, automatic, server, null);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            ConnectStage = null;
            LogConnection("Connection attempt cancelled");
            await _hold.ConnectCancelledAsync(killSwitchEngagedHere);
            await StopCoreAsync();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
            ConnectedServer = null;
            ConnectedAt = null;
            SetStatus(ColituVpnStatus.Disconnected);
        }
        catch (Exception ex)
        {
            ConnectStage = null;
            // A server the user picked where every transport failed: offer the fastest server (one tap).
            OfferFastestServer = !automatic && !geckoPicked && server is not null && IsServerFailure(ex);
            if (!automatic && !geckoPicked && server is { Id.Length: > 0 })
            {
                // A picked server counts for the whitelist trigger too; it is never switched automatically.
                NoteWhitelistServerFailure(ex, server.Id, server);
            }
            LastError = FriendlyConnectionError(ex);
            LogConnection($"Connection failed: {ex}");
            if (!(ex is ColituApiException planError && IsPlanError(planError)) && FindDevicePaused(ex) == null)
            {
                EmitConnectEvent(false, connectWatch.ElapsedMilliseconds, automatic, server, ex);
            }
            // Fail-closed: with the kill switch on, a connect that fails (every server and transport
            // tried, or no internet) keeps it armed, so the real address never leaves. This app and
            // the cores stay allowed through it: a retry works, and Disconnect (or turning the kill
            // switch off, or quitting) opens the internet again.
            var devicePaused = IsDevicePaused(ex);
            var noPlan = ex is ColituApiException planApi && IsPlanError(planApi) || ColituUpsell.IsQuotaError(ex);
            // A paused device, no plan or a used-up free allowance never keeps the internet closed: there is nothing to reconnect to.
            if (await _hold.ConnectFailedAsync(Preferences.KillSwitchEnabled, devicePaused, noPlan))
            {
                _hold.FailedOn(ColituNetwork.PhysicalNetworkFingerprint());
                LogConnection("Connection failed: the kill switch stays armed (fail-closed) until a retry connects or the user disconnects");
            }
            await StopCoreAsync();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
            ConnectedServer = null;
            ConnectedAt = null;
            SetStatus(ColituVpnStatus.Error);
            if (ex is ColituApiException api && IsPlanError(api))
            {
                throw new ColituPlanRequiredException();
            }
            if (FindDevicePaused(ex) is { } paused)
            {
                DevicePaused = paused;
                throw new ColituDevicePausedException(paused);
            }
            // Keep "this computer has no internet": ConnectAsync does not count that as a failed connect.
            throw new ColituConnectException(LastError, ex, ColituConnectException.IsOffline(ex));
        }
    }

    /// <summary>The normal servers' failure lets the Gecko step follow: not when there is no plan, the device is paused, the allowance is used up or the computer is offline.</summary>
    private static bool GeckoMayFollow(Exception ex) =>
        ex is not OperationCanceledException
        && !(ex is ColituApiException api && IsPlanError(api))
        && FindDevicePaused(ex) == null
        && !ColituUpsell.IsQuotaError(ex)
        && !ColituConnectException.IsOffline(ex);

    // ── Warm spare: a second path inside the running core ──────────────────
    /// <summary>The spare's settings may take this long; after that the connect goes on without them.</summary>
    private static readonly TimeSpan SpareFetchBudget = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Automatic mode: fetches the settings of the next ranked server (not failed, not penalized
    /// on this network) for the warm spare, next to the primary's. Null when there is no such
    /// server or the setting is off.
    /// </summary>
    private ColituSpareFetch? StartSpareFetch(bool automatic, IReadOnlyList<ColituVpnServer> ranked, ColituVpnServer? target, IReadOnlyCollection<string> failed, CancellationToken token)
    {
        if (!automatic || !Preferences.WarmSpareEnabled)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var spare = ranked.FirstOrDefault(item => item.Id is { Length: > 0 } id
            && !string.Equals(id, target?.Id, StringComparison.OrdinalIgnoreCase)
            && !failed.Contains(id, StringComparer.OrdinalIgnoreCase)
            && !_adaptive.IsPenalized(_networkKey, id, now)
            && !HintedServers().Contains(id, StringComparer.OrdinalIgnoreCase));
        return spare == null ? null : new ColituSpareFetch(spare.Id!, FetchSpareServerAsync(spare, token));
    }

    private async Task<ColituSpareServer?> FetchSpareServerAsync(ColituVpnServer server, CancellationToken token)
    {
        var cacheKey = SpareCacheKey(server.Id!);
        ColituVpnConfigResponse? config = null;
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(SpareFetchBudget);
            config = await _api.GetConfigAsync(null, budget.Token, node: server.Id);
            if (config != null)
            {
                SaveCachedConfig(cacheKey, config);
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LogConnection($"Warm spare settings for server {server.Id} not fetched in {SpareFetchBudget.TotalSeconds:0} s ({ex.GetType().Name})");
        }
        return ToSpareServer(config ?? LoadCachedConfig(cacheKey), server.Id!, cached: config == null);
    }

    /// <summary>The spare server's transports as profiles (never stored in the profile list); null when unusable.</summary>
    private ColituSpareServer? ToSpareServer(ColituVpnConfigResponse? config, string serverId, bool cached = true)
    {
        if (config == null || config.Server?.IsMultihop == true
            || (config.ServerId.IsNotEmpty() && !string.Equals(config.ServerId, serverId, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }
        if (RotationActive)
        {
            // A rotating exit runs on VLESS only, the spare too.
            config = ColituApiClient.RestrictToVless(config);
            if (config == null)
            {
                return null;
            }
        }
        var items = config.Candidates
            .Select(candidate => (candidate.Protocol, Item: FmtHandler.ResolveConfig(
                ColituFingerprint.WithFingerprint(candidate.ShareLink, candidate.Protocol, ChosenFingerprint()), out _)))
            .Where(item => item.Item != null && item.Protocol.IsNotEmpty())
            .Select(item => (item.Protocol, Item: ColituWarmSpare.NormalizeSpareProfile(item.Item!)))
            .ToList();
        return items.Count == 0 ? null : new ColituSpareServer(serverId, items, config, cached);
    }

    /// <summary>The spare server if its settings are already here (or cached); the connect never waits for them.</summary>
    private ColituSpareServer? TakeSpareServer(ColituSpareFetch? fetch, string? primaryId)
    {
        if (fetch == null)
        {
            return null;
        }
        ColituSpareServer? spare;
        if (fetch.Task.IsCompleted)
        {
            spare = fetch.Task.IsCompletedSuccessfully ? fetch.Task.Result : null;
        }
        else
        {
            LogConnection("Warm spare settings not here yet; connecting with the cached ones, if any");
            spare = ToSpareServer(LoadCachedConfig(SpareCacheKey(fetch.ServerId)), fetch.ServerId, cached: true);
        }
        return spare != null && !string.Equals(spare.ServerId, primaryId, StringComparison.OrdinalIgnoreCase) ? spare : null;
    }

    private static string SpareCacheKey(string serverId) => $"{ColituAuthService.Instance.CurrentUser?.Id ?? "-"}|{serverId}";

    /// <summary>
    /// The spare behind <paramref name="primaryProtocol"/> (Adaptive Connect 2.0). Automatic mode: a
    /// transport proven on this network on the next ranked server (the primary's own first; same
    /// family allowed), only if nothing is proven the other family. Otherwise (manual server, or
    /// nothing fits there) the same server: the other family, Shadowsocks last, never the primary's
    /// own transport. Stalled transports, penalized servers, multihop routes and what failed as a
    /// spare in this connect (<paramref name="excluded"/>, "server|transport") never; hinted-blocked
    /// ones only when nothing else is left. Only transports the primary's core can run.
    /// </summary>
    private ColituSparePlan? PlanSpare(string primaryProtocol, ProfileItem primary, List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles,
        ColituVpnConfigResponse config, ColituVpnServer? server, ISet<string>? excluded = null)
    {
        if (!SpareAllowed(Preferences, server, config))
        {
            LogConnection(Preferences.WarmSpareEnabled ? "warm spare none: multihop route" : "warm spare none: turned off");
            return null;
        }
        var singBox = ColituWarmSpare.IsUdp(primaryProtocol) || ColituSplitTunnel.NeedsSingBox(Preferences, EffectiveTunMode);
        var serverId = config.ServerId ?? server?.Id;
        var now = DateTimeOffset.UtcNow;
        var proven = _adaptive.ProvenOnNetwork(_networkKey, now);
        bool Excluded(string? id, string protocol) => excluded?.Contains(SpareKey(id, protocol)) == true;
        if (_spareServer is { } other && !string.Equals(other.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
            && !_adaptive.IsPenalized(_networkKey, other.ServerId, now)
            && ColituWarmSpare.ChooseOnNextServer(primaryProtocol, other.Items.Select(item => item.Protocol), singBox,
                protocol => proven.Contains(protocol, StringComparer.OrdinalIgnoreCase),
                protocol => SpareStalled(other.ServerId, protocol) || Excluded(other.ServerId, protocol), HintedBlocked) is { } choice)
        {
            var plan = new ColituSparePlan(primary.IndexId, other.Items.First(item => item.Protocol == choice.Protocol).Item, choice.Protocol, other.ServerId, choice.Reason, other.ServerId);
            LogSpareAttached(plan, primaryProtocol, proven, other.Items.Select(item => item.Protocol), other.Cached ? "cached" : "fetched");
            return plan;
        }
        if (ColituWarmSpare.ChooseOnSameServer(primaryProtocol, profiles.Select(item => item.Candidate.Protocol), singBox,
                protocol => SpareStalled(serverId, protocol), HintedBlocked, protocol => Excluded(serverId, protocol)) is { } same)
        {
            var plan = new ColituSparePlan(primary.IndexId, profiles.First(item => item.Candidate.Protocol == same.Protocol).Profile, same.Protocol, serverId, same.Reason);
            LogSpareAttached(plan, primaryProtocol, proven, profiles.Select(item => item.Candidate.Protocol), "fetched");
            return plan;
        }
        LogConnection($"warm spare none: nothing fits behind {primaryProtocol} (proven here [{string.Join(", ", proven)}])");
        return null;
    }

    private void LogSpareAttached(ColituSparePlan plan, string primaryProtocol, IEnumerable<string> proven, IEnumerable<string> offered, string source)
    {
        var stalled = offered.Distinct(StringComparer.OrdinalIgnoreCase).Where(protocol => _adaptive.IsStalled(_networkKey, plan.ServerId, protocol, DateTimeOffset.UtcNow));
        LogConnection($"warm spare attached: {plan.NextServerId ?? "same server"}/{plan.Protocol} (primary {primaryProtocol}; spare reason: {plan.Reason}; proven here [{string.Join(", ", proven)}]; stalled [{string.Join(", ", stalled)}]; profile {source})");
    }

    /// <summary>Stall marks for the spare choice; ignored in a round where they cover (almost) every transport.</summary>
    private bool SpareStalled(string? serverId, string protocol) =>
        !_marksIgnored && _adaptive.IsStalled(_networkKey, serverId, protocol, DateTimeOffset.UtcNow);

    private static string SpareKey(string? serverId, string protocol) => $"{serverId ?? "-"}|{protocol}";

    private static string Describe(ColituSparePlan plan) => $"{plan.NextServerId ?? "same server"}/{plan.Protocol}";

    /// <summary>No spare with the setting off or on a multihop route (its ends are fixed).</summary>
    internal static bool SpareAllowed(ColituVpnPreferences preferences, ColituVpnServer? server, ColituVpnConfigResponse config) =>
        preferences.WarmSpareEnabled && server is not { IsMultihop: true } && config.Server is not { IsMultihop: true };

    /// <summary>
    /// <see cref="CoreConfigHandler.ClientConfigPostProcessor"/>: the warm spare, then the tunnel
    /// check inbound, to the main core's config.
    /// </summary>
    private string PostProcessConfig(CoreConfigContext context, string json)
    {
        json = AddCheckInbound(context, ApplyGecko(context, ApplyCsl(context, ApplyWarmSpare(context, ApplyPingRoute(context, json)))));
        // Last, over everything the stages added: Xray 26.10 refuses repeated rule tags.
        return context.RunCoreType == ECoreType.Xray ? ColituXrayRuleTags.Unique(json) : json;
    }

    /// <summary>The tunnel check inbound for the config of the profile being checked (<see cref="_checkIndexId"/>).</summary>
    private string AddCheckInbound(CoreConfigContext context, string json)
    {
        if (_checkIndexId == null || !string.Equals(context.Node?.IndexId, _checkIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            var check = ColituWarmSpare.NewVerifyInbound();
            if (ColituWarmSpare.AddCheckInbound(json, context.RunCoreType == ECoreType.sing_box, check) is { } added)
            {
                _checkInbound = check;
                return added;
            }
            LogConnection("Tunnel check inbound could not be added; checks use the local proxy port");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.AddCheckInbound", ex);
        }
        return json;
    }

    /// <summary>
    /// Probe addresses for the TUN ping rule, from <paramref name="servers"/> (the resolver's cache
    /// usually answers). An empty answer (no server list yet, as at an automatic connect right after
    /// start) keeps the previous addresses; the next core start uses the new ones.
    /// </summary>
    private static string PingTargetsPath() => Utils.GetConfigPath("colitu-ping-targets.json");

    private async Task RefreshPingRouteTargetsAsync(IEnumerable<ColituVpnServer> servers, TimeSpan budget, CancellationToken token = default)
    {
        try
        {
            var targets = await ColituLatency.ResolveTargetsAsync(servers, budget, token);
            if (targets.Count > 0 && !targets.SequenceEqual(_pingRouteTargets))
            {
                _pingRouteTargets = targets;
                ColituPingRoute.SaveTargets(PingTargetsPath(), targets);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // Over budget: the previous addresses stay.
        }
    }

    /// <summary>
    /// Every sing-box config that runs the TUN adapter (sing-box alone or the TUN front of an Xray
    /// tunnel) sends the app's own probe connections direct (<see cref="ColituPingRoute"/>).
    /// </summary>
    private string ApplyPingRoute(CoreConfigContext context, string json)
    {
        if (context.RunCoreType != ECoreType.sing_box || !context.IsTunEnabled)
        {
            return json;
        }
        try
        {
            var appPath = _pingRouteAppPath.Value;
            var targets = _pingRouteTargets;
            if (appPath == null || targets.Count == 0)
            {
                LogConnection($"Ping route not added ({(appPath == null ? "the app is not in an admin-only folder" : "no resolved probe address")}); pings rely on the adapter pin");
                return json;
            }
            if (ColituPingRoute.ApplySingbox(json, appPath, targets) is { } routed)
            {
                if (!ReferenceEquals(routed, json))
                {
                    LogConnection($"Ping route: this app's TCP to {targets.Count} probe address(es) on the probe ports goes direct in the TUN config (profile {context.Node?.IndexId})");
                }
                return routed;
            }
            LogConnection("Ping route could not be added to the TUN config; pings rely on the adapter pin");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyPingRoute", ex);
        }
        return json;
    }

    /// <summary>Where a check of the whole tunnel goes: the check inbound, else the local proxy port (routing rules apply there).</summary>
    private (int Port, NetworkCredential? Credentials) TunnelCheckTarget() => _checkInbound is { } check
        ? (check.Port, new NetworkCredential(check.User, check.Password))
        : (AppManager.Instance.GetLocalPort(EInboundProtocol.socks), LocalInboundCredentials());

    /// <summary>The local SOCKS port that carries a request through the tunnel (connection panel, leak test).</summary>
    public (int Port, NetworkCredential? Credentials) TunnelProxy() => TunnelCheckTarget();

    /// <summary>TUN mode is in effect (preference, or the hardened elevated run).</summary>
    public bool TunActive => EffectiveTunMode;

    /// <summary>The local port's per-run account while it asks for one (TUN mode), else null.</summary>
    private NetworkCredential? LocalInboundCredentials() => AppManager.Instance.LocalInboundAuthFor(_config.TunModeItem.EnableTun)
        ? new NetworkCredential(AppManager.Instance.LocalInboundUser, AppManager.Instance.LocalInboundPass)
        : null;

    /// <summary>
    /// Adds the planned spare to the main
    /// core's config (the TUN front of an Xray tunnel and other configs stay as generated). Any
    /// problem leaves the config without a spare.
    /// </summary>
    private string ApplyWarmSpare(CoreConfigContext context, string json)
    {
        var plan = _sparePlan;
        if (plan == null || !string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            var singBox = context.RunCoreType == ECoreType.sing_box;
            if (!ColituWarmSpare.RunsOn(plan.Protocol, singBox))
            {
                LogConnection($"Warm spare {plan.Protocol} does not run in {context.RunCoreType}; none this time");
                return json;
            }
            var spareContext = context with { Node = plan.Spare };
            var generated = singBox
                ? new CoreConfigSingboxService(spareContext).GenerateClientConfigContent()
                : new CoreConfigV2rayService(spareContext).GenerateClientConfigContent();
            var outbound = generated.Success && generated.Data?.ToString() is { } spareJson ? ColituWarmSpare.FindOutbound(spareJson) : null;
            // The connect check reaches the primary through this inbound, never the spare.
            var verify = ColituWarmSpare.NewVerifyInbound();
            // And the spare alone, for the parallel connect and the spare health probe.
            var spareVerify = ColituWarmSpare.NewVerifyInbound();
            var merged = outbound == null ? null
                : singBox ? ColituWarmSpare.ApplySingbox(json, outbound, verify: verify, spareVerify: spareVerify)
                : ColituWarmSpare.ApplyXray(json, outbound, verify: verify, spareVerify: spareVerify);
            if (merged == null)
            {
                LogConnection($"Warm spare {plan.Protocol} could not be added to the {context.RunCoreType} config; none this time");
                return json;
            }
            var problems = singBox ? ColituWarmSpare.SingboxProblems(merged) : ColituWarmSpare.XrayProblems(merged);
            if (problems.Count > 0)
            {
                LogConnection($"Warm spare config failed its tag check ({string.Join("; ", problems.Take(3))}); none this time");
                return json;
            }
            _verifyInbound = verify;
            _spareVerifyInbound = spareVerify;
            var hosts = new HashSet<string>(_serverHosts, StringComparer.OrdinalIgnoreCase);
            foreach (var host in new[] { plan.Spare.Address, plan.Spare.Sni })
            {
                if (host.IsNotEmpty()) hosts.Add(host);
            }
            _serverHosts = hosts;
            LogConnection($"Warm spare: {plan.Protocol} on server {plan.ServerId} behind the primary ({context.RunCoreType}, probe every {(singBox ? ColituWarmSpare.SingboxProbeInterval : ColituWarmSpare.XrayProbeInterval).TotalSeconds:0} s)");
            return merged;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyWarmSpare", ex);
            return json;
        }
    }

    // ── CSL alpha (ColituCsl) ──────────────────────────────────────────────
    /// <summary>
    /// CSL for the core about to start, or null. The spare carrier only when the warm spare runs on
    /// the same server: another node's CSL port does not know this session.
    /// </summary>
    private ColituCslPlan? PlanCsl(ProfileItem profile)
    {
        var preferenceOn = Preferences.CslAlphaEnabled;
        // A ColituGecko connection has no server, so no CSL either.
        var reason = _geckoPlan != null && preferenceOn
            ? "ColituGecko connection"
            : ColituCslRules.OffReason(preferenceOn, _cslConfig, _cslMultihop, File.Exists(ColituCsl.ExecutablePath), _cslFailure);
        if (reason != null)
        {
            // Only those who turned it on hear about it.
            if (preferenceOn)
            {
                LogConnection($"CSL alpha: off ({reason})");
            }
            return null;
        }
        var spare = _sparePlan is { NextServerId: null } plan && string.Equals(plan.PrimaryIndexId, profile.IndexId, StringComparison.Ordinal) ? plan : null;
        // csl-client's own SOCKS port gets a per-run account too: only the core may use it.
        var socks = ColituWarmSpare.NewVerifyInbound();
        return new ColituCslPlan(profile.IndexId, socks.Port, _cslConfig!.Port,
            ColituWarmSpare.NewVerifyInbound(), ColituCslRules.FamilyOf(profile.ConfigType),
            spare != null ? ColituWarmSpare.NewVerifyInbound() : null, spare != null ? ColituCslRules.FamilyOf(spare.Spare.ConfigType) : null,
            socks.User, socks.Password);
    }

    /// <summary>The CSL stage of <see cref="PostProcessConfig"/>: the main core's config only; without a plan the config is returned as it is.</summary>
    private string ApplyCsl(CoreConfigContext context, string json)
    {
        var plan = _cslPlan;
        if (plan == null || !string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
        {
            return json;
        }
        try
        {
            if (ColituCslRules.Apply(json, context.RunCoreType == ECoreType.sing_box, plan) is { } applied)
            {
                _cslApplied = applied;
                return applied.Config;
            }
            _cslFailure = $"the {context.RunCoreType} config could not take CSL";
            LogConnection($"CSL alpha: off ({_cslFailure})");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyCsl", ex);
        }
        return json;
    }

    /// <summary>Starts csl-client for a core whose config got CSL; false when it could not start (the caller reloads without CSL).</summary>
    private bool StartCsl()
    {
        if (_cslApplied is not { } applied || _cslPlan is not { } plan || _cslConfig?.Credential is not { } credential)
        {
            return true;
        }
        try
        {
            var launch = new ColituCslLaunch(plan.SocksPort, plan.ServerPort, ColituCslRules.Carriers(plan, applied.SpareAttached), plan.SocksUser, plan.SocksPassword);
            _cslRun = ColituCsl.Instance.Start(launch, credential, LogConnection);
            return true;
        }
        catch (Exception ex)
        {
            ColituCsl.Instance.Stop();
            _cslRun = null;
            _cslFailure = $"csl-client could not start ({ex.GetType().Name})";
            LogConnection($"CSL alpha: off ({_cslFailure})");
            return false;
        }
    }

    /// <summary>
    /// After the connect check passed (it runs through the check inbounds, outside CSL): csl-client
    /// has a carrier within 10 s of its start, or the core is reloaded without CSL.
    /// </summary>
    private async Task SettleCslAsync(ColituVpnServer? server, CancellationToken token)
    {
        if (_cslRun is not { } run)
        {
            return;
        }
        var verdict = await run.Ready.WaitAsync(token);
        if (verdict.Length == 0)
        {
            LogConnection($"CSL alpha: on (carriers {run.Launch.Describe()})");
            return;
        }
        _cslFailure = verdict;
        _cslRun = null;
        LogConnection($"CSL alpha: off ({verdict}); reloading the core without CSL");
        ColituCsl.Instance.Stop();
        await ReloadCoreAsync(token);
        var probe = await VerifyConnectionActiveAsync(server, 1, token, TimeSpan.FromSeconds(5));
        LogConnection($"Core without CSL: traffic check {(probe.Success ? "passed" : "failed (the watcher takes over)")}");
    }

    /// <summary>csl-client was on and exited: TCP has nowhere to go, so the core is restarted without CSL.</summary>
    private void OnCslExited(string reason)
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected)
        {
            // A connect or restart in progress settles CSL itself (and checks it once connected).
            return;
        }
        _cslFailure = reason;
        _cslRun = null;
        LogConnection($"CSL alpha: off ({reason}); restarting the core without CSL");
        _ = Task.Run(async () =>
        {
            try
            {
                // Another restart may hold the connection lock (it is skipped then): try a few times
                // until the running config has no CSL.
                for (var attempt = 0; attempt < 5 && _cslApplied != null && Status == ColituVpnStatus.Connected && !_userDisconnected; attempt++)
                {
                    await TryRestartCoreAsync("CSL alpha off", quick: true);
                    if (_cslApplied != null)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(2));
                    }
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnCslExited", ex);
            }
        });
    }

    /// <summary>Right after "Connected": a csl-client that exited while the connect was finishing.</summary>
    private void CheckCslStillRunning()
    {
        if (_cslRun != null && !ColituCsl.Instance.Running)
        {
            OnCslExited("csl-client exited");
        }
    }

    // ── ColituGecko (its own protocol, ColituGecko) ────────────────────────
    /// <summary>The panel's last answer about Gecko (<see cref="ColituGeckoOffer.Unknown"/> before the first one).</summary>
    public ColituGeckoOffer GeckoOffer => _geckoConfig?.Offer ?? ColituGeckoOffer.Unknown;

    /// <summary>Raised when <see cref="GeckoOffer"/> may have changed (the protocol menu and chip follow it).</summary>
    public event Action? GeckoOfferChanged;

    /// <summary>Connected over the Gecko-only profile: the home card shows ColituGecko and the automatic exit.</summary>
    public bool ConnectedOverGecko => Status == ColituVpnStatus.Connected && _geckoOnly
        && string.Equals(_activeTransport, ColituGeckoRules.Protocol, StringComparison.Ordinal);

    /// <summary>The protocol menu's pick is ColituGecko and counts (not on a Whitelist row, not when the panel does not offer it).</summary>
    public bool GeckoPicked => ColituConnectSteps.GeckoPicked(Preferences.PreferredTransport, WhitelistSelected, GeckoOffer);

    /// <summary>
    /// <c>GET /gecko/config</c> in the background, never waited for here: a slow or unreachable panel
    /// (whitelist, blocked network) must not delay a connect that does not need Gecko. The Gecko step
    /// waits for it (at most <see cref="ColituGeckoRules.ConfigWait"/>) when nothing is cached.
    /// </summary>
    private void StartGeckoConfigFetch(CancellationToken token)
    {
        if (_geckoFetch is { IsCompleted: false })
        {
            return;
        }
        _geckoFetch = Task.Run(async () =>
        {
            try
            {
                var result = await LoadGeckoConfigAsync(token);
                Interlocked.Exchange(ref _geckoRefreshedAt, Environment.TickCount64);
                return result;
            }
            catch (OperationCanceledException)
            {
                return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.StartGeckoConfigFetch", ex);
                return new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
            }
        });
    }

    /// <summary>
    /// The configuration for the Gecko step: the answer to the request in flight (started at the connect,
    /// or now when nothing is cached) within <see cref="ColituGeckoRules.ConfigWait"/>, else the cached one.
    /// </summary>
    private async Task<ColituGeckoConfigResult?> GeckoConfigForStepAsync(CancellationToken token)
    {
        if (_geckoFetch is not { IsCompleted: false } && _geckoConfig?.Signed == null)
        {
            StartGeckoConfigFetch(token);
        }
        if (_geckoFetch is { IsCompleted: false } fetch)
        {
            try
            {
                await fetch.WaitAsync(ColituGeckoRules.ConfigWait, token);
            }
            catch (TimeoutException)
            {
                LogConnection($"ColituGecko: no configuration within {ColituGeckoRules.ConfigWait.TotalSeconds:0} s");
            }
        }
        return _geckoConfig;
    }

    /// <summary>Asks the panel; keeps the answer in memory (offered or not even when the request failed: unknown).</summary>
    private async Task<ColituGeckoConfigResult> LoadGeckoConfigAsync(CancellationToken token)
    {
        ColituGeckoConfigResult result;
        try
        {
            result = await ColituApiClient.Instance.GetGeckoConfigAsync(token).WaitAsync(TimeSpan.FromSeconds(8), token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Type only: a message could quote the answer.
            LogConnection($"ColituGecko: settings request failed ({ex.GetType().Name})");
            result = new ColituGeckoConfigResult(ColituGeckoOffer.Unknown, null);
        }
        if (result.Offer == ColituGeckoOffer.Offered)
        {
            ColituGeckoReports.Instance.Resume();
        }
        var before = GeckoOffer;
        // An unknown answer keeps what the last real one said about the offer (and a configuration it brought).
        _geckoConfig = result.Offer == ColituGeckoOffer.Unknown && _geckoConfig is { } last
            ? last.Signed != null ? last : new ColituGeckoConfigResult(last.Offer == ColituGeckoOffer.NotOffered ? ColituGeckoOffer.NotOffered : ColituGeckoOffer.Unavailable, null)
            : result;
        LogConnection($"ColituGecko: panel answered {result.Offer}{(result.Reason != null ? $" ({result.Reason})" : "")}");
        if (before != GeckoOffer)
        {
            GeckoOfferChanged?.Invoke();
        }
        return result;
    }

    /// <summary>
    /// Once per app run, when the server list comes and nothing was asked yet: the offer decides
    /// whether the protocol menu shows ColituGecko before the first connect.
    /// </summary>
    private void CheckGeckoOfferInBackground()
    {
        if (_geckoConfig != null || Interlocked.Exchange(ref _geckoOfferChecked, 1) != 0)
        {
            return;
        }
        StartGeckoConfigFetch(CancellationToken.None);
    }

    /// <summary>
    /// The kill switch, as it will be armed for this connection, lets the cores reach only the VPN
    /// servers' addresses (gecko-client is permitted like the cores, so the Gecko servers would be blocked).
    /// </summary>
    private bool KillSwitchPinsCores()
    {
        var preferences = Preferences;
        if (!preferences.KillSwitchEnabled)
        {
            return false;
        }
        var directRouting = _killSwitchServers != null && RussianSitesDirect();
        var arm = BuildKillSwitchArm(preferences, EffectiveTunMode, _killSwitchServers, directRouting, BootstrapResolvers,
            keepAfterReboot: false, portHopping: _killSwitchPortHopping);
        return arm.CoreAccess != Colitu.KillSwitch.KsProtocol.CoreAccessFull;
    }

    /// <summary>Gecko for the core about to start: only for the Gecko-only profile of a Gecko step (a fresh SOCKS account per start).</summary>
    private ColituGeckoPlan? PlanGecko(ProfileItem profile)
    {
        if (!_geckoOnly || !string.Equals(profile.IndexId, ColituGeckoRules.ProfileIndexId, StringComparison.Ordinal))
        {
            return null;
        }
        // gecko-client's SOCKS port takes a per-run account: only the core may use it.
        var socks = ColituWarmSpare.NewVerifyInbound();
        return new ColituGeckoPlan(profile.IndexId, socks.Port, socks.User, socks.Password, Path.GetFullPath(ColituGecko.ExecutablePath));
    }

    /// <summary>
    /// The Gecko stage of <see cref="PostProcessConfig"/>: the main core's config becomes the Gecko-only
    /// profile; every sing-box config that runs the TUN adapter (also the front of an Xray tunnel) sends
    /// gecko-client's own connections direct. Without a plan the config is returned as it is.
    /// </summary>
    private string ApplyGecko(CoreConfigContext context, string json)
    {
        var plan = _geckoPlan;
        if (plan == null)
        {
            return json;
        }
        var singBox = context.RunCoreType == ECoreType.sing_box;
        try
        {
            if (string.Equals(context.Node?.IndexId, plan.PrimaryIndexId, StringComparison.Ordinal))
            {
                if (ColituGeckoRules.ApplyOnly(json, singBox, plan) is { } applied)
                {
                    _geckoApplied = true;
                    _geckoDirectRule |= singBox && ColituGeckoRules.HasDirectRules(applied, plan.ClientPath);
                    return applied;
                }
                _geckoFailure = $"the {context.RunCoreType} config could not take the Gecko-only profile";
                LogConnection($"ColituGecko: {_geckoFailure}");
                return json;
            }
            if (singBox && context.IsTunEnabled)
            {
                if (ColituGeckoRules.AddSidecarDirectRules(json, plan.ClientPath) is { } front)
                {
                    _geckoDirectRule |= ColituGeckoRules.HasDirectRules(front, plan.ClientPath);
                    return front;
                }
                // gecko-client's connections would loop into the TUN.
                _geckoFailure = "gecko-client's direct rule could not be added to the TUN config";
                LogConnection($"ColituGecko: {_geckoFailure}");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ApplyGecko", ex);
        }
        return json;
    }

    /// <summary>
    /// Starts gecko-client for a Gecko-only core and waits for its session (at most
    /// <see cref="ColituGeckoRules.ReadyDeadline"/>). Nothing to do for any other core. Throws when
    /// gecko-client cannot carry the connection: the Gecko step (or the restart) then fails.
    /// </summary>
    private async Task StartGeckoAsync(bool tun, CancellationToken token)
    {
        if (_geckoPlan is not { } plan)
        {
            return;
        }
        if (!_geckoApplied)
        {
            _geckoFailure ??= "the core config did not take the Gecko-only profile";
        }
        else if (tun && !_geckoDirectRule)
        {
            // No config that runs the TUN adapter sends gecko-client direct: its traffic would loop.
            _geckoFailure ??= "no TUN config took gecko-client's direct rule";
        }
        if (_geckoFailure == null && _geckoConfig?.Signed == null)
        {
            _geckoFailure = "Gecko settings unavailable";
        }
        if (_geckoFailure is { } failure)
        {
            throw new InvalidOperationException($"ColituGecko: {failure}");
        }
        try
        {
            _geckoRun = ColituGecko.Instance.Start(new ColituGeckoLaunch(plan.SocksPort, plan.SocksUser, plan.SocksPassword), _geckoConfig!.Signed!,
                new ColituGeckoFloor(Preferences.GeckoMinIssued, Preferences.GeckoSkinRevs), LogConnection);
        }
        catch (Exception ex)
        {
            ColituGecko.Instance.Stop();
            _geckoRun = null;
            _geckoFailure = $"gecko-client could not start ({ex.GetType().Name})";
            throw new InvalidOperationException($"ColituGecko: {_geckoFailure}");
        }
        var verdict = await _geckoRun.Ready.WaitAsync(token);
        if (verdict.Length > 0)
        {
            _geckoFailure = verdict;
            _geckoRun = null;
            ColituGecko.Instance.Stop();
            throw new InvalidOperationException($"ColituGecko: {verdict}");
        }
        LogConnection("ColituGecko: session up");
    }

    /// <summary>
    /// The Gecko step of a connect (once per connect): the Gecko-only profile, checked like any other
    /// connection. True when it carries traffic. Skipped (false) when the panel does not offer it, no
    /// configuration comes within 6 s, gecko-client is missing, the kill switch would block it, or (not
    /// on a manual pick) the network is cooling down after a failure. A failure starts the cool-down.
    /// <paramref name="manual"/>: the user picked ColituGecko; a skip or a failure throws the normal
    /// connect error instead (no silent switch to another protocol).
    /// </summary>
    private async Task<bool> TryGeckoStepAsync(bool manual, string why, CancellationToken token)
    {
        if (_geckoTriedThisConnect)
        {
            return false;
        }
        _geckoTriedThisConnect = true;
        var watch = Stopwatch.StartNew();
        var config = await GeckoConfigForStepAsync(token);
        token.ThrowIfCancellationRequested();
        // Gecko picks its exit itself: the cores (and gecko-client with them) may reach anything.
        var serversBefore = _killSwitchServers;
        var hoppingBefore = _killSwitchPortHopping;
        _killSwitchServers = [];
        _killSwitchPortHopping = false;
        var reason = ColituGeckoRules.OffReason(ColituGeckoRules.EffectiveOffer(config), File.Exists(ColituGecko.ExecutablePath), KillSwitchPinsCores(),
            _geckoCooldown.Active(_networkKey, DateTimeOffset.UtcNow), manual);
        if (reason != null)
        {
            _killSwitchServers = serversBefore;
            _killSwitchPortHopping = hoppingBefore;
            LogConnection($"ColituGecko: step skipped ({reason}; {why})");
            JournalGeckoStep(manual, why, ok: false, reason, watch.ElapsedMilliseconds, skipped: true);
            if (manual)
            {
                throw new ColituConnectException(Loc.I["err.geckoUnavailable"]);
            }
            return false;
        }
        LogConnection($"ColituGecko: Gecko-only connection ({why})");
        ConnectStage = "connect.gecko";
        StatusChanged?.Invoke(Status);
        _geckoOnly = true;
        _geckoFailure = null;
        _attemptProtocol = ColituGeckoRules.Protocol;
        _attemptNodeId = null;
        try
        {
            await StopCoreAsync();
            _sparePlan = null;
            _spareServer = null;
            _pendingSpare = null;
            _cslConfig = null;
            _currentProfiles = [];
            var profile = ColituGeckoRules.Profile(ColituSubId, ColituWarmSpare.NewVerifyInbound().Port);
            await ConfigHandler.AddSocksServer(_config, profile);
            if (await ConfigHandler.SetDefaultServerIndex(_config, ColituGeckoRules.ProfileIndexId) != 0)
            {
                throw new InvalidOperationException("The ColituGecko profile could not be selected.");
            }
            await PrepareConnectionModeAsync(null);
            if (Preferences.KillSwitchEnabled && !await EngageKillSwitchAsync(EffectiveTunMode ? "TUN connecting, ColituGecko" : "proxy connecting, ColituGecko") && EffectiveTunMode)
            {
                _config.TunModeItem.StrictRoute = true;
            }
            await ReloadCoreAsync(token);
            var probe = await VerifyConnectionActiveAsync(null, 2, token, TimeSpan.FromSeconds(6));
            if (!probe.Success)
            {
                throw new ColituConnectException(Loc.I["err.gecko"]);
            }
            _activeTransport = ColituGeckoRules.Protocol;
            _geckoCooldown.Succeeded(_networkKey);
            LogConnection($"ColituGecko: connected in {watch.ElapsedMilliseconds} ms (automatic exit)");
            JournalGeckoStep(manual, why, ok: true, null, watch.ElapsedMilliseconds);
            return true;
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && token.IsCancellationRequested))
        {
            _geckoOnly = false;
            _geckoRun = null;
            _geckoPlan = null;
            _killSwitchServers = serversBefore;
            _killSwitchPortHopping = hoppingBefore;
            await StopCoreAsync();
            _geckoCooldown.Failed(_networkKey, DateTimeOffset.UtcNow);
            var failure = _geckoFailure ?? ex.Message;
            LogConnection($"ColituGecko: failed ({failure}); cool-down {ColituGeckoRules.CoolDown.TotalMinutes:0} min for automatic connects on this network");
            JournalGeckoStep(manual, why, ok: false, failure, watch.ElapsedMilliseconds);
            if (manual)
            {
                throw ex as ColituConnectException ?? new ColituConnectException(Loc.I["err.gecko"], ex);
            }
            return false;
        }
    }

    /// <summary>The Adaptive Connect journal records the Gecko step like the other steps (name <c>gecko</c>).</summary>
    private void JournalGeckoStep(bool manual, string why, bool ok, string? reason, long ms, bool skipped = false)
    {
        try
        {
            ColituEngineJournal.Instance.Add(ColituEngineJournal.Gecko, new
            {
                manual,
                why,
                ok,
                skipped,
                // Reasons are the app's own words (no configuration, no server name).
                reason,
                ms
            });
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"ColituVpnService.JournalGeckoStep: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// gecko-client of a Gecko-only connection exited: nothing carries the traffic, so the Gecko-only
    /// core is started again; if that fails the connection is set up again (Adaptive Connect or the pick).
    /// </summary>
    private void OnGeckoExited(string reason)
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected || !_geckoOnly)
        {
            // A connect or restart in progress settles Gecko itself (and checks it once connected).
            return;
        }
        _geckoRun = null;
        LogConnection($"ColituGecko: {reason}; starting it again");
        _ = Task.Run(async () =>
        {
            try
            {
                if (!await TryRestartCoreAsync("ColituGecko restart", quick: true) && !_userDisconnected && _geckoOnly)
                {
                    LogConnection("ColituGecko: the restart did not bring it back; connecting again");
                    await ReconnectAsync(quick: true);
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnGeckoExited", ex);
            }
        });
    }

    /// <summary>Right after "Connected": a gecko-client that exited while the connect was finishing.</summary>
    private void CheckGeckoStillRunning()
    {
        if (_geckoRun != null && !ColituGecko.Instance.Running)
        {
            OnGeckoExited("gecko-client exited");
        }
    }

    /// <summary>
    /// gecko-client asked for a new configuration: fetched from the panel (the app's normal HTTP
    /// client) at most once per <see cref="ColituGeckoRules.ConfigRefreshInterval"/> and handed over.
    /// </summary>
    private void OnGeckoFloorChanged(long? issued, IReadOnlyDictionary<string, long>? revs)
    {
        var current = _session.Preferences;
        var next = ColituGeckoRules.MergeFloor(new ColituGeckoFloor(current.GeckoMinIssued, current.GeckoSkinRevs), issued, revs);
        if (next.MinIssued == current.GeckoMinIssued && FloorEquals(next.SkinFloor, current.GeckoSkinRevs))
        {
            return;
        }
        // Kept in the app's own state, never raised: a lower value than the stored one is not taken (F-14, F-15).
        _session = _session with
        {
            Preferences = current with { GeckoMinIssued = next.MinIssued, GeckoSkinRevs = next.SkinFloor?.ToDictionary(r => r.Key, r => r.Value) }
        };
        SaveState();
    }

    private static bool FloorEquals(IReadOnlyDictionary<string, long>? a, IReadOnlyDictionary<string, long>? b) =>
        (a?.Count ?? 0) == (b?.Count ?? 0) && (a == null || a.All(r => b != null && b.TryGetValue(r.Key, out var v) && v == r.Value));

    private void OnGeckoNeedConfig(string reason)
    {
        var now = Environment.TickCount64;
        var last = Interlocked.Read(ref _geckoRefreshedAt);
        if (last != 0 && now - last < (long)ColituGeckoRules.ConfigRefreshInterval.TotalMilliseconds)
        {
            return;
        }
        if (Interlocked.Exchange(ref _geckoRefreshing, 1) != 0)
        {
            return;
        }
        Interlocked.Exchange(ref _geckoRefreshedAt, now);
        _ = Task.Run(async () =>
        {
            try
            {
                LogConnection($"ColituGecko: new configuration requested ({reason})");
                var result = await LoadGeckoConfigAsync(CancellationToken.None);
                if (result.Signed is { } signedConfig)
                {
                    LogConnection(ColituGecko.Instance.SendConfig(signedConfig)
                        ? "ColituGecko: new configuration handed over"
                        : "ColituGecko: gecko-client did not take the new configuration");
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog($"ColituVpnService.OnGeckoNeedConfig: {ex.GetType().Name}");
            }
            finally
            {
                Interlocked.Exchange(ref _geckoRefreshing, 0);
            }
        });
    }

    // ── Recovery set (Adaptive Connect 3.0) ────────────────────────────────
    // GET /client/recovery: up to four config envelopes, fetched in the background next to the
    // server list and stored (DPAPI, they carry the device's server credentials) next to the config
    // cache. Used only by an automatic connect that cannot reach the panel on any API base and has
    // no usable cached settings. The nodes still check the device credential: it grants nothing new.
    private int _recoveryRefreshing;

    private static string RecoverySetPath() => ColituHardening.UserConfigPath("colitu-recovery.bin");

    /// <summary>The stored set (also an expired one, so that the caller deletes it); null when none or unreadable.</summary>
    private static ColituRecoverySet? LoadRecoverySet()
    {
        try
        {
            if (!File.Exists(RecoverySetPath())) return null;
            var bytes = System.Security.Cryptography.ProtectedData.Unprotect(File.ReadAllBytes(RecoverySetPath()), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            return ColituRecoverySet.Parse(System.Text.Encoding.UTF8.GetString(bytes));
        }
        catch
        {
            return null;
        }
    }

    private static void SaveRecoveryJson(string json)
    {
        try
        {
            var protectedBytes = System.Security.Cryptography.ProtectedData.Protect(System.Text.Encoding.UTF8.GetBytes(json), null, System.Security.Cryptography.DataProtectionScope.CurrentUser);
            var temp = RecoverySetPath() + ".tmp";
            File.WriteAllBytes(temp, protectedBytes);
            File.Move(temp, RecoverySetPath(), overwrite: true);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.SaveRecoveryJson", ex);
        }
    }

    /// <summary>Sign-out, account deletion, 401/403 on a fetch, or a set past its <c>recovery_until</c>.</summary>
    internal static void DeleteRecoverySet()
    {
        try
        {
            if (File.Exists(RecoverySetPath())) File.Delete(RecoverySetPath());
        }
        catch
        {
            // Best effort.
        }
    }

    /// <summary>
    /// Fetches the set when none is stored or it is 24 h old (at most one attempt per 6 h). Never
    /// blocks start-up or a connect; works with the VPN on or off. 401/403 delete the stored set,
    /// network errors and 5xx keep it.
    /// </summary>
    private async Task RefreshRecoverySetIfDueAsync()
    {
        if (!ColituAdaptiveConnect3.RecoveryFetchAllowed() || Interlocked.Exchange(ref _recoveryRefreshing, 1) == 1)
        {
            return;
        }
        try
        {
            if (!ColituAuthService.Instance.HasSession)
            {
                return;
            }
            var user = ColituAuthService.Instance.CurrentUser?.Id ?? "-";
            var now = DateTimeOffset.UtcNow;
            var lastAttempt = string.Equals(_session.RecoveryAttemptUser, user, StringComparison.Ordinal) ? _session.RecoveryAttemptAt : null;
            if (!ColituRecoverySet.RefreshDue(LoadRecoverySet()?.GeneratedAt, lastAttempt, now))
            {
                return;
            }
            _session = _session with { RecoveryAttemptAt = now, RecoveryAttemptUser = user };
            SaveState();
            try
            {
                var json = await _api.GetRecoveryJsonAsync();
                if (ColituRecoverySet.Parse(json) is { } fresh)
                {
                    SaveRecoveryJson(json);
                    LogConnection($"Recovery set stored: {fresh.Configs.Count} server(s), until {fresh.RecoveryUntil:O}");
                }
                else
                {
                    LogConnection("Recovery set answer not usable; the stored one is kept");
                }
            }
            catch (ColituApiException ex) when (ColituRecoverySet.DeletesSetOnFetchFailure(ex.StatusCode, ex.ErrorCode))
            {
                DeleteRecoverySet();
                LogConnection($"Recovery set refused ({(int)ex.StatusCode}); the stored one is deleted");
            }
            catch (Exception ex)
            {
                LogConnection($"Recovery set not fetched ({ex.GetType().Name}); the stored one is kept");
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.RefreshRecoverySetIfDueAsync", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _recoveryRefreshing, 0);
        }
    }

    /// <summary>Connected through the recovery set: the panel is reachable through the tunnel now, refresh everything from it.</summary>
    private async Task RefreshAfterRecoveryAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        await RefreshServerListQuietlyAsync();
    }

    /// <summary>
    /// The stored set for a connect that cannot use the panel or the cache: null (give up as before)
    /// when there is none, or it is past <c>recovery_until</c> (then it is deleted).
    /// </summary>
    private ColituRecoverySet? BeginRecovery()
    {
        if (!ColituAdaptiveConnect3.RecoveryFetchAllowed())
        {
            return null;
        }
        var set = LoadRecoverySet();
        if (set == null)
        {
            LogConnection("API unreachable and no usable cache; no recovery set stored");
            return null;
        }
        if (set.IsExpired(DateTimeOffset.UtcNow))
        {
            DeleteRecoverySet();
            LogConnection($"API unreachable and no usable cache; the recovery set is past {set.RecoveryUntil:O} and was deleted");
            return null;
        }
        LogConnection($"API unreachable and no usable cache: recovery set, {set.Configs.Count} servers (until {set.RecoveryUntil:O})");
        return set;
    }

    /// <summary>One envelope of the set as connection settings (pinned addresses, its own offline grace ignored).</summary>
    private async Task<ColituVpnConfigResponse> FetchRecoveryConfigAsync(ColituConfigEnvelopeDto envelope, CancellationToken token)
    {
        var config = await _api.GetRecoveryConfigAsync(envelope, token) ?? throw new ColituConnectException(Loc.I["err.noServers"]);
        return RestrictToVlessIfNeeded(config, null);
    }

    /// <summary>The set's servers penalized on this network now.</summary>
    private List<string> PenalizedRecoveryServers(ColituRecoverySet recovery)
    {
        var now = DateTimeOffset.UtcNow;
        return recovery.Configs.Select(item => item.Server?.Id ?? "").Where(id => _adaptive.IsPenalized(_networkKey, id, now)).ToList();
    }

    /// <summary>The warm spare behind a recovery server: the next server of the set that did not fail and is not penalized here.</summary>
    private ColituSpareFetch? StartRecoverySpare(ColituRecoverySet recovery, ColituConfigEnvelopeDto current, IReadOnlyCollection<string> failed, CancellationToken token)
    {
        if (!Preferences.WarmSpareEnabled)
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        var skip = failed
            .Append(current.Server?.Id ?? "")
            .Concat(recovery.Configs.Select(item => item.Server?.Id ?? "").Where(id => _adaptive.IsPenalized(_networkKey, id, now)))
            .ToList();
        if (recovery.NextServer(skip) is not { Server.Id.Length: > 0 } next)
        {
            return null;
        }
        return new ColituSpareFetch(next.Server.Id, SpareFromRecoveryAsync(next, next.Server.Id, token));
    }

    private async Task<ColituSpareServer?> SpareFromRecoveryAsync(ColituConfigEnvelopeDto envelope, string serverId, CancellationToken token)
    {
        try
        {
            return ToSpareServer(await _api.GetRecoveryConfigAsync(envelope, token), serverId, cached: true);
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            LogConnection($"Warm spare settings for recovery server {serverId} not built ({ex.GetType().Name})");
            return null;
        }
    }

    // ── Speed budget of an automatic connect ───────────────────────────────
    /// <summary>One transport: core start plus traffic check.</summary>
    internal static readonly TimeSpan TransportBudget = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan PerServerBudget = TimeSpan.FromSeconds(20);
    /// <summary>How long a server with new, unconfirmed credentials is retried, and how often.</summary>
    internal static readonly TimeSpan CredentialSettleManual = TimeSpan.FromSeconds(20);
    internal static readonly TimeSpan CredentialSettleAutomatic = TimeSpan.FromSeconds(8);
    internal static readonly TimeSpan CredentialRetryInterval = TimeSpan.FromSeconds(2);
    internal static readonly TimeSpan ConnectBudget = TimeSpan.FromSeconds(45);
    /// <summary>No further server is started after this (it would end past <see cref="ConnectBudget"/>).</summary>
    private static readonly TimeSpan NextServerDeadline = ConnectBudget - PerServerBudget;

    /// <summary>
    /// A spare that carried traffic is followed within the budget; past it once per connect, so the connect ends on the
    /// proven server instead of failing, and never loops.
    /// </summary>
    internal static bool ShouldFollowSpare(TimeSpan elapsed, bool lateSwapUsed) => elapsed < ConnectBudget || !lateSwapUsed;

    /// <summary>Time for the next server: at most 20 s, at least one transport, within the 45 s of the connect.</summary>
    internal static TimeSpan ServerBudget(TimeSpan elapsed)
    {
        var left = ConnectBudget - elapsed;
        return left > PerServerBudget ? PerServerBudget : left < TransportBudget ? TransportBudget : left;
    }

    /// <summary>
    /// A failure of the server on this network (no transport carried traffic, its settings did not
    /// start), not one of the panel, the account, or a device that is offline.
    /// </summary>
    internal static bool IsServerFailure(Exception ex) =>
        ex is not (OperationCanceledException or ColituApiException or ColituPlanRequiredException or ColituDevicePausedException or ColituSpareServerWins)
        && ex is not ColituConnectException { Offline: true };

    /// <summary>
    /// Asks the panel for fresh connection settings. When the panel is slow or cannot be
    /// reached (offline, blocked, down) the last settings received for the same choice are
    /// used until their offline grace period ends ("best server": any cached server).
    /// An automatic reconnect (<paramref name="quick"/>) skips the preference call (the choice
    /// did not change) and waits at most 3 s for the panel, a user's connect 10 s.
    /// In <paramref name="automatic"/> mode <paramref name="server"/> is the ranked node, asked for
    /// with <c>node=</c> (the stored preference stays "best server"); without one the panel
    /// chooses and skips the servers in <paramref name="exclude"/>.
    /// </summary>
    private async Task<ColituVpnConfigResponse> FetchConfigAsync(ColituVpnServer? server, CancellationToken token, bool quick = false,
        bool automatic = false, IReadOnlyCollection<string>? exclude = null, bool preferenceSent = false)
    {
        // Bound to the account: settings cached for one account never connect another one.
        var cacheKey = $"{ColituAuthService.Instance.CurrentUser?.Id ?? "-"}|{server?.Id ?? "auto"}";
        var fallback = LoadCachedConfig(cacheKey) ?? (automatic ? LoadAnyCachedConfig(exclude) : null);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (fallback != null)
        {
            // With settings to fall back on, a slow panel (up to 20 s per request from Russia)
            // must not hold the connection: 3 s for an automatic reconnect, 10 s otherwise.
            budget.CancelAfter(quick ? TimeSpan.FromSeconds(3) : TimeSpan.FromSeconds(10));
        }
        var watch = Stopwatch.StartNew();
        // The previous tunnel may just have stopped: never reuse a connection opened over its route.
        ResetDirectConnections();
        try
        {
            // A route is not a node: it is never stored as this device's preferred node.
            if (!quick && !preferenceSent && server is not { IsMultihop: true })
            {
                await _api.SetPreferredServerAsync(automatic ? null : server?.Id, budget.Token);
            }
            if (!quick && Rotation == null && server is not { IsMultihop: true })
            {
                // Whether the exit rotates decides the transports; do not connect blind if it is quickly known.
                using var rotationBudget = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                rotationBudget.CancelAfter(TimeSpan.FromSeconds(3));
                try
                {
                    await LoadRotationAsync(rotationBudget.Token);
                }
                catch (Exception ex) when (!budget.Token.IsCancellationRequested)
                {
                    LogConnection($"Rotation preference not loaded: {ex.GetType().Name}");
                }
            }
            var preferenceMs = watch.ElapsedMilliseconds;
            var config = await _api.GetConfigAsync(server, budget.Token,
                    node: automatic ? server?.Id : null,
                    exclude: automatic && server == null ? exclude : null)
                ?? throw new ColituConnectException(Loc.I["err.noServers"]);
            LogConnection($"Panel answered in {watch.ElapsedMilliseconds} ms (preference {preferenceMs} ms, config {watch.ElapsedMilliseconds - preferenceMs} ms)");
            // The panel handed out settings: this device is not paused (any more).
            DevicePaused = null;
            _apiUnreachable = false;
            SaveCachedConfig(cacheKey, config);
            return ForceWhitelistProtocol(RestrictToVlessIfNeeded(config, server), server);
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "MULTIHOP_ROUTE_NOT_FOUND")
        {
            // The route was removed or renamed: learn the current list for the next try.
            LogConnection("Multihop route no longer offered by the panel");
            _ = RefreshServerListQuietlyAsync();
            throw new ColituConnectException(Loc.I["multihop.gone"], ex);
        }
        catch (Exception ex) when (!token.IsCancellationRequested && fallback == null && ColituRecoverySet.IsApiUnreachable(ex))
        {
            // Nothing cached to fall back on: the recovery set may take over (see ConnectCoreAsync).
            _apiUnreachable = true;
            throw;
        }
        catch (Exception ex) when (!token.IsCancellationRequested && fallback != null && (ex is OperationCanceledException || IsNetworkFailure(ex)))
        {
            _apiUnreachable = ColituRecoverySet.IsApiUnreachable(ex);
            LogConnection($"Panel did not answer in {watch.ElapsedMilliseconds} ms ({ex.GetType().Name}); using cached connection settings (server {fallback.ServerId}, revision {fallback.Revision})");
            return ForceWhitelistProtocol(RestrictToVlessIfNeeded(fallback, server), server);
        }
    }

    /// <summary>
    /// A multihop route and a rotating exit run on VLESS only: the other transports (Hysteria2, Trojan,
    /// Shadowsocks) are dropped from the candidates, and a node without VLESS cannot be used for them.
    /// </summary>
    private ColituVpnConfigResponse RestrictToVlessIfNeeded(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        if (server is not { IsMultihop: true } && !RotationActive)
        {
            return config;
        }
        var restricted = ColituApiClient.RestrictToVless(config);
        if (restricted == null)
        {
            throw new ColituConnectException(Loc.I[server is { IsMultihop: true } ? "multihop.needsVless" : "rotation.needsVless"]);
        }
        if (restricted != config)
        {
            LogConnection($"VLESS only ({(server is { IsMultihop: true } ? "multihop route" : "rotating IP")}): {config.Candidates.Count - restricted.Candidates.Count} other transport(s) skipped");
        }
        return restricted;
    }

    /// <summary>
    /// The whitelist protocol (vless-ws) is forced for the virtual "Beyaz Liste" row and for a whitelist-mode
    /// connection that lands on a whitelist_ok node. Adaptive Connect still decides the server; this only
    /// fixes the protocol. The row has no fallback to other transports; whitelist mode keeps the
    /// normal candidates when the node offers no vless-ws.
    /// </summary>
    private ColituVpnConfigResponse ForceWhitelistProtocol(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        var row = WhitelistSelected && server is { IsMultihop: false }
            && string.Equals(server.Id, _session.SelectedServerId, StringComparison.OrdinalIgnoreCase);
        var mode = !row && _whitelistMode && server is not { IsMultihop: true }
            && FindServer(config.ServerId ?? server?.Id)?.WhitelistOk == true;
        if (!row && !mode)
        {
            // The normal order never holds a whitelist transport.
            return ColituApiClient.WithoutWhitelistProtocols(config);
        }
        // Only whitelist transports, the relay (Reality, L4) before vless-ws; no fallback to the normal ones.
        var restricted = ColituApiClient.RestrictToWhitelist(config);
        if (restricted == null)
        {
            if (row)
            {
                throw new ColituConnectException(Loc.I["err.noServers"]);
            }
            return config;
        }
        LogConnection(row ? "Beyaz Liste: connecting with the whitelist protocol only" : "Whitelist mode: the whitelist protocol is used on this node");
        return restricted;
    }

    internal const string ColituWhitelistProtocol = "vless-ws";

    private async Task RefreshServerListQuietlyAsync()
    {
        try
        {
            await GetServersAsync();
        }
        catch (Exception ex)
        {
            LogConnection($"Server list refresh failed: {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Keep-alive connections to the panel and the DNS resolvers die when the tunnel goes up or
    /// down (their route changes underneath them); reusing one hangs until its timeout.
    /// </summary>
    private static void ResetDirectConnections()
    {
        ColituAuthService.Instance.ResetConnections();
        ColituNetwork.ResetConnections();
    }

    public async Task DisconnectAsync()
    {
        _userDisconnected = true;
        ColituInsights.Instance.AbandonRecovery();
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            await DisconnectCoreAsync();
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task DisconnectCoreAsync()
    {
        await EnsureCoreReadyAsync();
        await StopCoreAsync();
        var proxyResult = await SysProxyHandler.UpdateSysProxy(_config, true);
        LogConnection($"Disconnect proxy restore result={proxyResult}");
        await RestoreProxyPreferenceAsync();
        await RestoreRoutingPreferenceAsync();
        ConnectedAt = null;
        ConnectedServer = null;
        await ReleaseKillSwitchAsync("disconnected by the user");
        SetStatus(ColituVpnStatus.Disconnected);
    }

    /// <summary>Moves an active connection to <paramref name="server"/> (null = best server).</summary>
    public async Task SwitchServerAsync(ColituVpnServer? server)
    {
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            SetSelection(server);
            SetStatus(ColituVpnStatus.Reconnecting);
            await StopCoreAsync();
            await ConnectCoreAsync(server);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public Task ReconnectAsync() => ReconnectAsync(quick: false);

    private async Task ReconnectAsync(bool quick)
    {
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            SetStatus(ColituVpnStatus.Reconnecting);
            await StopCoreAsync();
            await ConnectCoreAsync(IsAutoSelection ? null : SelectedServer ?? FindServer(_session.SelectedServerId), quick);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    public async Task<bool> TryAutoConnectAsync()
    {
        var outcome = await TryAutoConnectCoreAsync();
        var connecting = Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting;
        var held = KillSwitchHeldAfterCrash;
        // Fail-closed: the kill switch held since the crashed run stays when the automatic connect
        // fails (as a failed connect by hand); it opens only when there is nothing to connect to.
        if (await _hold.AutoConnectEndedAsync(outcome, Preferences.KillSwitchEnabled, connecting))
        {
            _hold.FailedOn(ColituNetwork.PhysicalNetworkFingerprint());
            LogConnection("Auto-connect failed: the kill switch stays armed (fail-closed) until a retry connects or the user disconnects");
            StatusChanged?.Invoke(Status);
        }
        else if (held && !KillSwitchEngaged)
        {
            Notice?.Invoke("info.killSwitchRecovered");
            StatusChanged?.Invoke(Status);
        }
        return outcome == ColituAutoConnectOutcome.Connected;
    }

    private async Task<ColituAutoConnectOutcome> TryAutoConnectCoreAsync()
    {
        if (DevicePaused != null)
        {
            LogConnection("Auto-connect skipped: this device is paused");
            return ColituAutoConnectOutcome.NothingToConnect;
        }
        if (!Preferences.AutoConnectEnabled || GetStatus() is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting)
        {
            return ColituAutoConnectOutcome.NotAttempted;
        }

        // At sign-in a USB Wi-Fi adapter can take well over a minute to get its network.
        var waited = Stopwatch.StartNew();
        while (!NetworkInterface.GetIsNetworkAvailable() || !ColituNetwork.HasDefaultRoute())
        {
            if (_userDisconnected)
            {
                return ColituAutoConnectOutcome.NotAttempted;
            }
            if (waited.Elapsed > TimeSpan.FromMinutes(3))
            {
                LogConnection("Auto-connect failed: no network");
                return ColituAutoConnectOutcome.Failed;
            }
            await Task.Delay(1000);
            if (GetStatus() is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting)
            {
                // The user connected meanwhile.
                return ColituAutoConnectOutcome.NotAttempted;
            }
        }
        if (waited.Elapsed > TimeSpan.FromSeconds(2))
        {
            LogConnection($"Network available after {waited.ElapsedMilliseconds} ms; auto-connecting");
        }

        for (var round = 1; round <= 2; round++)
        {
            try
            {
                await ConnectSavedAsync();
                return Status == ColituVpnStatus.Connected ? ColituAutoConnectOutcome.Connected : ColituAutoConnectOutcome.Failed;
            }
            catch (ColituPlanRequiredException)
            {
                // Auto-connect now starts before the plan is loaded; a second try can't help.
                LogConnection("Auto-connect skipped: no active plan");
                return ColituAutoConnectOutcome.NothingToConnect;
            }
            catch (ColituDevicePausedException)
            {
                // Never connect a paused device by itself; the home screen asks the user.
                LogConnection("Auto-connect skipped: this device is paused");
                return ColituAutoConnectOutcome.NothingToConnect;
            }
            catch (Exception ex)
            {
                LogConnection($"Auto-connect attempt {round} failed: {ex.Message}");
                if (_userDisconnected)
                {
                    return ColituAutoConnectOutcome.NotAttempted;
                }
                if (round == 2)
                {
                    return ColituAutoConnectOutcome.Failed;
                }
                await Task.Delay(TimeSpan.FromSeconds(8));
                if (_userDisconnected || Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting)
                {
                    return ColituAutoConnectOutcome.NotAttempted;
                }
            }
        }
        return ColituAutoConnectOutcome.Failed;
    }

    public ColituVpnStatus GetStatus() => Status;

    public TimeSpan GetConnectionDuration()
    {
        return Status == ColituVpnStatus.Connected && ConnectedAt != null
            ? DateTimeOffset.Now - ConnectedAt.Value
            : TimeSpan.Zero;
    }

    public ColituVpnServer? GetSelectedServer() => SelectedServer;

    public string? GetLastError() => LastError;

    public void SelectServer(ColituVpnServer server, bool whitelist = false) => SetSelection(server, whitelist);

    public void SelectAuto() => SetSelection(null);

    /// <param name="whitelist">true / false sets the virtual-row flag; null keeps it while the same server stays selected (a switch).</param>
    private void SetSelection(ColituVpnServer? server, bool? whitelist = null)
    {
        SelectedServer = server;
        _session = _session with
        {
            SelectedServerId = server?.Id,
            SelectedWhitelist = server != null && (whitelist ?? (_session.SelectedWhitelist && string.Equals(_session.SelectedServerId, server.Id, StringComparison.OrdinalIgnoreCase))),
            SelectionMode = server == null ? ColituServerSelectionModes.Best : ColituServerSelectionModes.Manual
        };
        SaveState();
    }

    public async Task UpdatePreferencesAsync(ColituVpnPreferences preferences)
    {
        if (preferences.AdBlockEnabled != _session.Preferences.AdBlockEnabled)
        {
            // The user's switch: a pause from dead servers starts over.
            ColituAdBlock.Health.Reset();
        }
        _session = _session with { Preferences = preferences.Normalize() };
        SaveState();

        if (!_session.Preferences.KillSwitchEnabled)
        {
            await ReleaseKillSwitchWithStrictRouteAsync("kill switch turned off");
        }
        else if (Status == ColituVpnStatus.Connected)
        {
            await ApplyKillSwitchForConnectedTunnelAsync();
        }

        if (_coreReady && Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting))
        {
            await ApplyRuntimePreferencesAsync(_session.Preferences);
        }
    }

    /// <summary>Starts or stops launching Colitu when the user signs in to Windows.</summary>
    public async Task SetLaunchAtStartupAsync(bool enabled)
    {
        _config.GuiItem.AutoRun = enabled;
        await ConfigHandler.SaveConfig(_config);
        await AutoStartupHandler.UpdateTask(_config);
    }

    public bool LaunchAtStartup => _config.GuiItem.AutoRun;

    /// <summary>
    /// A crash or forced shutdown while connected leaves Windows pointing at the
    /// dead local proxy, which cuts the internet. Undo that before anything else.
    /// </summary>
    public async Task RecoverFromPreviousRunAsync()
    {
        // The API's last good addresses: with the kill switch held the system resolver is blocked
        // and nothing else would find the panel.
        ColituPinnedHosts.LoadSaved(Utils.GetConfigPath(PinnedHostsFile));
        try
        {
            await RecoverKillSwitchAsync();
            if (KillSwitchEngaged || _previousRunStatus is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting)
            {
                // Held from the last run (or just released after it): the system resolver is
                // blocked or not back yet, so the first panel call at start-up failed ("no such
                // host") and the account and plan stayed unloaded until the next connect pinned the
                // addresses. Pin them now (DoH from this app is allowed).
                // Not disposed: the refresh may go on in the background (RefreshAppPinsAsync).
                var budget = new CancellationTokenSource(TimeSpan.FromSeconds(4));
                await RefreshAppPinsAsync(budget.Token);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.RecoverKillSwitchAsync", ex);
        }
        try
        {
            await EnsureCoreReadyAsync();
            var wasActive = _previousRunStatus is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting;
            if (!wasActive && _config.SystemProxyItem.SysProxyType != ESysProxyType.ForcedChange)
            {
                return;
            }

            LogConnection($"Recovering after unclean exit (saved status={_previousRunStatus}, proxy={_config.SystemProxyItem.SysProxyType})");
            KillOrphanCoreProcesses();
            await SysProxyHandler.UpdateSysProxy(_config, true);
            if (_config.SystemProxyItem.SysProxyType == ESysProxyType.ForcedChange)
            {
                _config.SystemProxyItem.SysProxyType = ESysProxyType.ForcedClear;
                await ConfigHandler.SaveConfig(_config);
            }
            await RestoreRoutingPreferenceAsync();
            ConnectedAt = null;
            SetStatus(ColituVpnStatus.Disconnected);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.RecoverFromPreviousRunAsync", ex);
        }
    }

    /// <summary>
    /// Windows is signing out or shutting down: stop the core and hand the system
    /// proxy back, otherwise the next boot starts with Windows pointing at a dead
    /// local proxy until Colitu runs again. Blocks for at most a few seconds.
    /// </summary>
    public void CleanupForSessionEnd()
    {
        try
        {
            // Without this the watchdog sees the stopped core as a dropped tunnel and starts
            // reconnecting (proxy, TUN) while Windows is shutting down.
            // The watchdog keeps running: shutdown can still be cancelled (an app refusing to
            // close), and the next connection must be watched again. It ignores a stopped tunnel.
            _userDisconnected = true;
            _connectCts?.Cancel();
            SetStatus(ColituVpnStatus.Disconnected);
            Task.Run(async () =>
            {
                await StopCoreAsync();
                await SysProxyHandler.UpdateSysProxy(_config, true);
                await RestoreProxyPreferenceAsync();
                // Windows is shutting down on purpose: not a crash, so the next boot starts open.
                await ReleaseKillSwitchAsync("Windows session ending");
            }).Wait(TimeSpan.FromSeconds(6));
            LogConnection("Session ending: core stopped and system proxy restored");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.CleanupForSessionEnd", ex);
        }
    }

    /// <summary>Stops the tunnel on sign-out and forgets cached connection settings.</summary>
    public async Task ForgetAccountAsync()
    {
        // Also after a failed reconnect (Error): the kill switch may still hold the internet
        // closed and the background retry loop must stop.
        if (Status != ColituVpnStatus.Disconnected || ColituKillSwitchHold.DisconnectOnExit(Status, KillSwitchEngaged))
        {
            await DisconnectAsync();
        }
        DeleteConfigCache();
        DeleteRecoverySet();
        // The kept ping targets are this account's server addresses.
        _pingRouteTargets = [];
        try
        {
            File.Delete(PingTargetsPath());
        }
        catch
        {
            // Best effort.
        }
        _session = _session with { RecoveryAttemptAt = null, RecoveryAttemptUser = null, AdaptiveConnect3Remote = null, MeasureTargets = null, MeasureRuns = null };
        ColituAdaptiveConnect3.SetRemote(false);
        try
        {
            // The imported transports carry this account's server credentials.
            await ConfigHandler.RemoveServersViaSubid(_config, ColituSubId, false);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.ForgetAccountAsync", ex);
        }
        _lastServers = [];
        _multihopRoutes = [];
        _pings.Clear();
        _reachability.Clear();
        Rotation = null;
        SelectedServer = null;
        ConnectedServer = null;
    }

    // ── Health watch: keep the tunnel working ──────────────────────────────
    private void StartWatchdog()
    {
        // Every second: cheap (is the core running?); the traffic checks keep their own pace.
        _watchdog = new Timer(_ => _ = WatchdogTickAsync(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Microsoft.Win32.SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == Microsoft.Win32.PowerModes.Resume && Status == ColituVpnStatus.Connected)
            {
                _ = VerifyAfterResumeAsync();
            }
        };
        // Wi-Fi ↔ Ethernet, another Wi-Fi network, a USB modem: the core stays bound to the adapter
        // it started on and keeps sending into the old one. Windows raises several events per change
        // (our own TUN adapter too), so act once things have settled.
        _networkChangeDebounce = new Timer(_ => _ = OnNetworkSettledAsync(), null, Timeout.Infinite, Timeout.Infinite);
        NetworkChange.NetworkAddressChanged += (_, _) => _networkChangeDebounce?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
    }

    private async Task WatchdogTickAsync()
    {
        // The timer fires every second while a probe can take up to 14 s: one tick at a time,
        // or two overlapping ticks would both start an automatic reconnect.
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            return;
        }
        try
        {
            await WatchdogCheckAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.Watchdog", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    /// <summary>A connected tunnel nobody else is changing right now.</summary>
    private bool CanHeal() => Status == ColituVpnStatus.Connected && _connectionLock.CurrentCount > 0 && !_autoReconnecting && !_userDisconnected;

    private async Task WatchdogCheckAsync()
    {
        if (!CanHeal())
        {
            return;
        }
        // Both processes: with Xray behind a sing-box TUN front, the front can die while Xray
        // (and every probe through its loopback inbound) keeps answering, and the TUN routes
        // that kept traffic in the tunnel are gone. OnCoreExited may have skipped it while a
        // check was running, so the tick looks for it too.
        if (!CoreManager.Instance.IsCoreRunning || CoreManager.Instance.HasPreCoreExited)
        {
            await RecoverTunnelAsync("VPN core stopped unexpectedly", coreStopped: true);
            return;
        }

        await WatchTrafficAsync(Environment.TickCount64);
    }

    private bool CanWatch() => CanHeal();

    /// <summary>detection_ms: from the first missed round of an outage to the watcher's verdict that the path is dead.</summary>
    private void TrackDetection(bool missWhileOnline, bool healthy, ColituWatchAction action, long roundStarted)
    {
        if (healthy)
        {
            _firstMissTick = 0;
            _lastDetectMs = null;
            return;
        }
        if (missWhileOnline && _firstMissTick == 0)
        {
            _firstMissTick = roundStarted;
        }
        if (action is ColituWatchAction.PrimaryDead or ColituWatchAction.Reconnect or ColituWatchAction.SpareCarries && _firstMissTick > 0)
        {
            var detected = Environment.TickCount64 - _firstMissTick;
            ColituInsights.Instance.Observe("detection_ms", detected);
            _lastDetectMs = (int)Math.Clamp(detected, 0, ColituAcSpec.MaxMs);
            _firstMissTick = -1;
        }
    }

    private async Task OnWatchHealthyAsync(long now)
    {
        _failedChecks = 0;
        _offlineVerdicts = 0;
        _offlineNoticeShown = false;
        _waitingForNetwork = false;
        if (await CheckAdBlockDnsAsync(now))
        {
            return;
        }
        // Every 30 s, and on every check while the resolver is silent.
        if (_failedDnsChecks > 0 || now - _lastDnsCheckAt >= 30_000)
        {
            _lastDnsCheckAt = now;
            await CheckTunnelDnsAsync();
        }
    }

    /// <summary>
    /// Ad blocking on: are its DoH servers still answering through the tunnel? Three silent checks
    /// pause it and the core is rebuilt with normal DNS, so a dead resolver no longer takes every name
    /// lookup (and so the whole internet) down; a recheck every 10 minutes brings it back. True when
    /// the core was rebuilt (the tick ends there).
    /// </summary>
    private async Task<bool> CheckAdBlockDnsAsync(long now)
    {
        var preferences = Preferences;
        var health = ColituAdBlock.Health;
        if (!preferences.AdBlockEnabled || !AdBlockAvailable || !health.Due(now))
        {
            return false;
        }
        var (port, credentials) = TunnelCheckTarget();
        var answered = await ColituAdBlock.AnyServerAnswersAsync(ColituAdBlockDohServers, port, credentials, TimeSpan.FromSeconds(6));
        if (!CanHeal())
        {
            return false;
        }
        var change = health.Record(answered, Environment.TickCount64);
        if (change == ColituAdBlockChange.None)
        {
            if (!answered && !health.Paused)
            {
                LogConnection($"Ad-blocking DNS did not answer ({health.Misses}/{ColituAdBlockHealth.MissesToPause})");
            }
            return false;
        }
        var paused = change == ColituAdBlockChange.Paused;
        LogConnection(paused
            ? "Ad-blocking DNS servers do not answer; ad blocking paused, normal DNS until they are back"
            : "Ad-blocking DNS servers answer again; ad blocking back on");
        await ApplyRuntimePreferencesAsync(preferences);
        await TryRestartCoreAsync(paused ? "ad-blocking DNS paused" : "ad-blocking DNS back");
        Notice?.Invoke(paused ? "warn.adBlockPaused" : "info.adBlockBack");
        return true;
    }

    private Task OnWatchOfflineAsync()
    {
        if (!_offlineNoticeShown)
        {
            _offlineNoticeShown = true;
            LogConnection("No internet outside the tunnel either; keeping the tunnel and waiting for the connection to return");
            Notice?.Invoke("warn.noInternet");
        }
        return Task.CompletedTask;
    }

    /// <summary>3 misses, no spare: Hysteria2 switches transport; TCP restarts the core, then reconnects.</summary>
    private async Task OnWatchPrimaryDeadAsync(string detail)
    {
        if (_activeTransport == "hysteria2")
        {
            await OnHysteriaStalledAsync(detail);
            return;
        }
        await RecoverTunnelAsync($"tunnel carries no traffic: {detail}", deferAs: ColituWatchAction.PrimaryDead);
    }

    private async Task OnWatchReconnectAsync(string detail)
    {
        if (_watch.SpareDeadUnreplaced)
        {
            LogConnection($"The primary misses behind a dead spare ({detail}); reconnecting");
            await OnTunnelLostAsync(fresh: true);
            return;
        }
        // A spare on another server dying at the same time points at this computer's network
        // (or a frozen app), not at the primary's server: it is kept.
        var spareOnOtherServer = _sparePlan is { NextServerId.Length: > 0 } plan
            && !string.Equals(plan.NextServerId, ConnectedServer?.Id, StringComparison.OrdinalIgnoreCase);
        await RecoverTunnelAsync($"both paths carry no traffic: {detail}", deferAs: ColituWatchAction.Reconnect, spareOnOtherServer: spareOnOtherServer);
    }

    private async Task AllowSpareServerAsync(ColituSpareServer spare)
    {
        _killSwitchServers ??= [];
        _killSwitchServers.AddRange(spare.Items.Select(item => (item.Item.Address ?? "", item.Item.Port, item.Protocol)));
        _killSwitchPortHopping |= spare.Items.Any(item => UsesPortHopping(item.Item));
        if (KillSwitchEngaged)
        {
            await ApplyKillSwitchForConnectedTunnelAsync();
        }
    }

    private Task<bool> ReloadCoreForSpareAsync(string reason) => TryRestartCoreAsync(reason);



    // ── Adaptive Connect 2.0: mid-session watcher, spare probe, spare swap ──
    /// <summary>A check through a working tunnel answers in well under a second; 3 s is a miss.</summary>
    private static readonly TimeSpan WatchProbeTimeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Every 5 s for the first 90 s after the connect, then every 30 s (every transport). With a spare
    /// the primary alone (colitu-verify) and the normal path are checked at once; see <see cref="ColituTunnelWatch"/>.
    /// Between the rounds the spare's own health is probed and a replacement swapped in when quiet.
    /// </summary>
    private async Task WatchTrafficAsync(long now)
    {
        SampleTraffic(now);
        var sinceConnect = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.Zero;
        if (now - _lastTrafficCheckAt < (long)ColituTunnelWatch.Interval(sinceConnect, _watch.Confirming).TotalMilliseconds)
        {
            await WatchSpareAsync(now);
            return;
        }
        _lastTrafficCheckAt = now;
        var roundStarted = Environment.TickCount64;
        var (port, credentials) = TunnelCheckTarget();
        var verify = _verifyInbound;
        var normalTask = ProbeThroughLocalProxyAsync(port, 1, roundTimeout: WatchProbeTimeout, credentials: credentials);
        var primaryTask = verify == null ? null
            : ProbeThroughLocalProxyAsync(verify.Port, 1, roundTimeout: WatchProbeTimeout, credentials: new NetworkCredential(verify.User, verify.Password));
        var normal = await normalTask;
        var primary = primaryTask == null ? null : await primaryTask;
        if (!CanWatch())
        {
            return;
        }
        var miss = !normal.Success || primary is { Success: false };
        var online = !miss || await InternetReachableDirectAsync();
        if (!CanWatch())
        {
            return;
        }
        var action = _watch.Round(primary?.Success, normal.Success, online);
        TrackDetection(miss && online, !miss, action, roundStarted);
        var detail = primary is { Success: false } ? primary.Detail : normal.Detail;
        if (miss && action == ColituWatchAction.None)
        {
            LogConnection($"Tunnel check missed (primary {(primary == null ? "-" : primary.Success ? "ok" : "miss")} {_watch.PrimaryMisses}/{ColituTunnelWatch.MissesForDead}, normal {(normal.Success ? "ok" : "miss")} {_watch.NormalMisses}/{ColituTunnelWatch.MissesForDead}): {detail}");
        }
        switch (action)
        {
            case ColituWatchAction.None:
                if (normal.Success)
                {
                    await OnWatchHealthyAsync(now);
                }
                return;
            case ColituWatchAction.Offline:
                await OnWatchOfflineAsync();
                return;
            case ColituWatchAction.SpareCarries:
                OnSpareCarries();
                return;
            case ColituWatchAction.PrimaryDead:
                await OnWatchPrimaryDeadAsync(detail);
                return;
            case ColituWatchAction.Reconnect:
                await OnWatchReconnectAsync(detail);
                return;
        }
    }

    /// <summary>
    /// The primary is dead and the warm spare carries the traffic: no reconnect. The primary is marked
    /// for the next connect; the spare's server and transport become the remembered good ones (they lead it).
    /// </summary>
    private void OnSpareCarries()
    {
        var plan = _sparePlan;
        var serverId = ConnectedServer?.Id;
        var now = DateTimeOffset.UtcNow;
        if (plan == null)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "recovery",
            NodeId = NodeIdOf(ConnectedServer),
            Protocol = _activeTransport,
            ToProtocol = plan.Protocol,
            Outcome = "ok",
            Reason = "timeout",
            Ms = _lastDetectMs ?? 0,
            DetectMs = _lastDetectMs ?? 0,
            Spare = true
        });
        var shortMark = _adaptive.MarkMidSessionStall(_networkKey, serverId, _activeTransport, now, provisional: true);
        LogConnection($"{serverId}/{_activeTransport} is dead, the warm spare {plan.ServerId}/{plan.Protocol} carries the traffic; it leads the next connect{(shortMark ? " (proven here: short penalty)" : "")}");
        NoteFlap("the warm spare took over");
        if (plan.ServerId is { Length: > 0 } spareServer)
        {
            _adaptive.RememberGoodServer(_networkKey, spareServer, now);
            _adaptive.RememberGoodTransport(_networkKey, spareServer, plan.Protocol, now);
        }
        SaveState();
    }

    /// <summary>
    /// Spare health probe while the primary is healthy (60 s for a UDP spare, 180 s for a TCP one);
    /// 2 misses while online: a replacement by the spare rules, swapped in when the tunnel is quiet.
    /// </summary>
    private async Task WatchSpareAsync(long now)
    {
        if (_pendingSpare != null)
        {
            await TrySwapSpareAsync(now);
            return;
        }
        var plan = _sparePlan;
        var spareVerify = _spareVerifyInbound;
        if (plan == null || spareVerify == null || _watch.PrimaryMisses > 0 || _watch.PrimaryDeclaredDead || _watch.SpareDeadUnreplaced
            || now - _lastSpareProbeAt < (long)ColituSpareHealth.Interval(plan.Protocol).TotalMilliseconds)
        {
            return;
        }
        _lastSpareProbeAt = now;
        var probe = await ProbeThroughLocalProxyAsync(spareVerify.Port, 1, roundTimeout: TimeSpan.FromSeconds(5), credentials: new NetworkCredential(spareVerify.User, spareVerify.Password));
        if (!CanWatch() || !ReferenceEquals(plan, _sparePlan))
        {
            return;
        }
        var online = probe.Success || await InternetReachableDirectAsync();
        LogConnection(probe.Success ? $"spare probe ok: {Describe(plan)} in {probe.LatencyMs} ms" : $"spare probe miss: {Describe(plan)} ({probe.Detail})");
        if (!_spareHealth.Probe(probe.Success, online))
        {
            return;
        }
        var replacement = await FindReplacementSpareAsync(plan);
        if (replacement == null)
        {
            _watch.SpareDeadUnreplaced = true;
            LogConnection($"spare replaced: nothing can replace {Describe(plan)} (dead); keeping it, 2 primary misses reconnect");
            return;
        }
        _pendingSpare = replacement;
        ResetSpareSwapDeferral();
        await TrySwapSpareAsync(now);
    }

    /// <summary>A dead spare's replacement: another ranked server first (not the dead spare's), then the primary's own server.</summary>
    private async Task<ColituSparePlan?> FindReplacementSpareAsync(ColituSparePlan dead)
    {
        var primary = await ConfigHandler.GetDefaultServer(_config);
        var primaryProtocol = _activeTransport;
        var serverId = ConnectedServer?.Id;
        if (primary == null || primaryProtocol == null)
        {
            return null;
        }
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { SpareKey(dead.ServerId, dead.Protocol) };
        var config = new ColituVpnConfigResponse { ServerId = serverId, Server = ConnectedServer };
        if (IsAutoSelection)
        {
            var now = DateTimeOffset.UtcNow;
            foreach (var candidate in RankedServers().Where(item => item.Id is { Length: > 0 } id
                && !string.Equals(id, serverId, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(id, dead.NextServerId, StringComparison.OrdinalIgnoreCase)
                && !_adaptive.IsPenalized(_networkKey, id, now)).Take(2))
            {
                if (await FetchSpareServerAsync(candidate, CancellationToken.None) is not { } fetched)
                {
                    continue;
                }
                _spareServer = fetched;
                if (PlanSpare(primaryProtocol, primary, _currentProfiles, config, ConnectedServer, excluded) is { NextServerId: not null } plan)
                {
                    return plan;
                }
            }
        }
        _spareServer = null;
        return PlanSpare(primaryProtocol, primary, _currentProfiles, config, ConnectedServer, excluded);
    }

    private void ResetSpareSwapDeferral()
    {
        _spareSwapDeferredSince = 0;
        _spareSwapDeferKey = null;
    }

    /// <summary>
    /// Swaps the pending spare in by reloading the core: at once when the tunnel carried under 10 KB in
    /// the last 10 s (or the traffic is unknown), after 2 minutes of deferral also under 32 KB
    /// (<see cref="ColituSpareHealth.SwapDeferral"/>). The log says why only when the reason changes.
    /// </summary>
    private async Task TrySwapSpareAsync(long now)
    {
        var next = _pendingSpare;
        if (next == null)
        {
            return;
        }
        var bytes = TrafficInWindow();
        var deferredFor = _spareSwapDeferredSince == 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(now - _spareSwapDeferredSince);
        var decision = ColituSpareHealth.SwapDeferral(bytes < 0 ? null : bytes, deferredFor);
        if (!decision.Now)
        {
            if (_spareSwapDeferredSince == 0)
            {
                _spareSwapDeferredSince = now;
            }
            if (_spareSwapDeferKey != decision.Key)
            {
                _spareSwapDeferKey = decision.Key;
                LogConnection($"spare swap deferred: {decision.Reason}");
            }
            return;
        }
        if (decision.Key == "light")
        {
            LogConnection($"spare swap: {decision.Reason}");
        }
        ResetSpareSwapDeferral();
        var old = _sparePlan;
        _pendingSpare = null;
        if (next.NextServerId != null && _spareServer is { } spareServer)
        {
            await AllowSpareServerAsync(spareServer);
        }
        _sparePlan = next;
        _spareHealth.Reset();
        LogConnection($"spare replaced: {(old == null ? "none" : Describe(old))} → {Describe(next)} ({next.Reason}; the old one missed {ColituSpareHealth.MissesForDead} probes)");
        if (!await ReloadCoreForSpareAsync("spare replaced") && !_userDisconnected)
        {
            await OnTunnelLostAsync();
        }
    }

    private void SampleTraffic(long now)
    {
        var bytes = ColituNetwork.PhysicalBytes();
        if (bytes < 0)
        {
            return;
        }
        _trafficSamples.Enqueue((now, bytes));
        while (_trafficSamples.Count > 0 && now - _trafficSamples.Peek().Tick > 15_000)
        {
            _trafficSamples.Dequeue();
        }
    }

    /// <summary>Bytes over the physical adapter in the last 10 s; -1 when unknown (counts as quiet).</summary>
    private long TrafficInWindow()
    {
        var samples = _trafficSamples.ToArray();
        if (samples.Length < 2)
        {
            return -1;
        }
        var latest = samples[^1];
        var start = samples.LastOrDefault(sample => latest.Tick - sample.Tick >= (long)ColituSpareHealth.QuietWindow.TotalMilliseconds, samples[0]);
        return Math.Max(0, latest.Bytes - start.Bytes);
    }

    private const int HysteriaStallChecks = ColituTunnelWatch.MissesForDead;
    private static readonly TimeSpan TransportSwitchMinInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Hysteria2 stopped carrying traffic in the middle of a session (Russian mobile networks
    /// throttle long-lived UDP flows). With the internet still there, the transport is demoted on
    /// this server and network for 6 hours and the same server is reconnected with the next transport,
    /// silently (one log line, no notice), at most once a minute. Without internet the usual
    /// recovery decides (it tells the user and waits).
    /// </summary>
    private async Task OnHysteriaStalledAsync(string detail)
    {
        if (!await InternetReachableDirectAsync())
        {
            await RecoverTunnelAsync($"tunnel carries no traffic: {detail}");
            return;
        }
        if (!CanHeal() || !ShouldSwitchTransport(_lastTransportSwitch, DateTimeOffset.UtcNow))
        {
            // Switched less than a minute ago: the verdict stays (one miss short), so the switch
            // happens as soon as the gap ends instead of after three more misses.
            _watch.Defer(ColituWatchAction.PrimaryDead);
            return;
        }
        _lastTransportSwitch = DateTimeOffset.UtcNow;
        var server = ConnectedServer;
        var shortMark = _adaptive.MarkMidSessionStall(_networkKey, server?.Id, "hysteria2", DateTimeOffset.UtcNow, provisional: false);
        SaveState();
        LogConnection($"Hysteria2 stalled mid-session ({HysteriaStallChecks} checks, last: {detail}); demoted on this server and network for {(shortMark ? "90 s (proven here: short penalty)" : "6 hours")}, switching to the next transport");
        await SwitchTransportAsync(server, detail);
    }

    /// <summary>At most one automatic transport switch per <see cref="TransportSwitchMinInterval"/>.</summary>
    internal static bool ShouldSwitchTransport(DateTimeOffset? lastSwitch, DateTimeOffset now) =>
        lastSwitch == null || now - lastSwitch.Value >= TransportSwitchMinInterval;

    /// <summary>
    /// Reconnects to <paramref name="server"/> (the node the tunnel ran through) without a notice;
    /// the stall mark puts the demoted transport last. When that fails, the usual automatic
    /// reconnect takes over (with its notices: the tunnel is down then).
    /// </summary>
    private async Task SwitchTransportAsync(ColituVpnServer? server, string? detail = null)
    {
        if (Interlocked.Exchange(ref _autoReconnectBusy, 1) == 1)
        {
            return;
        }
        // "Best server" ranks again: the server that just worked on this network comes first
        // (unless it is penalized), and a failure moves on to the next one.
        var target = IsAutoSelection ? null
            : server is { IsMultihop: false, Id.Length: > 0 } ? server
            : SelectedServer ?? FindServer(_session.SelectedServerId);
        var failed = false;
        var transportBefore = _activeTransport;
        StartRecovery(detail ?? "no traffic");
        _autoReconnecting = true;
        try
        {
            if (Preferences.KillSwitchEnabled && !KillSwitchEngaged)
            {
                // Before the core goes down: nothing may leave outside the tunnel meanwhile.
                await EngageKillSwitchAsync("switching transport");
            }
            await _connectionLock.WaitAsync();
            try
            {
                if (_userDisconnected)
                {
                    return;
                }
                SetStatus(ColituVpnStatus.Reconnecting);
                await StopCoreAsync();
                await ConnectCoreAsync(target, quick: true);
                failed = Status != ColituVpnStatus.Connected;
            }
            finally
            {
                _connectionLock.Release();
            }
        }
        catch (Exception ex)
        {
            failed = true;
            LogConnection($"Transport switch did not connect: {ex.Message}");
        }
        finally
        {
            _autoReconnecting = false;
            Interlocked.Exchange(ref _autoReconnectBusy, 0);
        }
        if (!_userDisconnected)
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, !failed);
            if (!failed)
            {
                CompleteRecovery(true);
            }
        }
        if (failed && !_userDisconnected)
        {
            await OnTunnelLostAsync(fresh: true);
        }
    }

    /// <summary>
    /// The tunnel stopped carrying traffic. First look outside the tunnel which part broke:
    /// with no internet at all nothing can be fixed (keep the tunnel, tell the user, wait); when
    /// only the server is unreachable a restart can't help (reconnect, the panel may move to
    /// another node); otherwise restart the core on the same server and transport (a second or
    /// two), and only when that does not help, reconnect from scratch (next transport).
    /// </summary>
    /// <param name="deferAs">The watcher verdict this recovery answers; when nothing could be done now, it is kept for the next miss.</param>
    /// <param name="spareOnOtherServer">The warm spare that died with the primary ran on another server.</param>
    /// <param name="dropReason">The reason the drop and recovery events carry instead of the one read from <paramref name="reason"/> (a recovery after the computer woke up).</param>
    private async Task RecoverTunnelAsync(string reason, bool coreStopped = false, ColituWatchAction? deferAs = null, bool spareOnOtherServer = false, string? dropReason = null)
    {
        if (!ColituNetwork.HasPhysicalNetwork())
        {
            if (deferAs is { } noNetwork)
            {
                _watch.Defer(noNetwork);
            }
            if (!_waitingForNetwork)
            {
                _waitingForNetwork = true;
                LogConnection($"{reason}; no network adapter is connected, waiting for the network");
            }
            return;
        }
        _waitingForNetwork = false;
        LogConnection(reason);
        StartRecovery(coreStopped ? null : reason, coreStopped ? "core_crash" : dropReason);
        _pendingDropReason = coreStopped ? "core_crash" : dropReason ?? ColituAcSpec.ReasonOfText(reason);
        if (coreStopped)
        {
            NoteDrop("core_crash");
        }
        if (!coreStopped)
        {
            var path = await DiagnosePathAsync();
            if (!CanHeal())
            {
                if (deferAs is { } cannotHeal)
                {
                    _watch.Defer(cannotHeal);
                }
                return;
            }
            // Three "offline" verdicts in a row (about a minute) while an adapter is connected: the
            // check itself may be what is blocked, so the restart goes ahead anyway.
            if (path == ColituPathState.Offline && ++_offlineVerdicts < 3)
            {
                if (deferAs is { } offline)
                {
                    _watch.Defer(offline);
                }
                LogConnection("No internet outside the tunnel either; keeping the tunnel and waiting for the connection to return");
                if (!_offlineNoticeShown)
                {
                    _offlineNoticeShown = true;
                    Notice?.Invoke("warn.noInternet");
                }
                return;
            }
            _offlineVerdicts = 0;
            if (path == ColituPathState.ServerUnreachable)
            {
                // Not the transport's fault: no stall mark, and fresh settings from the panel
                // (which can move to a healthy node) instead of the cached ones for this server.
                LogConnection("The server does not answer outside the tunnel either; reconnecting");
                NoteFlap("the server stopped answering");
                _pendingDropReason = dropReason ?? "timeout";
                await OnTunnelLostAsync(fresh: true);
                return;
            }
        }
        if (Preferences.KillSwitchEnabled && !KillSwitchEngaged)
        {
            // Before the core goes down for the restart: nothing may leave outside the tunnel meanwhile.
            await EngageKillSwitchAsync("restarting the VPN core");
        }
        // After a watcher verdict one short check is enough (the paths were just seen dead); the
        // full two-round check cost about 11 s before the reconnect could start.
        if (await TryRestartCoreAsync(reason, quick: !coreStopped) || _userDisconnected)
        {
            if (_userDisconnected)
            {
                ColituInsights.Instance.AbandonRecovery();
            }
            else if (Status == ColituVpnStatus.Connected)
            {
                CompleteRecovery(true);
                if (!coreStopped && NoteFlap("a core restart brought it back"))
                {
                    // A restart keeps the same transport: it would freeze again, restart, freeze, for
                    // as long as the session lasts. Now demoted, the reconnect starts on another one.
                    LogConnection($"{_activeTransport} keeps freezing on this network; switching transport");
                    _ = SwitchTransportAsync(ConnectedServer, "transport keeps freezing");
                }
            }
            return;
        }
        if (_activeTransport != null)
        {
            // Only with the internet there outside the tunnel: an outage is nobody's fault.
            var bothPathsDead = deferAs == ColituWatchAction.Reconnect;
            if (await InternetReachableDirectAsync())
            {
                // Primary and spare (another transport) died together: the server or the path to it,
                // not this transport. Marking it put the worst transport first once the outage ended.
                var shortMark = MarkTransportAfterRestart(internetDirect: true, bothPathsDead)
                    && _adaptive.MarkMidSessionStall(_networkKey, ConnectedServer?.Id, _activeTransport, DateTimeOffset.UtcNow, provisional: true);
                if (bothPathsDead && spareOnOtherServer)
                {
                    LogConnection($"Both paths died, the spare on another server too: the network, not server {ConnectedServer?.Id}; server kept");
                }
                if (ShouldLeaveServerAfterRestart(IsAutoSelection, internetDirect: true, bothPathsDead, spareOnOtherServer) && ConnectedServer?.Id is { } deadServer)
                {
                    // Primary and spare carried nothing and a restart did not help: the reconnect
                    // tried this server's transports first (about 9 s) before the next server.
                    _adaptive.Penalize(_networkKey, deadServer, DateTimeOffset.UtcNow);
                    LogConnection($"Server {deadServer} carried nothing after a restart; penalized for 30 minutes, the reconnect starts on the next server");
                }
                SaveState();
                LogConnection(!MarkTransportAfterRestart(internetDirect: true, bothPathsDead)
                    ? $"Transport {_activeTransport} and the warm spare carried nothing together; the transport is not marked"
                    : shortMark
                    ? $"Transport {_activeTransport} stalled; proven here: short penalty, it goes last on this server and network for 90 s"
                    : $"Transport {_activeTransport} stalled; it goes last on this server and network for 10 minutes (6 h once another transport carries traffic here)");
            }
            else
            {
                LogConnection($"Transport {_activeTransport} carried nothing, but there is no internet outside the tunnel either; not marked");
            }
        }
        LogConnection("Restarting the core did not bring traffic back; reconnecting");
        await OnTunnelLostAsync();
    }

    /// <summary>
    /// Automatic mode leaves a server whose primary and spare both died mid-session and a core
    /// restart did not bring back, while the internet works outside the tunnel. Only the primary
    /// dead (no spare): its server's other transports come first, as before. A picked server is
    /// kept, and so is the server when the spare ran on another server: two servers dying at once is
    /// this computer's network. Same rule on Android and Linux.
    /// </summary>
    internal static bool ShouldLeaveServerAfterRestart(bool automatic, bool internetDirect, bool bothPathsDead, bool spareOnOtherServer = false) =>
        automatic && internetDirect && bothPathsDead && !spareOnOtherServer;

    /// <summary>
    /// The transport gets a stall mark after a failed restart only when the internet works outside the
    /// tunnel and it died alone: primary and spare dead together is the server's or the path's fault.
    /// </summary>
    internal static bool MarkTransportAfterRestart(bool internetDirect, bool bothPathsDead) => internetDirect && !bothPathsDead;

    /// <summary>Russian and foreign addresses that accept TCP connections (Yandex, Google, OpenDNS; no Cloudflare, throttled in Russia).</summary>
    // Port 443 only: sing-box's strict route refuses port 53 outside the tunnel ("access denied").
    private static readonly (string Name, IPAddress Address, int Port)[] PathReferences =
    [
        ("yandex-dns", IPAddress.Parse("77.88.8.8"), 443),
        ("yandex", IPAddress.Parse("77.88.55.242"), 443),
        ("opendns", IPAddress.Parse("208.67.222.222"), 443),
        ("google", IPAddress.Parse("8.8.8.8"), 443),
    ];

    /// <summary>
    /// TCP connects outside the tunnel (pinned to the physical adapter) to the server and to
    /// <see cref="PathReferences"/>; logged, so a drop can be told apart afterwards too.
    /// </summary>
    private async Task<ColituPathState> DiagnosePathAsync()
    {
        try
        {
            var index = ColituNetwork.PhysicalInterfaceIndex();
            if (index == null)
            {
                // Not pinned (PPPoE, mobile broadband) the connects would go through the dead tunnel.
                return ColituPathState.Reachable;
            }
            var server = await CurrentServerEndpointAsync();
            var serverCheck = server is { } endpoint
                ? ColituLatency.ConnectMsAsync(endpoint.Address, endpoint.Port, index, 3000)
                : Task.FromResult<int?>(null);
            var references = PathReferences.Select(item => ColituLatency.ConnectMsAsync(item.Address, item.Port, index, 3000)).ToArray();
            await Task.WhenAll(references.Append(serverCheck));
            var answers = PathReferences.Select((item, i) => (item.Name, Ms: references[i].Result)).ToList();
            if (server != null)
            {
                answers.Insert(0, ("server", serverCheck.Result));
            }
            LogConnection("Direct path check (outside the tunnel): "
                + string.Join(", ", answers.Select(item => $"{item.Name}={(item.Ms is { } ms ? $"{ms} ms" : "no answer")}")));
            return ClassifyPath(server != null, serverCheck.Result, references.Select(task => task.Result));
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.DiagnosePath", ex);
            return ColituPathState.Reachable;
        }
    }

    /// <summary>
    /// Whether any <see cref="PathReferences"/> address answers outside the tunnel (pinned to the
    /// physical adapter). True when that can't be checked (no physical adapter index).
    /// </summary>
    private static async Task<bool> InternetReachableDirectAsync()
    {
        if (!ColituNetwork.HasPhysicalNetwork())
        {
            return false;
        }
        var index = ColituNetwork.PhysicalInterfaceIndex();
        if (index == null)
        {
            return true;
        }
        var checks = PathReferences.Select(item => ColituLatency.ConnectMsAsync(item.Address, item.Port, index, 2500)).ToList();
        while (checks.Count > 0)
        {
            var done = await Task.WhenAny(checks);
            if (await done != null)
            {
                return true;
            }
            checks.Remove(done);
        }
        return false;
    }

    internal static ColituPathState ClassifyPath(bool serverKnown, int? serverMs, IEnumerable<int?> referenceMs)
    {
        var internet = referenceMs.Any(ms => ms != null) || (serverKnown && serverMs != null);
        if (!internet)
        {
            return ColituPathState.Offline;
        }
        return serverKnown && serverMs == null ? ColituPathState.ServerUnreachable : ColituPathState.Reachable;
    }

    /// <summary>
    /// The current server's address and the TCP port of its transport. Null for Hysteria2: it
    /// is UDP, and it is chosen exactly where TCP to the server may be blocked, so a TCP check
    /// would call a working server unreachable.
    /// </summary>
    private async Task<IPEndPoint?> CurrentServerEndpointAsync()
    {
        var profile = await ConfigHandler.GetDefaultServer(_config);
        if (profile == null || profile.ConfigType == EConfigType.Hysteria2
            || !IPAddress.TryParse(profile.Address, out var address) || !ColituLatency.IsPublic(address))
        {
            return null;
        }
        return profile.Port is > 0 and < 65536 ? new IPEndPoint(address, profile.Port) : null;
    }

    /// <summary>
    /// Restarts the core with the profile it already runs: new connections to the server, the
    /// adapter that carries the internet now, a fresh DNS client. True when traffic flows again
    /// (or when a connect, switch or disconnect took over meanwhile).
    /// </summary>
    /// <param name="quick">
    /// One short check round: after a network change the transport may simply not work on the new
    /// network (a mobile operator blocking it), and the connect that follows a failure picks another.
    /// </param>
    private async Task<bool> TryRestartCoreAsync(string reason, bool quick = false) =>
        await TryRestartCoreOutcomeAsync(reason, quick) != ColituCoreRestartOutcome.Failed;

    /// <summary>
    /// Same as <see cref="TryRestartCoreAsync"/>, but tells a restart that ran apart from one that
    /// was skipped (lock busy, not connected, cancelled): callers that need the new core must not
    /// treat a skip as done.
    /// </summary>
    private async Task<ColituCoreRestartOutcome> TryRestartCoreOutcomeAsync(string reason, bool quick = false)
    {
        if (!await _connectionLock.WaitAsync(0))
        {
            return ColituCoreRestartOutcome.Skipped;
        }
        var token = CancellationToken.None;
        try
        {
            if (Status != ColituVpnStatus.Connected || _userDisconnected)
            {
                return ColituCoreRestartOutcome.Skipped;
            }
            // Disconnect, a server switch and Windows shutting down cancel it like a connect.
            var attempt = _connectCts = new CancellationTokenSource();
            token = attempt.Token;
            SetStatus(ColituVpnStatus.Reconnecting);
            LogConnection($"Restarting the VPN core on the same server ({reason})");
            _lastCoreMessage = null;
            await StopCoreAsync();
            ResetDirectConnections();
            await ReloadCoreAsync(token);
            var probe = quick
                ? await VerifyConnectionActiveAsync(ConnectedServer, 1, token, TimeSpan.FromSeconds(5))
                : await VerifyConnectionActiveAsync(ConnectedServer, 2, token);
            if (token.IsCancellationRequested || _userDisconnected)
            {
                // The user's action, waiting for the lock, takes it from here.
                return ColituCoreRestartOutcome.Skipped;
            }
            if (!probe.Success)
            {
                return ColituCoreRestartOutcome.Failed;
            }
            await SettleCslAsync(ConnectedServer, token);
            _failedChecks = 0;
            _failedDnsChecks = 0;
            SetStatus(ColituVpnStatus.Connected);
            CheckCslStillRunning();
            CheckGeckoStillRunning();
            LogConnection("VPN core restarted; traffic flows again");
            Notice?.Invoke("info.reconnected");
            return ColituCoreRestartOutcome.Restarted;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            LogConnection("VPN core restart cancelled");
            if (_userDisconnected)
            {
                // Windows is shutting down (or the user disconnected): no core may stay behind.
                await StopCoreAsync();
            }
            return ColituCoreRestartOutcome.Skipped;
        }
        catch (Exception ex)
        {
            LogConnection($"VPN core restart failed: {ex.Message}");
            return ColituCoreRestartOutcome.Failed;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// In TUN mode apps resolve names through the core's DNS (DoH over the tunnel). That
    /// connection can hang while the tunnel itself still carries traffic, and then every app
    /// waits for names. Ask the core's resolver directly; three silences in a row restart the core.
    /// </summary>
    private async Task CheckTunnelDnsAsync()
    {
        if (!_config.TunModeItem.EnableTun)
        {
            return;
        }
        var answered = await ColituNetwork.TunnelDnsAnswersAsync(TimeSpan.FromSeconds(5));
        if (answered == null)
        {
            return;
        }
        if (answered.Value)
        {
            if (!_dnsCheckWorks || _failedDnsChecks > 0)
            {
                LogConnection("Tunnel DNS answers");
            }
            _dnsCheckWorks = true;
            _failedDnsChecks = 0;
            return;
        }
        // Never answered in this session: the check can't reach the resolver here, which says
        // nothing about the apps.
        if (!_dnsCheckWorks || !CanHeal())
        {
            return;
        }
        if (++_failedDnsChecks < 3)
        {
            LogConnection($"Tunnel DNS did not answer ({_failedDnsChecks}/3)");
            return;
        }
        _failedDnsChecks = 0;
        // Per 10 minutes: a restart, then a reconnect; after that only wait, so a resolver that
        // keeps failing can't restart the tunnel every minute.
        var now = DateTimeOffset.UtcNow;
        if (now - _dnsRecoveryWindowStart > TimeSpan.FromMinutes(10))
        {
            _dnsRecoveryWindowStart = now;
            _dnsRecoveries = 0;
        }
        if (++_dnsRecoveries > 2)
        {
            if (_dnsRecoveries == 3)
            {
                LogConnection("Tunnel DNS keeps failing; no further restarts for a while");
            }
            return;
        }
        if (_dnsRecoveries == 1)
        {
            if (!await TryRestartCoreAsync("tunnel DNS stopped answering"))
            {
                if (!_userDisconnected)
                {
                    await OnTunnelLostAsync();
                }
                return;
            }
            // The restart's HTTP probe sends names to the server and never asks this resolver.
            if (_userDisconnected || Status != ColituVpnStatus.Connected
                || await ColituNetwork.TunnelDnsAnswersAsync(TimeSpan.FromSeconds(5)) != false)
            {
                return;
            }
            _dnsRecoveries = 2;
        }
        if (CanHeal())
        {
            LogConnection("Tunnel DNS still does not answer; reconnecting");
            await OnTunnelLostAsync();
        }
    }

    /// <summary>The access network was replaced: the old client network no longer describes this PC.</summary>
    private void ForgetClientNetwork()
    {
        var old = _session.ClientNetwork;
        if (string.IsNullOrEmpty(old))
        {
            return;
        }
        _session = _session with { ClientNetwork = null };
        SaveState();
        LogConnection($"access network replaced, client network {old} unknown until the next server list");
    }

    private async Task OnNetworkSettledAsync()
    {
        if (KillSwitchHeldAfterFailure && !_userDisconnected && _connectionLock.CurrentCount > 0
            && _hold.TakeNetworkRetry(ColituNetwork.PhysicalNetworkFingerprint()))
        {
            // Fail-closed after a failed connect: a new network (another Wi-Fi, the adapter came
            // back) gets one automatic retry; the internet stays closed until it connects.
            LogConnection("Network changed while the kill switch holds after a failed connect; retrying once");
            try
            {
                await ConnectSavedAsync();
            }
            catch (Exception ex)
            {
                LogConnection($"Retry after the network change failed: {ex.Message}");
            }
            StatusChanged?.Invoke(Status);
            return;
        }
        if (!CanHeal())
        {
            return;
        }
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            // A check is running: look again once it is done.
            _networkChangeDebounce?.Change(TimeSpan.FromSeconds(3), Timeout.InfiniteTimeSpan);
            return;
        }
        try
        {
            var bound = _config.CoreBasicItem.BindInterface;
            var physical = ColituNetwork.PhysicalInterfaceName();
            var network = ColituNetwork.PhysicalNetworkFingerprint();
            var adapterChanged = bound.IsNotEmpty() && physical != null && !string.Equals(physical, bound, StringComparison.OrdinalIgnoreCase);
            // The same adapter on another network (home Wi-Fi to a phone hotspot): the old
            // connections, the tunnel's DNS connection among them, are dead, yet nothing failed
            // yet. Until 2.8.3 the app kept saying "protected" for up to 90 s without names.
            var networkChanged = network != null && _verifiedNetwork != null && !string.Equals(network, _verifiedNetwork, StringComparison.Ordinal);
            if (!CanHeal() || physical == null || (!adapterChanged && !networkChanged))
            {
                return;
            }
            LogConnection(adapterChanged
                ? $"Network changed ({bound} -> {physical}); moving the tunnel to the new adapter"
                : $"Network changed on {physical} (new address or gateway); restarting the tunnel there");
            // Marks from now on belong to the new network. Its ISP (client network) is only learnt at the
            // next server list fetched with the VPN off; until then it is the "unknown network" key, not the old ISP's.
            ForgetClientNetwork();
            _linkKind = null;
            _networkKey = CurrentNetworkKey();
            if (!await TryRestartCoreAsync("network changed", quick: true) && !_userDisconnected)
            {
                _pendingDropReason = "network_change";
                await OnTunnelLostAsync();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.NetworkChanged", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    /// <param name="fresh">Ask the panel for settings first: the server itself is unreachable, so the cached ones point at it.</param>
    private async Task OnTunnelLostAsync(bool fresh = false)
    {
        if (_userDisconnected)
        {
            return;
        }
        var dropReason = _pendingDropReason ?? "other";
        _pendingDropReason = null;
        NoteDrop(dropReason);
        if (Preferences.KillSwitchEnabled && await EngageKillSwitchAsync("tunnel lost"))
        {
            Notice?.Invoke("info.killSwitch");
        }
        await AutoReconnectAsync(fresh);
    }

    private async Task VerifyAfterResumeAsync()
    {
        // Not a fixed delay: a slow Wi-Fi that joins late would make the tunnel look dead and be rebuilt for nothing.
        var sinceWake = Stopwatch.StartNew();
        TimeSpan? upSince = null;
        while (true)
        {
            var networkUp = ColituNetwork.HasPhysicalNetwork() && ColituNetwork.HasDefaultRoute();
            upSince = networkUp ? upSince ?? sinceWake.Elapsed : null;
            if (ColituResumeWait.ShouldCheck(sinceWake.Elapsed, upSince is { } since ? sinceWake.Elapsed - since : null) || _userDisconnected)
            {
                if (!networkUp)
                {
                    LogConnection($"Resume: the network is still not up after {sinceWake.Elapsed.TotalSeconds:0} s; checking the tunnel anyway");
                }
                break;
            }
            await Task.Delay(ColituResumeWait.PollInterval);
        }
        // One check at a time with the watchdog, or both could start a reconnect.
        if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
        {
            return;
        }
        try
        {
            if (!CanHeal())
            {
                return;
            }
            var (port, credentials) = TunnelCheckTarget();
            var probe = await ProbeThroughLocalProxyAsync(port, credentials: credentials);
            if (!probe.Success && CanHeal())
            {
                // Connections to the server died while the computer slept.
                await RecoverTunnelAsync($"Tunnel check after resume failed: {probe.Detail}", dropReason: ColituAcSpec.ResumeReason);
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituVpnService.VerifyAfterResume", ex);
        }
        finally
        {
            Interlocked.Exchange(ref _watchdogBusy, 0);
        }
    }

    /// <summary>The tunnel is back after a recovery: recovery_ms, and a protocol switch when another transport carries it now.</summary>
    private void FinishRecovery(string? transportBefore)
    {
        CompleteRecovery(true);
        if (transportBefore != null && _activeTransport != null
            && !string.Equals(transportBefore, _activeTransport, StringComparison.OrdinalIgnoreCase))
        {
            NoteProtocolSwitch(transportBefore, _activeTransport, true);
        }
    }

    // ── Telemetry events (POST /client/ac-events): the counters and the events share these hooks ──
    /// <summary>The panel's node id of a server (lower-case UUID); null for a multihop route (its id is not a node).</summary>
    private static string? NodeIdOf(ColituVpnServer? server) =>
        server is { IsMultihop: false } ? ColituAcSpec.NodeId(server.Id) : null;

    /// <summary>
    /// The active transport died mid-session: a drop right after the connect, or a second one within
    /// 15 minutes, demotes it on this server and network for 30 minutes (see <see cref="ColituFlapGuard"/>).
    /// True when it is demoted now.
    /// </summary>
    private bool NoteFlap(string why)
    {
        var connectedFor = ConnectedAt is { } at ? DateTimeOffset.Now - at : TimeSpan.MaxValue;
        if (!_flaps.Drop(_networkKey, ConnectedServer?.Id, _activeTransport, connectedFor, DateTimeOffset.UtcNow))
        {
            return false;
        }
        LogConnection($"{_activeTransport} on {ConnectedServer?.Id} dropped {(connectedFor == TimeSpan.MaxValue ? "" : $"{(int)connectedFor.TotalSeconds} s after connecting ")}({why}): it goes last on this network for 30 minutes");
        return true;
    }

    /// <summary>The tunnel was lost without the user asking: one counter and one drop event per outage.</summary>
    private void NoteDrop(string reason)
    {
        _lastDropReason = reason;
        if (!ColituInsights.Instance.UnexpectedDisconnect())
        {
            return;
        }
        var minutes = ConnectedAt is { } at ? (int)Math.Max(0, (DateTimeOffset.Now - at).TotalMinutes) : 0;
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "drop",
            NodeId = NodeIdOf(ConnectedServer),
            Protocol = _activeTransport,
            Reason = reason,
            Minutes = minutes
        });
    }

    /// <summary>A recovery starts (when none is open): remembers what failed, for the recovery event at its end.</summary>
    private void StartRecovery(string? failureText, string? reason = null)
    {
        if (!ColituInsights.Instance.BeginRecovery())
        {
            return;
        }
        _recNode = NodeIdOf(ConnectedServer);
        _recProtocol = _activeTransport;
        _recReason = reason ?? (failureText != null ? ColituAcSpec.ReasonOfText(failureText) : _lastDropReason ?? "other");
        _recDetectMs = _lastDetectMs;
    }

    /// <summary>The recovery ended (working again, or given up): recovery counters, recovery_ms and the recovery event.</summary>
    private void CompleteRecovery(bool success, bool spare = false)
    {
        var elapsed = ColituInsights.Instance.EndRecovery(success);
        if (elapsed == null)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "recovery",
            NodeId = _recNode ?? NodeIdOf(ConnectedServer),
            Protocol = _recProtocol,
            ToProtocol = _activeTransport,
            Outcome = success ? "ok" : "fail",
            Reason = _recReason,
            Ms = ColituAcSpec.ClampMs(elapsed),
            DetectMs = _recDetectMs,
            Spare = spare
        });
        _recNode = _recProtocol = null;
        _recDetectMs = null;
    }

    private void NoteProtocolSwitch(string? from, string? to, bool success)
    {
        var flap = ColituInsights.Instance.ProtocolSwitch(from, to, success, DateTimeOffset.UtcNow);
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "switch",
            Protocol = from,
            ToProtocol = to,
            Outcome = success ? "ok" : "fail",
            Flap = flap
        });
    }

    /// <summary>
    /// One event per connection attempt, of any mode: the manual pick of a server too.
    /// first_try: the first server and transport that were tried carried traffic, without a fallback.
    /// </summary>
    private void EmitConnectEvent(bool success, long ms, bool automatic, ColituVpnServer? target, Exception? failure)
    {
        var reason = failure == null ? null : ColituAcSpec.ReasonOf(failure);
        if (reason == "other" && failure is ColituConnectException { InnerException: null })
        {
            // Every transport answered nothing: the only thing known is that no traffic came back.
            reason = "timeout";
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "connect",
            NodeId = (success ? NodeIdOf(ConnectedServer) : null) ?? _attemptNodeId ?? NodeIdOf(target),
            Protocol = success ? _activeTransport : _attemptProtocol,
            Outcome = success ? "ok" : "fail",
            Reason = reason,
            Ms = ColituAcSpec.ClampMs(ms),
            FirstTry = success && !_connectFallback,
            Mode = automatic ? "auto" : "manual",
            Engine = automatic ? _attemptEngine : null,
            // Dropped by the queue unless the panel set features.fp_events.
            Fingerprint = success
                ? (_activeFingerprint is { } active && string.Equals(active.Protocol, _activeTransport, StringComparison.OrdinalIgnoreCase) ? active.Fingerprint : null)
                : _attemptFingerprint
        });
    }

    /// <summary>Automatic mode's choice against the best measured candidate (once per automatic connect).</summary>
    private void EmitChoiceEvent(IReadOnlyList<ColituVpnServer> ranked)
    {
        if (ColituAdaptiveConnect.ChoiceOf(ranked, _pings, _networkKey, DateTimeOffset.UtcNow) is not { } choice)
        {
            return;
        }
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "choice",
            NodeId = choice.ChosenId,
            Ms = choice.ChosenMs,
            BestNodeId = choice.BestId,
            BestMs = choice.BestMs,
            Mode = "auto"
        });
    }

    /// <summary>The panel's network token (empty when none), for the events.</summary>
    internal string InsightNetworkToken => CurrentNetworkToken() ?? "";

    /// <summary>wifi, ethernet, cellular, other.</summary>
    internal string InsightNetworkType => ColituAcSpec.NetworkType(_linkKind ?? ColituNetwork.LinkKind());

    private async Task AutoReconnectAsync(bool fresh = false)
    {
        if (Interlocked.Exchange(ref _autoReconnectBusy, 1) == 1)
        {
            return;
        }
        _autoReconnecting = true;
        var transportBefore = _activeTransport;
        StartRecovery(null);
        try
        {
            for (var attempt = 1; attempt <= 3 && !_userDisconnected; attempt++)
            {
                try
                {
                    // First quickly (cached settings if the panel is slow); then fresh ones from the panel.
                    await ReconnectAsync(quick: attempt == 1 && !fresh);
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                        FinishRecovery(transportBefore);
                    }
                    return;
                }
                catch (ColituPlanRequiredException)
                {
                    // Nothing to reconnect to until the plan is renewed: don't keep the internet closed.
                    await ReleaseKillSwitchAsync("no active plan");
                    Notice?.Invoke("err.noPlan");
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    // Another device took this plan's place: no reconnect until the user decides.
                    _userDisconnected = true;
                    Notice?.Invoke("paused.notice");
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Automatic reconnect attempt {attempt} failed: {ex.Message}");
                    await Task.Delay(TimeSpan.FromSeconds(attempt * 3));
                    if (Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting || _connectionLock.CurrentCount == 0)
                    {
                        // The user connected (or is connecting) meanwhile: the next attempt would cancel
                        // that connect or tear the new tunnel down.
                        LogConnection("Automatic reconnect stopped: a connect started meanwhile");
                        return;
                    }
                }
            }

            if (_userDisconnected)
            {
                return;
            }

            CompleteRecovery(false);
            LastError = Loc.I["err.reconnectFailed"];
            SetStatus(ColituVpnStatus.Error);
            Notice?.Invoke("err.reconnectFailed");

            // With the kill switch holding the connection closed, keep retrying in
            // the background so the internet returns as soon as the VPN can. "Best server" moves
            // on each time: the servers that failed are penalized on this network and rank last
            // (the oldest penalty first), so the retries walk down the list instead of hitting
            // the same node every 20 s. A server the user picked stays the target.
            while (!_userDisconnected && KillSwitchEngaged && Status == ColituVpnStatus.Error)
            {
                await Task.Delay(TimeSpan.FromSeconds(20));
                if (_userDisconnected || !KillSwitchEngaged || Status != ColituVpnStatus.Error || _connectionLock.CurrentCount == 0)
                {
                    continue;
                }
                try
                {
                    await ReconnectAsync();
                    if (Status == ColituVpnStatus.Connected)
                    {
                        Notice?.Invoke("info.reconnected");
                    }
                    return;
                }
                catch (ColituPlanRequiredException)
                {
                    await ReleaseKillSwitchAsync("no active plan");
                    Notice?.Invoke("err.noPlan");
                    return;
                }
                catch (ColituDevicePausedException)
                {
                    _userDisconnected = true;
                    Notice?.Invoke("paused.notice");
                    return;
                }
                catch (Exception ex)
                {
                    LogConnection($"Background reconnect failed: {ex.Message}");
                    if (!_userDisconnected)
                    {
                        SetStatus(ColituVpnStatus.Error);
                    }
                }
            }
        }
        finally
        {
            Interlocked.Exchange(ref _autoReconnectBusy, 0);
            _autoReconnecting = false;
        }
    }

    // ── Kill switch ────────────────────────────────────────────────────────
    // The Colitu kill-switch service (ColituKillSwitchService.exe, LocalSystem) owns persistent WFP
    // filters: a crash of this app or of the core leaves the internet closed. Builds without the
    // service (or a stopped service) fall back to the old dynamic WFP session in this process,
    // which Windows removes when the process dies, and say so.

    private enum KillSwitchBackend
    {
        None,
        Service,
        Dynamic
    }

    private readonly ColituKillSwitch _dynamicKillSwitch = new();
    private readonly ColituKillSwitchClient _killSwitchService = new();
    private readonly SemaphoreSlim _killSwitchLock = new(1, 1);
    private volatile bool _serviceArmed;
    private bool _killSwitchFallbackWarned;
    private bool _killSwitchProxyWarned;
    /// <summary>Server endpoints of the current connection attempt (address, port, transport).</summary>
    private List<(string Address, int Port, string Protocol)>? _killSwitchServers;
    /// <summary>A transport of the current attempt hops over a UDP port range (Hysteria2 mport).</summary>
    private bool _killSwitchPortHopping;
    /// <summary>Fail-closed rules: what a failed or cancelled connect does with the kill switch (ColituKillSwitchHold).</summary>
    private readonly ColituKillSwitchHold _hold;

    bool IColituKillSwitchControl.Engaged => KillSwitchEngaged;

    Task IColituKillSwitchControl.ReleaseAsync(string reason) => ReleaseKillSwitchAsync(reason);

    /// <summary>The cores' bootstrap resolvers (EnsureCoreReadyAsync): reachable outside the tunnel to find the DoH servers.</summary>
    private static readonly string[] BootstrapResolvers = ["1.1.1.1", "8.8.8.8"];

    /// <summary>Last good addresses of <see cref="PinnedAppHosts"/>, kept across runs (<see cref="ColituPinnedHosts.LoadSaved"/>).</summary>
    internal const string PinnedHostsFile = "colitu-pinned-hosts.json";

    /// <summary>
    /// Pins the app's hosts again (<see cref="PinnedAppHosts"/>). While the kill switch already
    /// blocks the system resolver and every host has addresses (saved or from earlier), the
    /// refresh goes on in the background: waiting for it only cost the resolver timeouts (4 s per
    /// connect after a crash or a reboot with auto-connect).
    /// </summary>
    private Task RefreshAppPinsAsync(CancellationToken token)
    {
        var hosts = PinnedAppHosts().Where(host => !string.IsNullOrWhiteSpace(host)).ToList();
        var refresh = ColituPinnedHosts.RefreshAsync(hosts, token);
        if (!ShouldAwaitPinRefresh(KillSwitchEngaged, hosts.All(host => ColituPinnedHosts.AddressesOf(host).Count > 0)))
        {
            _ = refresh.ContinueWith(task => _ = task.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
            return Task.CompletedTask;
        }
        return refresh;
    }

    /// <summary>A connect waits for the pin refresh unless the kill switch already blocks the resolver and every host is pinned.</summary>
    internal static bool ShouldAwaitPinRefresh(bool killSwitchEngaged, bool everyHostPinned) => !(killSwitchEngaged && everyHostPinned);

    /// <summary>Hosts the app itself calls while the kill switch is armed: the panel API and the update manifest.</summary>
    private static IEnumerable<string?> PinnedAppHosts()
    {
        // Every API base and list URL of the signed endpoint list: failover must never hit the kill switch.
        foreach (var url in ColituAuthService.Instance.PinnedUrls())
        {
            yield return Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : null;
        }
    }

    /// <summary>True while the kill switch is blocking traffic outside the VPN.</summary>
    public bool KillSwitchEngaged => _serviceArmed || _dynamicKillSwitch.IsEngaged;

    /// <summary>The internet stays blocked because Colitu closed while connected (crash, power loss).</summary>
    public bool KillSwitchHeldAfterCrash => _hold.HeldFromPreviousRun;

    /// <summary>The internet stays blocked because a connect failed (fail-closed), by hand or automatically after a crash.</summary>
    public bool KillSwitchHeldAfterFailure => _hold.HeldAfterFailure
        && Status is not (ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting);

    /// <summary>Fail-closed: whether a failed connect releases an armed kill switch (<see cref="ColituKillSwitchHold.ReleaseAfterFailure"/>).</summary>
    internal static bool ReleaseKillSwitchAfterFailure(bool killSwitchEnabled, bool devicePaused, bool planError)
        => ColituKillSwitchHold.ReleaseAfterFailure(killSwitchEnabled, devicePaused, planError);

    /// <summary>
    /// With the kill switch on, it stays armed for the whole session in both modes: from before the
    /// first packet of a connection until the user disconnects. In proxy mode that also means apps
    /// that ignore the system proxy have no internet while protected (the user is told once).
    /// </summary>
    private async Task ApplyKillSwitchForConnectedTunnelAsync()
    {
        if (Preferences.KillSwitchEnabled)
        {
            await EngageKillSwitchAsync(EffectiveTunMode ? "TUN session" : "proxy session");
        }
        else
        {
            // Called for a tunnel that is up (or about to be): a core without strict route is
            // restarted with it before the filters go, or the release waits for the lock.
            await ReleaseKillSwitchWithStrictRouteAsync("kill switch is off", coreUp: true);
        }
    }

    /// <summary>
    /// Arms (or re-arms with the current allow list) the kill switch. Re-arming replaces the
    /// filters in one WFP transaction, so there is no open moment between two allow lists.
    /// </summary>
    private async Task<bool> EngageKillSwitchAsync(string reason)
    {
        await _killSwitchLock.WaitAsync();
        try
        {
            var preferences = Preferences;
            var tun = EffectiveTunMode;
            // Known once this connection's settings are imported (the server's country decides the regional rule).
            var directRouting = _killSwitchServers != null && RussianSitesDirect();
            var arm = BuildKillSwitchArm(preferences, tun, _killSwitchServers, directRouting, BootstrapResolvers,
                keepAfterReboot: preferences.AutoConnectEnabled && LaunchAtStartup, portHopping: _killSwitchPortHopping);

            if (_killSwitchService.ServiceInstalled)
            {
                try
                {
                    var response = await _killSwitchService.ArmAsync(arm, reason);
                    if (response.Ok && response.Status?.Armed == true)
                    {
                        _serviceArmed = true;
                        if (_dynamicKillSwitch.IsEngaged)
                        {
                            _dynamicKillSwitch.Release();
                        }
                        LogConnection($"Kill switch armed by the service ({reason}; {response.Status.Filters} filters, cores={arm.CoreAccess}, endpoints={arm.Endpoints?.Count ?? 0}, split={arm.SplitMode})");
                        WarnProxyModeOnce(tun);
                        return true;
                    }
                    LogConnection($"Kill-switch service refused to arm: {response.Error}");
                }
                catch (Exception ex) when (ex is ColituKillSwitchUnavailableException or ArgumentException)
                {
                    LogConnection($"Kill-switch service unavailable: {ex.Message}");
                }
            }

            return EngageDynamicFallback(reason, preferences, tun);
        }
        finally
        {
            _killSwitchLock.Release();
        }
    }

    private bool EngageDynamicFallback(string reason, ColituVpnPreferences preferences, bool tun)
    {
        if (!_killSwitchFallbackWarned)
        {
            _killSwitchFallbackWarned = true;
            Notice?.Invoke("warn.killSwitchFallback");
        }
        if (_dynamicKillSwitch.IsEngaged)
        {
            return true;
        }
        var (splitMode, apps, _) = ColituSplitTunnel.KillSwitchEntries(preferences, tun);
        if (splitMode == Colitu.KillSwitch.KsProtocol.SplitOnly)
        {
            // The fallback can only block everything but a few programs: it can't express "only these apps".
            LogConnection($"Kill switch not engaged ({reason}): the in-app fallback can't do \"only selected apps use the VPN\"");
            return false;
        }
        try
        {
            var programs = new List<string>
            {
                Utils.GetBinPath("xray.exe", "xray"),
                Utils.GetBinPath("sing-box.exe", "sing_box"),
                // gecko-client (ColituGecko) dials out itself: permitted like the cores (the service does the same).
                ColituGecko.DefaultPath,
                Environment.ProcessPath ?? ""
            };
            programs.AddRange(apps);
            _dynamicKillSwitch.Engage(programs, preferences.KillSwitchAllowLan);
            LogConnection($"Kill switch engaged in the app, without the service ({reason}); it ends if the app closes");
            WarnProxyModeOnce(tun);
            return true;
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch could not be engaged: {ex.Message}");
            Notice?.Invoke("err.killSwitch");
            return false;
        }
    }

    private void WarnProxyModeOnce(bool tun)
    {
        if (!tun && !_killSwitchProxyWarned)
        {
            _killSwitchProxyWarned = true;
            Notice?.Invoke("warn.killSwitchProxy");
        }
    }

    private async Task ReleaseKillSwitchAsync(string reason)
    {
        await _killSwitchLock.WaitAsync();
        try
        {
            _hold.Released();
            if (_serviceArmed)
            {
                try
                {
                    var response = await _killSwitchService.DisarmAsync(reason);
                    _serviceArmed = !response.Ok;
                    LogConnection(response.Ok ? $"Kill switch released by the service ({reason})" : $"Kill-switch service could not disarm: {response.Error}");
                }
                catch (ColituKillSwitchUnavailableException ex)
                {
                    // The service is gone; its filters are persistent, so remove them here (the app is elevated).
                    LogConnection($"Kill-switch service unavailable while releasing ({ex.Message}); removing its filters directly");
                    try
                    {
                        new Colitu.KillSwitch.WfpFirewall().RemoveFilters();
                        _serviceArmed = false;
                    }
                    catch (Exception removeError)
                    {
                        LogConnection($"Removing the kill-switch filters failed: {removeError.Message}");
                    }
                }
            }
            if (_dynamicKillSwitch.IsEngaged)
            {
                _dynamicKillSwitch.Release();
                LogConnection($"Kill switch released ({reason})");
            }
        }
        finally
        {
            _killSwitchLock.Release();
        }
    }

    /// <summary>The kill switch held the internet closed since the last run; the planned auto-connect will not happen.</summary>
    public async Task ReleaseHeldKillSwitchAsync(string reason)
    {
        if (!await _hold.ReleaseHeldAsync(reason, Status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting))
        {
            return;
        }
        Notice?.Invoke("info.killSwitchRecovered");
        StatusChanged?.Invoke(Status);
    }

    /// <summary>
    /// The allow list for the kill-switch service. Before the server is known (or while its address
    /// is a host name) the cores get only the bootstrap resolvers or, for a host name, full access;
    /// direct routing (the regional rule, split tunnelling) needs the cores to reach anything.
    /// </summary>
    internal static Colitu.KillSwitch.KsArm BuildKillSwitchArm(ColituVpnPreferences preferences, bool tun,
        IEnumerable<(string Address, int Port, string Protocol)>? servers, bool directRouting, IEnumerable<string> resolvers, bool keepAfterReboot,
        bool portHopping = false)
    {
        preferences = preferences.Normalize();
        var endpoints = new List<Colitu.KillSwitch.KsEndpoint>();
        // Port hopping sends to any port of a range (20000-40000) and the service pins single
        // ports: the cores may reach anything (as for a host name); other apps stay blocked.
        var coreFull = directRouting || portHopping;
        foreach (var (address, port, protocol) in servers ?? [])
        {
            if (!Colitu.KillSwitch.KsValidator.TryParseHostAddress(address, out var ip) || port is < 1 or > 65535)
            {
                // The core resolves a host name itself: no address to pin the cores to.
                coreFull = true;
                continue;
            }
            endpoints.Add(new Colitu.KillSwitch.KsEndpoint
            {
                Ip = ip.ToString(),
                Port = port,
                Proto = protocol switch
                {
                    "hysteria2" => "udp",
                    // XHTTP can run over HTTP/3 (QUIC).
                    "vless-xhttp" => "any",
                    _ => "tcp"
                }
            });
        }
        foreach (var resolver in resolvers)
        {
            endpoints.Add(new Colitu.KillSwitch.KsEndpoint { Ip = resolver, Port = 53, Proto = "any" });
        }

        var (splitMode, apps, networks) = ColituSplitTunnel.KillSwitchEntries(preferences, tun);
        if (splitMode != Colitu.KillSwitch.KsProtocol.SplitOff)
        {
            // Split traffic is sent direct by the core itself.
            coreFull = true;
        }
        return new Colitu.KillSwitch.KsArm
        {
            AllowLan = preferences.KillSwitchAllowLan,
            CoreAccess = coreFull ? Colitu.KillSwitch.KsProtocol.CoreAccessFull : Colitu.KillSwitch.KsProtocol.CoreAccessEndpoints,
            Endpoints = coreFull ? [] : endpoints.DistinctBy(item => (item.Ip, item.Port, item.Proto)).Take(Colitu.KillSwitch.KsProtocol.MaxEndpoints).ToList(),
            SplitMode = splitMode,
            Apps = apps,
            Networks = networks,
            KeepAfterReboot = keepAfterReboot
        };
    }

    /// <summary>
    /// Start-up: the service still blocks from a run that ended without disarming. With auto-connect
    /// the next connection takes the filters over (re-arms them); otherwise they are removed and the
    /// user is told why the internet was blocked.
    /// </summary>
    private async Task RecoverKillSwitchAsync()
    {
        if (!_killSwitchService.ServiceInstalled)
        {
            return;
        }
        Colitu.KillSwitch.KsStatus? status;
        try
        {
            status = (await _killSwitchService.StatusAsync()).Status;
        }
        catch (ColituKillSwitchUnavailableException ex)
        {
            LogConnection($"Kill-switch service unavailable at start-up: {ex.Message}");
            return;
        }
        if (status is not { Armed: true })
        {
            return;
        }
        _serviceArmed = true;
        LogConnection($"The kill switch was still armed from the previous run (since {status.ArmedAt:u}, {status.Reason}, owner alive={status.OwnerAlive}, before boot={status.ArmedBeforeBoot})");
        var preferences = Preferences;
        // Runs before the session is loaded (StartAsync): ask the saved file. With HasSession this was
        // always false here, so the switch opened after every crash and stayed open until the
        // automatic connect armed it again.
        if (preferences.KillSwitchEnabled && preferences.AutoConnectEnabled && ColituAuthService.Instance.HasSavedSession)
        {
            _hold.HoldFromPreviousRun();
            Notice?.Invoke("info.killSwitchHeld");
            return;
        }
        await ReleaseKillSwitchAsync("previous run ended while armed; no auto-connect");
        Notice?.Invoke("info.killSwitchRecovered");
    }

    /// <summary>The core process ended by itself (crash, killed): close the gap now, then recover.</summary>
    private void OnCoreExited()
    {
        if (Status != ColituVpnStatus.Connected || _userDisconnected)
        {
            return;
        }
        LogConnection("The VPN core process exited unexpectedly");
        _ = Task.Run(async () =>
        {
            try
            {
                if (Preferences.KillSwitchEnabled)
                {
                    await EngageKillSwitchAsync("VPN core exited");
                }
                if (Interlocked.Exchange(ref _watchdogBusy, 1) == 1)
                {
                    // A check is running; the next tick sees the stopped core (main or pre-socks).
                    return;
                }
                try
                {
                    if (CanHeal())
                    {
                        await RecoverTunnelAsync("VPN core stopped unexpectedly", coreStopped: true);
                    }
                }
                finally
                {
                    Interlocked.Exchange(ref _watchdogBusy, 0);
                }
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituVpnService.OnCoreExited", ex);
            }
        });
    }

    /// <summary>The uninstaller (--colitu-cleanup): the service removes every Colitu WFP object, or this process does.</summary>
    public static void RemoveKillSwitchForUninstall()
    {
        var client = new ColituKillSwitchClient();
        try
        {
            var disarm = client.ServiceInstalled ? client.DisarmAsync("Colitu VPN uninstalled", purge: true) : null;
            if (disarm != null && disarm.Wait(TimeSpan.FromSeconds(10)) && disarm.Result.Ok)
            {
                Logging.SaveLog("Uninstall cleanup: kill-switch service removed its filters");
                return;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog($"Uninstall cleanup: kill-switch service unavailable ({ex.GetBaseException().Message})");
        }
        try
        {
            new Colitu.KillSwitch.WfpFirewall().RemoveAll();
            Logging.SaveLog("Uninstall cleanup: kill-switch filters removed directly");
        }
        catch (Exception ex)
        {
            Logging.SaveLog("Uninstall cleanup: removing kill-switch filters failed", ex);
        }
    }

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

    private async Task EnsureCoreReadyAsync()
    {
        if (_coreReady) return;
        await ConfigHandler.InitBuiltinDNS(_config);
        await ConfigHandler.InitBuiltinFullConfigTemplate(_config);
        await ProfileExManager.Instance.Init();
        await CoreManager.Instance.Init(_config, UpdateCoreMessageAsync);
        // v2rayN's built-in resolvers are Chinese; use global ones for the bootstrap of the encrypted DNS.
        _config.SimpleDNSItem ??= new SimpleDNSItem();
        _config.SimpleDNSItem.DirectDNS = "1.1.1.1,8.8.8.8";
        _config.SimpleDNSItem.BootstrapDNS = "1.1.1.1,8.8.8.8";
        // No hosts overrides: they only add DNS rules that sing-box 1.14 rejects without extra evaluate steps.
        _config.SimpleDNSItem.AddCommonHosts = false;
        _config.SimpleDNSItem.UseSystemHosts = false;
        _config.SimpleDNSItem.Hosts = "";
        // Info level makes the cores print every DNS lookup and connection (the user's browsing);
        // warnings and errors still show why the tunnel failed. No access log either.
        _config.CoreBasicItem.Loglevel = "warning";
        _config.CoreBasicItem.LogEnabled = false;
        // Certificates are always checked (Xray 26.6.22+ also refuses "allowInsecure"): an old or
        // edited settings file must not turn that off for every profile.
        _config.CoreBasicItem.DefAllowInsecure = false;
        // The local proxy has no password: it stays on 127.0.0.1, whatever an old or edited
        // settings file says (v2rayN's "allow LAN" would open it to everyone on the network).
        foreach (var inbound in _config.Inbound ?? [])
        {
            inbound.AllowLANConn = false;
        }
        // Hysteria2 is not an Xray protocol; it runs on the bundled sing-box core.
        _config.CoreTypeItem = CoreTypes(ColituSplitTunnel.NeedsSingBox(Preferences, EffectiveTunMode));
        // No declared bandwidth: Hysteria2 then uses BBR, as on Android. v2rayN's 100/100 Mbps
        // default selects Brutal, which sends at 100 Mbps whatever the line can carry; on slower
        // links that means heavy loss and stalls.
        _config.HysteriaItem ??= new HysteriaItem();
        _config.HysteriaItem.UpMbps = 0;
        _config.HysteriaItem.DownMbps = 0;
        // Port hopping (mport on the panel's hysteria2:// links): a new UDP port every 30 s, so a
        // mobile network that throttles one long-lived UDP flow never sees one. Both cores ignore
        // values under 5 s; a stale value from an old settings file must not slow or break the hops.
        _config.HysteriaItem.HopInterval = Global.Hysteria2DefaultHopInt;
        _coreReady = true;
    }

    /// <summary>
    /// Imports every transport offered by the panel for the selected location
    /// (primary first) and returns the matching v2rayN profiles in that order.
    /// </summary>
    private static readonly string[] ImportSchemes = ["vless://", "trojan://", "hysteria2://", "ss://"];

    private async Task<List<(ColituConfigCandidate Candidate, ProfileItem Profile)>> ImportConfigAsync(ColituVpnConfigResponse config, ColituVpnServer? server)
    {
        var candidates = config.Candidates;
        LogConnection($"Importing config for serverId={config.ServerId ?? server?.Id}, revision={config.Revision}, candidates={string.Join(",", candidates.Select(item => item.Protocol))}");
        if (candidates.Count == 0 || string.IsNullOrWhiteSpace(config.RawConfig))
        {
            throw new InvalidOperationException("Server config is not ready.");
        }

        // RawConfig is built locally from share links. Anything else must never reach v2rayN's
        // importer, whose fallbacks register unrecognised text as a full core config.
        if (config.RawConfig.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0)
            .Any(line => !ImportSchemes.Any(scheme => line.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))))
        {
            throw new InvalidOperationException("Server config could not be imported.");
        }
        var rawConfig = config.RawConfig;
        if (ChosenFingerprint() is { } fingerprint)
        {
            // FP-SPEC §4: the four TLS transports use the fingerprint learned for this network.
            rawConfig = ColituFingerprint.Apply(rawConfig, candidates, fingerprint);
            LogConnection($"uTLS fingerprint on this network: {fingerprint}");
        }
        var imported = await ConfigHandler.AddBatchServers(_config, rawConfig, ColituSubId, true);
        if (imported <= 0) throw new InvalidOperationException("Server config could not be imported.");

        var profiles = await AppManager.Instance.ProfileItems(ColituSubId) ?? [];
        var used = new HashSet<string>(StringComparer.Ordinal);
        var ordered = new List<(ColituConfigCandidate Candidate, ProfileItem Profile)>();
        foreach (var candidate in candidates)
        {
            var type = candidate.Protocol switch
            {
                "hysteria2" => EConfigType.Hysteria2,
                "vless-reality" or "vless-xhttp" or "vless-ws" or "vless-reality-relay" => EConfigType.VLESS,
                "trojan" => EConfigType.Trojan,
                "shadowsocks" => EConfigType.Shadowsocks,
                _ => (EConfigType?)null
            };
            // Both VLESS transports import as VLESS profiles; the network tells them apart.
            var wantedNetwork = candidate.Protocol switch { "vless-xhttp" => "xhttp", "vless-ws" => "ws", _ => null };
            var profile = profiles.FirstOrDefault(item => type != null && item.ConfigType == type && !used.Contains(item.IndexId)
                && (type != EConfigType.VLESS
                    || (wantedNetwork == null
                        ? !string.Equals(item.Network, "xhttp", StringComparison.OrdinalIgnoreCase) && !string.Equals(item.Network, "ws", StringComparison.OrdinalIgnoreCase)
                        : string.Equals(item.Network, wantedNetwork, StringComparison.OrdinalIgnoreCase))));
            if (profile == null) continue;
            used.Add(profile.IndexId);
            ordered.Add((candidate, profile));
        }

        if (ordered.Count == 0)
        {
            throw new InvalidOperationException("Imported server was not found in v2rayN profiles.");
        }

        if (ColituSplitTunnel.NeedsSingBox(Preferences, EffectiveTunMode) && ordered.Any(item => item.Candidate.Protocol != "vless-xhttp"))
        {
            // sing-box (which runs every transport while apps are split) has no XHTTP transport.
            var removed = ordered.RemoveAll(item => item.Candidate.Protocol == "vless-xhttp");
            if (removed > 0)
            {
                LogConnection("Split tunnelling by app: vless-xhttp skipped (sing-box has no XHTTP transport)");
            }
        }

        var serverId = config.ServerId ?? server?.Id;
        _serverOutageThisRound = false;
        _ipBlockedThisRound = false;
        _tlsGate?.Cancel();
        _tlsGate = null;
        _roundLatency = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        _roundTls = [];
        var lastGood = _adaptive.LastGoodTransport(_networkKey, serverId, DateTimeOffset.UtcNow);
        var offered = ordered.Select(item => item.Candidate.Protocol).ToList();
        _marksIgnored = ColituTransportOrder.MarksCoverAlmostAll(offered, protocol => StalledRecently(serverId, protocol));
        // Adaptive Connect 3.0: no memory of this network (no last good transport for this server),
        // so what worked for most devices here goes first, and the latency probe is skipped. Own
        // experience (a last good transport) and a round with ignored marks keep the usual order.
        if (ColituAdaptiveConnect3.HintedStartActive(_marksIgnored)
            && ColituNetworkHintsPolicy.HintedStart(ordered, item => item.Candidate.Protocol, HintedPreferredList(),
                protocol => StalledRecently(serverId, protocol) || HintedBlocked(protocol), lastGood,
                rest => rest.OrderBy(item => TransportRank(item.Candidate.Protocol, 0, StalledRecently(serverId, item.Candidate.Protocol),
                    hintedBlocked: HintedBlocked(item.Candidate.Protocol)))) is { } hinted)
        {
            LogConnection($"no memory of this network, starting with the hinted [{string.Join(", ", hinted.Select(item => item.Candidate.Protocol))}]");
            LogConnection($"Transport order: {string.Join(" > ", hinted.Select(item => item.Candidate.Protocol))} (hinted, no probe)");
            // No round probe here: the ip_blocked TLS probes run next to the first attempt and are only looked at
            // when it fails (a first attempt that works never waits for them).
            var tlsTargets = hinted.ToList();
            _tlsGate = new ColituTlsGate(cancel => ProbeRoundTlsAsync(tlsTargets, cancel));
            return PreferPicked(hinted, serverId);
        }
        // TLS probes of up to two ports run next to the TCP probe (at most 3 s more): a network that resets the
        // TLS handshake to this address on two ports blocks the server, not a transport.
        var tlsProbe = ProbeRoundTlsAsync(ordered);
        var latency = await MeasureTransportLatencyAsync(ordered);
        _roundLatency = latency;
        var tls = await tlsProbe;
        _serverOutageThisRound = ColituTransportOrder.ServerOutage(latency) && await InternetReachableDirectAsync();
        if (_serverOutageThisRound)
        {
            LogConnection("No transport of this server answers outside the tunnel while the internet does: a server outage, failed transports of this round are not marked");
        }
        else
        {
            NoteRoundTls(tls);
        }
        if (_marksIgnored)
        {
            var proven = _adaptive.ProvenOnNetwork(_networkKey, DateTimeOffset.UtcNow);
            LogConnection($"stall marks cover (almost) every transport ({string.Join(", ", offered.Where(protocol => StalledRecently(serverId, protocol)))}): a network problem, ignored for this round");
            ordered = ordered
                .OrderBy(item => ColituTransportOrder.IgnoredMarksTier(item.Candidate.Protocol,
                    protocol => string.Equals(lastGood, protocol, StringComparison.OrdinalIgnoreCase) || proven.Contains(protocol, StringComparer.OrdinalIgnoreCase),
                    protocol => StalledRecently(serverId, protocol), _failedThisConnect.Contains))
                .ThenBy(item => TransportRank(item.Candidate.Protocol, latency.GetValueOrDefault(LatencyKey(item), -1), false, false, HintedBlocked(item.Candidate.Protocol)))
                .ThenBy(item => latency.GetValueOrDefault(LatencyKey(item), int.MaxValue))
                .ToList();
        }
        else
        {
            ordered = ordered
                .OrderBy(item => TransportRank(item.Candidate.Protocol, latency.GetValueOrDefault(LatencyKey(item), -1),
                    StalledRecently(serverId, item.Candidate.Protocol),
                    string.Equals(lastGood, item.Candidate.Protocol, StringComparison.OrdinalIgnoreCase),
                    HintedBlocked(item.Candidate.Protocol)))
                .ThenBy(item => latency.GetValueOrDefault(LatencyKey(item), int.MaxValue))
                .ToList();
        }
        LogConnection($"Transport order: {string.Join(" > ", ordered.Select(item => $"{item.Candidate.Protocol}({LatencyText(latency, LatencyKey(item))})"))}");
        return PreferPicked(ordered, serverId);
    }

    /// <summary>The method picked on the home screen goes first; the automatic order stays behind it as fallback.</summary>
    private List<(ColituConfigCandidate Candidate, ProfileItem Profile)> PreferPicked(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> ordered, string? serverId)
    {
        var picked = Preferences.PreferredTransport;
        if (picked.Length == 0 && _lmLead is { } lead && string.Equals(lead.ServerId, serverId, StringComparison.OrdinalIgnoreCase)
            && !StalledRecently(serverId, lead.Protocol)
            && ordered.FindIndex(item => string.Equals(item.Candidate.Protocol, lead.Protocol, StringComparison.OrdinalIgnoreCase)) > 0)
        {
            // Adaptive Connect 4 chose this server with this protocol: it goes first here.
            LogConnection($"Adaptive Connect 4 chose {lead.Protocol} on this server: it goes first");
            ordered = ColituTransportChoice.PutFirst(ordered, item => item.Candidate.Protocol, lead.Protocol);
        }
        // Transports that keep freezing right after the connect on this network go last, before
        // the user's pick is applied: a pick that froze here twice is no longer forced first.
        var now = DateTimeOffset.UtcNow;
        var flapping = ordered.Where(item => _flaps.IsDemoted(_networkKey, serverId, item.Candidate.Protocol, now)).ToList();
        if (flapping.Count > 0 && flapping.Count < ordered.Count)
        {
            ordered = ordered.Except(flapping).Concat(flapping).ToList();
            LogConnection($"Dropped right after connecting here recently, tried last: {string.Join(", ", flapping.Select(item => item.Candidate.Protocol))}");
        }
        if (picked.Length > 0 && (StalledRecently(serverId, picked) || _flaps.IsDemoted(_networkKey, serverId, picked, now)))
        {
            LogConnection($"Connection method picked by the user ({picked}) stalled on this server and network recently; automatic order first, {picked} after it");
            return ordered;
        }
        var result = ColituTransportChoice.PutFirst(ordered, item => item.Candidate.Protocol, picked);
        if (picked.Length > 0)
        {
            LogConnection(result.Count > 0 && string.Equals(result[0].Candidate.Protocol, picked, StringComparison.OrdinalIgnoreCase)
                ? $"Connection method picked by the user goes first: {picked}"
                : $"Connection method picked by the user ({picked}) is not offered here; automatic order");
        }
        return result;
    }

    /// <summary>The key of a transport's endpoint in the round's latency map (protocol and port).</summary>
    private static string LatencyKey((ColituConfigCandidate Candidate, ProfileItem Profile) item) =>
        ColituTransportOrder.EndpointKey(item.Candidate.Protocol, item.Profile.Port);

    private static string LatencyText(Dictionary<string, int> latency, string key)
    {
        if (!latency.TryGetValue(key, out var ms)) return "udp";
        return ms < 0 ? "unreachable" : $"{ms} ms";
    }

    /// <summary>
    /// TCP connect time to each TCP transport's endpoint, two attempts in parallel, best of two, keyed by
    /// endpoint (<see cref="ColituTransportOrder.EndpointKey"/>): two endpoints of one protocol keep two values.
    /// Hysteria2 is UDP and has no cheap handshake, so it is not measured. -1 = no answer.
    /// </summary>
    private async Task<Dictionary<string, int>> MeasureTransportLatencyAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles)
    {
        var tasks = profiles
            .Where(item => item.Profile.ConfigType != EConfigType.Hysteria2)
            .Select(async item =>
            {
                var attempts = await Task.WhenAll(TcpConnectMsAsync(item.Profile.Address, item.Profile.Port), TcpConnectMsAsync(item.Profile.Address, item.Profile.Port));
                var reachable = attempts.Where(ms => ms >= 0).ToList();
                return (item.Candidate.Protocol, item.Profile.Port, Ms: reachable.Count > 0 ? reachable.Min() : -1);
            })
            .ToList();
        var measured = await Task.WhenAll(tasks);
        var result = ColituTransportOrder.EndpointLatency(measured);
        foreach (var (protocol, _, ms) in measured)
        {
            ColituInsights.Instance.AddEvent(new ColituAcEvent
            {
                Kind = "probe",
                NodeId = _attemptNodeId,
                Protocol = protocol,
                Outcome = ms >= 0 ? "ok" : "fail",
                Ms = ms >= 0 ? ms : null
            });
        }
        return result;
    }

    /// <summary>
    /// TLS-PROBE-SPEC §2: TLS probes of up to two endpoints of distinct ports among the TLS TCP transports, outside
    /// the tunnel (pinned to the physical adapter like the TCP probe), in parallel. The whole run ends 5.5 s after
    /// the round start, next to the TCP probe's 2.5 s: at most 3 s more. Never throws; empty when nothing was probed.
    /// </summary>
    private async Task<List<(string Protocol, ColituTlsResult Result)>> ProbeRoundTlsAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, CancellationToken cancel = default)
    {
        try
        {
            var picked = ColituIpBlock.PickEndpoints(profiles.Where(item => item.Profile.ConfigType != EConfigType.Hysteria2),
                item => item.Candidate.Protocol, item => item.Profile.Port);
            if (picked.Count == 0)
            {
                return [];
            }
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            budget.CancelAfter(ColituTlsProbe.ConnectTimeoutMs + ColituTlsProbe.HandshakeTimeoutMs);
            var index = ColituNetwork.PhysicalInterfaceIndex();
            var results = await Task.WhenAll(picked.Select(async item =>
                (item.Candidate.Protocol, Result: await ColituTlsProbe.ProbeHostAsync(item.Profile.Address, item.Profile.Port, item.Profile.Sni, index, requirePin: false, budget.Token))));
            return results.Where(item => item.Result != null).Select(item => (item.Protocol, item.Result!)).ToList();
        }
        catch (Exception ex)
        {
            LogConnection($"TLS probe failed ({ex.GetType().Name}); no ip_blocked check this round");
            return [];
        }
    }

    /// <summary>Applies the classifier to this round's TLS probes: ip_blocked skips the server (one probe event per port).</summary>
    private void NoteRoundTls(List<(string Protocol, ColituTlsResult Result)> tls)
    {
        _roundTls = tls.Select(item => item.Result).ToList();
        if (tls.Count == 0)
        {
            return;
        }
        var results = tls.Select(item => item.Result).ToList();
        var summary = string.Join(", ", tls.Select(item => $"{item.Protocol}:{item.Result.Port} {item.Result.Class} {item.Result.Ms} ms"));
        if (ColituIpBlock.IsBlocked(results))
        {
            _ipBlockedThisRound = true;
            LogConnection($"TLS probe: reset on two ports ({summary}): the network blocks this server's address (ip_blocked)");
            foreach (var (protocol, result) in tls)
            {
                // Dropped by the queue unless the panel set features.tls_probe_events.
                ColituInsights.Instance.AddEvent(ColituTlsProbe.Event(_attemptNodeId, protocol, result, measure: false));
            }
        }
        else if (ColituIpBlock.OneReset(results))
        {
            LogConnection($"TLS probe: one reset, not blocked ({summary})");
        }
    }

    private static async Task<int> TcpConnectMsAsync(string address, int port)
    {
        // Pinned to the physical adapter: during a reconnect the old tunnel's routes can still be
        // in place, and a connect through them timed the dying tunnel (1.3-2.2 s or "unreachable"
        // for every transport) instead of the server, which picked the wrong transport first.
        if (IPAddress.TryParse(address, out var ip) && ColituLatency.IsPublic(ip))
        {
            return await ColituLatency.ConnectMsAsync(ip, port, ColituNetwork.PhysicalInterfaceIndex()) ?? -1;
        }
        try
        {
            using var client = new TcpClient();
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2500));
            var watch = System.Diagnostics.Stopwatch.StartNew();
            await client.ConnectAsync(address, port, cts.Token);
            return (int)watch.ElapsedMilliseconds;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// Fixed order of the transports by how well they survive lossy links and censorship.
    /// Hysteria2 (QUIC) keeps working where TCP transports stall; Reality with the vision flow is
    /// the most robust TCP transport; Trojan and plain Shadowsocks are recognised by DPI the
    /// fastest, so they only follow. Measured latency only breaks ties.
    /// </summary>
    internal static int TransportPriority(string protocol) => protocol switch
    {
        "hysteria2" => 0,
        "vless-reality" => 1,
        "vless-xhttp" => 2,
        "trojan" => 3,
        "shadowsocks" => 4,
        "vless-reality-relay" => 5,
        "vless-ws" => 6,
        _ => 7
    };

    /// <summary>
    /// <see cref="TransportPriority"/>, with unreachable endpoints and transports that stalled
    /// recently moved to the back of the line for a while. The transport that last carried traffic
    /// on this server and network (<paramref name="lastGood"/>) goes first while it is reachable.
    /// </summary>
    /// <param name="hintedBlocked">The network hints call it blocked on this network (and it has not
    /// worked here in the last 24 h): it goes behind every other transport.</param>
    internal static int TransportRank(string protocol, int latencyMs, bool stalledRecently, bool lastGood = false, bool hintedBlocked = false)
    {
        if (lastGood && !stalledRecently && (latencyMs >= 0 || protocol == "hysteria2"))
        {
            return -1;
        }
        var rank = TransportPriority(protocol);
        if (latencyMs < 0 && protocol != "hysteria2")
        {
            rank += 10;
        }
        if (stalledRecently)
        {
            rank += 20;
        }
        if (hintedBlocked)
        {
            rank += 40;
        }
        return rank;
    }

    /// <summary>
    /// Stalled on this server on the current network, or on the network as a whole (it stalled on
    /// two servers there). Another network starts clean.
    /// </summary>
    private bool StalledRecently(string? serverId, string protocol) =>
        _adaptive.IsStalled(_networkKey, serverId, protocol, DateTimeOffset.UtcNow);

    /// <summary>A Hysteria2 profile whose share link carried a port range to hop over (mport=20000-40000).</summary>
    internal static bool UsesPortHopping(ProfileItem profile) =>
        profile.ConfigType == EConfigType.Hysteria2
        && profile.GetProtocolExtra().Ports is { Length: > 0 } ports
        && (ports.Contains('-') || ports.Contains(':') || ports.Contains(','));

    /// <summary>
    /// Starts the core with each candidate transport until traffic flows through
    /// one of them, then reports the observations back to the panel. With a
    /// <paramref name="serverBudget"/> (automatic mode) no further transport is started once
    /// another one would not fit in it: the next server gets the time instead.
    /// </summary>
    /// <summary>
    /// The server does not know this device's new credentials yet (refused by the core, or the
    /// panel's credentials_pending): it is tried again every <see cref="CredentialRetryInterval"/>
    /// until it works or the settle window ends; the last failure is rethrown.
    /// </summary>
    private async Task RetryWhileCredentialsSettleAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, ColituVpnConfigResponse config, ColituVpnServer? server, CancellationToken token, TimeSpan? serverBudget, bool automatic)
    {
        var window = ColituCredentialSettle.Window(automatic);
        var settle = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            LogConnection($"New credentials not on the server yet ({(config.CredentialsPending ? "panel: pending" : "refused by the server")}); retry {attempt} in {CredentialRetryInterval.TotalSeconds:0} s");
            await StopCoreAsync();
            await Task.Delay(CredentialRetryInterval, token);
            _credentialsRefused = false;
            try
            {
                await StartFirstWorkingProfileAsync(profiles, config, server, token, serverBudget);
                return;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or ColituSpareServerWins)
                && ColituCredentialSettle.ShouldRetry(settle.Elapsed, window))
            {
            }
        }
    }

    private async Task StartFirstWorkingProfileAsync(List<(ColituConfigCandidate Candidate, ProfileItem Profile)> profiles, ColituVpnConfigResponse config, ColituVpnServer? server, CancellationToken token, TimeSpan? serverBudget = null)
    {
        if (_ipBlockedThisRound)
        {
            ThrowIpBlocked(config, server, profiles.Count);
        }
        if (_serverOutageThisRound)
        {
            if (ColituTransportOrder.NothingCanConnect(profiles, LatencyKey, _roundLatency))
            {
                // No UDP transport to fall back on and no TCP port answered: each one would cost 6-8 s.
                var outageServer = config.ServerId ?? server?.Id;
                _adaptive.Penalize(_networkKey, outageServer, DateTimeOffset.UtcNow);
                SaveState();
                LogConnection($"Server outage and no transport left to try; server {outageServer} penalized for 30 minutes");
                throw new ColituConnectException(Loc.I["err.unreachable"]);
            }
            var reachable = ColituTransportOrder.WithoutSilent(profiles, LatencyKey, _roundLatency);
            if (reachable.Count < profiles.Count)
            {
                LogConnection($"Server outage: transports whose port does not answer are skipped this round ({string.Join(", ", profiles.Except(reachable).Select(item => item.Candidate.Protocol))})");
                profiles = reachable;
            }
        }
        var observations = new List<ColituProtocolObservation>();
        var watch = Stopwatch.StartNew();
        // Spares that failed together with their primary in this connect ("server|transport"): not reused.
        var excludedSpares = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var swappedFirstRound = false;
        try
        {
            for (var index = 0; index < profiles.Count; index++)
            {
                token.ThrowIfCancellationRequested();
                var (candidate, profile) = profiles[index];
                if (index > 0 && serverBudget is { } budget && watch.Elapsed + TransportBudget > budget)
                {
                    LogConnection($"Server time budget spent ({watch.ElapsedMilliseconds} ms of {budget.TotalSeconds:0} s); {profiles.Count - index} transport(s) not tried");
                    throw new ColituConnectException(Loc.I["err.unreachable"]);
                }
                var isLast = index == profiles.Count - 1;
                var hosts = new HashSet<string>(_serverHosts, StringComparer.OrdinalIgnoreCase);
                foreach (var host in new[] { profile.Address, profile.Sni })
                {
                    if (host.IsNotEmpty()) hosts.Add(host);
                }
                _serverHosts = hosts;
                if (await ConfigHandler.SetDefaultServerIndex(_config, profile.IndexId) != 0)
                {
                    throw new InvalidOperationException("Imported server could not be selected as default.");
                }
                _attemptProtocol = candidate.Protocol;
                _attemptFingerprint = ColituFingerprint.TakesFingerprint(candidate.Protocol) ? ColituFingerprint.Name(profile.Fingerprint) : null;
                LogConnection($"Trying transport {candidate.Protocol}: index={profile.IndexId}, address={ColituLogPrivacy.ForLog(profile.Address)}:{profile.Port}");

                try
                {
                    _lastCoreMessage = null;
                    _sparePlan = PlanSpare(candidate.Protocol, profile, profiles, config, server, excludedSpares);
                    await ReloadCoreAsync(token);
                    // Hysteria2's first QUIC handshake right after the TUN adapter appears sometimes
                    // needs longer than one round; it gets a second one unless the server refused us.
                    // Speed budget: start plus check stay within about 8 s per pair (2 x 4 s, or 6 s).
                    var rounds = isLast || candidate.Protocol == "hysteria2" ? 2 : 1;
                    var roundTimeout = TimeSpan.FromSeconds(rounds == 2 ? 4 : 6);
                    var pairWatch = Stopwatch.StartNew();
                    var plan = _sparePlan;
                    var spareVerify = plan != null ? _spareVerifyInbound : null;
                    // Parallel connect: the primary alone (colitu-verify) and the spare alone
                    // (colitu-verify-spare) at the same time, in one core start.
                    var primaryTask = VerifyConnectionActiveAsync(server, rounds, token, roundTimeout, primaryOnly: true);
                    var spareTask = spareVerify == null ? null
                        : ProbeThroughLocalProxyAsync(spareVerify.Port, rounds, token, roundTimeout: roundTimeout, credentials: new NetworkCredential(spareVerify.User, spareVerify.Password));
                    var probe = await primaryTask;
                    // A primary that passed wins the round: the spare's answer is not waited for (an
                    // unreachable spare held every such connect for its whole round timeout, ~6 s).
                    var spareProbe = spareTask == null ? null
                        : probe.Success ? (spareTask.IsCompletedSuccessfully ? spareTask.Result : null)
                        : await spareTask;
                    var graceOk = false;
                    if (!probe.Success && spareProbe is { Success: true } && _verifyInbound is { } verify)
                    {
                        // Only the spare answered: the primary still gets 1.5 s.
                        graceOk = (await ProbeThroughLocalProxyAsync(verify.Port, 1, token, roundTimeout: ColituParallelConnect.PrimaryGrace,
                            credentials: new NetworkCredential(verify.User, verify.Password))).Success;
                    }
                    var outcome = ColituParallelConnect.Decide(probe.Success, spareProbe?.Success, graceOk);
                    if (plan != null && spareProbe != null)
                    {
                        var winner = outcome switch
                        {
                            ColituParallelOutcome.PrimaryWins => candidate.Protocol,
                            ColituParallelOutcome.SwapRoles => Describe(plan),
                            _ => "none"
                        };
                        LogConnection($"parallel round: {candidate.Protocol} vs {Describe(plan)} → winner {winner} in {pairWatch.ElapsedMilliseconds} ms");
                    }
                    observations.Add(new ColituProtocolObservation { Protocol = candidate.Protocol, Reachable = probe.Success || graceOk, LatencyMs = probe.LatencyMs });
                    if (plan != null && spareProbe != null && plan.NextServerId == null && plan.Protocol != candidate.Protocol)
                    {
                        // The spare ran on this node too: report it, or a transport that mostly runs as
                        // the spare (XHTTP) only ever shows up when it failed as a primary.
                        observations.Add(new ColituProtocolObservation { Protocol = plan.Protocol, Reachable = spareProbe.Success, LatencyMs = spareProbe.LatencyMs });
                    }
                    if (_tlsGate is { } gate && (outcome == ColituParallelOutcome.PrimaryWins || spareProbe is not { Success: true }))
                    {
                        // Hinted start: the first attempt ended. Carried traffic → the TLS probes are cancelled, never
                        // waited for. Failed → their result (≤ 3 s more): ip_blocked skips the server before any mark.
                        _tlsGate = null;
                        if (await gate.AfterAttemptAsync(outcome == ColituParallelOutcome.PrimaryWins) is { } tls)
                        {
                            NoteRoundTls(tls);
                            if (_ipBlockedThisRound)
                            {
                                ThrowIpBlocked(config, server, profiles.Count - index);
                            }
                        }
                    }
                    if (outcome == ColituParallelOutcome.PrimaryWins)
                    {
                        // The spare of the first round, promoted after a swap, is still the first try.
                        if (index > 0 && !(index == 1 && swappedFirstRound))
                        {
                            _connectFallback = true;
                        }
                        _activeTransport = candidate.Protocol;
                        _activeFingerprint = (candidate.Protocol, _attemptFingerprint);
                        if (_attemptFingerprint != null && _session.FingerprintPolicy != null)
                        {
                            // FP-SPEC §5: a success records ok for this fingerprint on this network.
                            _fpMemory.MarkOk(_networkKey, _attemptFingerprint, DateTimeOffset.UtcNow);
                            SaveState();
                        }
                        return;
                    }
                    // Without internet every transport fails: say so instead of blaming (and marking)
                    // each one in turn. Checked directly, outside the tunnel.
                    if (!_credentialsRefused && spareProbe is not { Success: true } && !await InternetReachableDirectAsync())
                    {
                        observations.Clear();
                        LogConnection("No internet outside the tunnel either; not trying the other transports");
                        throw new ColituConnectException(Loc.I["warn.noInternet"], offline: true);
                    }
                    // A transport that carried nothing goes last on the next attempts too (UDP blocked on
                    // this network): 10 minutes, 6 h once another transport carries traffic here. Refused
                    // credentials are a server still applying new ones, not a property of the transport.
                    if (!_credentialsRefused)
                    {
                        if (!_serverOutageThisRound)
                        {
                            _adaptive.MarkStalled(_networkKey, config.ServerId ?? server?.Id, candidate.Protocol, DateTimeOffset.UtcNow, provisional: true);
                            RecordLmOutcome(config.ServerId ?? server?.Id, candidate.Protocol, ok: false, "no_traffic");
                        }
                        _failedThisConnect.Add(candidate.Protocol);
                    }
                    if (outcome != ColituParallelOutcome.SwapRoles && !_credentialsRefused && !_serverOutageThisRound
                        && await FingerprintRetryAsync(candidate, profile, pairWatch.ElapsedMilliseconds) is { } retry)
                    {
                        // FP-SPEC §5: the same transport on the same server once more, with the next fingerprint.
                        profiles = new List<(ColituConfigCandidate Candidate, ProfileItem Profile)>(profiles);
                        profiles.Insert(index + 1, retry);
                        isLast = false;
                    }
                    if (outcome == ColituParallelOutcome.SwapRoles && plan != null)
                    {
                        swappedFirstRound = swappedFirstRound || index == 0;
                        if (plan.NextServerId != null && _spareServer is { } spareServer)
                        {
                            // The spare's server and transport take the lead (one quick reload, new spare).
                            throw new ColituSpareServerWins(spareServer, plan.Protocol);
                        }
                        // Same server: the spare's transport is the next primary; a new spare is picked
                        // (neither the failed transport, now marked, nor the new primary).
                        var next = profiles.FindIndex(index + 1, item => item.Candidate.Protocol == plan.Protocol);
                        if (next > index + 1)
                        {
                            var promoted = profiles[next];
                            profiles.RemoveAt(next);
                            profiles.Insert(index + 1, promoted);
                        }
                        isLast = index == profiles.Count - 1;
                    }
                    else if (outcome == ColituParallelOutcome.BothFailed && plan != null)
                    {
                        excludedSpares.Add(SpareKey(plan.ServerId, plan.Protocol));
                    }
                    if (isLast)
                    {
                        if (_serverOutageThisRound)
                        {
                            // No port answered and nothing carried traffic: the server is out on this
                            // network. Without this a picked server (and AC4) started on it again at once.
                            _adaptive.Penalize(_networkKey, config.ServerId ?? server?.Id, DateTimeOffset.UtcNow);
                            SaveState();
                        }
                        // No transport carried traffic: report it instead of claiming a connection.
                        throw new ColituConnectException(Loc.I["err.unreachable"]);
                    }
                }
                catch (Exception ex) when (!isLast && ex is not (OperationCanceledException or ColituConnectException or ColituSpareServerWins))
                {
                    observations.Add(new ColituProtocolObservation { Protocol = candidate.Protocol, Reachable = false });
                    LogConnection($"Transport {candidate.Protocol} failed: {ex.Message}");
                }

                await StopCoreAsync();
            }
        }
        finally
        {
            // Leaving the server (any way): TLS probes still running are not needed any more.
            _tlsGate?.Cancel();
            _tlsGate = null;
            // Observations are per node; a route's id is not one.
            if (config.Server?.IsMultihop != true && server?.IsMultihop != true)
            {
                _ = _api.ReportProtocolObservationsAsync(config.ServerId ?? server?.Id, observations, CurrentNetworkToken());
            }
        }
    }

    /// <summary>The fingerprint the TLS transports use on this network (FP-SPEC §4); null on an old panel (no policy).</summary>
    private string? ChosenFingerprint()
    {
        if (_session.FingerprintPolicy is not { } policy)
        {
            return null;
        }
        _fpDeviceId ??= ColituAuthService.Instance.DeviceId;
        return ColituFingerprint.Name(_fpMemory.Choose(policy, _fpDeviceId, _networkKey, DateTimeOffset.UtcNow));
    }

    /// <summary>This round's TLS probe class for <paramref name="port"/>: the same port's result, else a failed one, else ok; null without probes.</summary>
    private string? RoundTlsClass(int port)
    {
        var tls = _roundTls;
        if (tls.Count == 0)
        {
            return null;
        }
        return tls.FirstOrDefault(item => item.Port == port)?.Class
            ?? tls.FirstOrDefault(item => item.Class != ColituTlsClass.Ok)?.Class
            ?? ColituTlsClass.Ok;
    }

    /// <summary>
    /// FP-SPEC §5: a TLS transport carried nothing although its port answers (and the TLS probe, when it ran, said ok):
    /// its fingerprint is marked failed on this network and, within the budget of 2 per connect, the same profile with the
    /// next choice is returned to be tried right after. Null: no fingerprint-type failure, no policy, or nothing new to try.
    /// </summary>
    private async Task<(ColituConfigCandidate Candidate, ProfileItem Profile)?> FingerprintRetryAsync(ColituConfigCandidate candidate, ProfileItem profile, long ms)
    {
        var current = ColituFingerprint.Name(profile.Fingerprint);
        if (_session.FingerprintPolicy is not { } policy || current == null || !ColituFingerprint.TakesFingerprint(candidate.Protocol))
        {
            return null;
        }
        var tcpOk = _roundLatency.TryGetValue(LatencyKey((candidate, profile)), out var latency)
            ? latency >= 0
            : await TcpConnectMsAsync(profile.Address, profile.Port) >= 0;
        var probe = RoundTlsClass(profile.Port);
        if (!ColituFingerprint.IsFingerprintFailure(candidate.Protocol, tcpOk, probe))
        {
            return null;
        }
        var now = DateTimeOffset.UtcNow;
        _fpMemory.MarkFailed(_networkKey, current, now);
        SaveState();
        if (!ColituFingerprint.ShouldRetry(candidate.Protocol, tcpOk, probe, _fpRetriesThisConnect))
        {
            LogConnection($"uTLS fingerprint {current} failed on {candidate.Protocol} here; no fingerprint retry left in this connect");
            return null;
        }
        _fpDeviceId ??= ColituAuthService.Instance.DeviceId;
        var next = _fpMemory.Choose(policy, _fpDeviceId, _networkKey, now);
        if (next.Length == 0 || next == current)
        {
            return null;
        }
        profile.Fingerprint = next;
        if (await ConfigHandler.AddServerCommon(_config, profile) != 0)
        {
            return null;
        }
        _fpRetriesThisConnect++;
        // A retry is a connect event of its own (FP-SPEC §6): the failed fingerprint is reported here.
        ColituInsights.Instance.AddEvent(new ColituAcEvent
        {
            Kind = "connect",
            NodeId = _attemptNodeId,
            Protocol = candidate.Protocol,
            Outcome = "fail",
            Reason = "tls",
            Ms = ColituAcSpec.ClampMs(ms),
            FirstTry = false,
            Mode = _attemptAutomatic ? "auto" : "manual",
            Engine = _attemptAutomatic ? _attemptEngine : null,
            Fingerprint = current
        });
        var probeNote = probe == null ? "" : ", TLS probe ok";
        LogConnection($"uTLS fingerprint {current} carried nothing on {candidate.Protocol} (port answers{probeNote}): retrying it with {next}");
        return (candidate, profile);
    }

    /// <summary>
    /// ip_blocked (TLS-PROBE-SPEC §2): the network resets TLS to this address on two ports. No transport of it
    /// (Hysteria2 and Shadowsocks included) is tried and none is marked; the server is penalized for 30 minutes and
    /// fails at once: the automatic connect notes it once in the whitelist ledger and moves on, a picked one fails here.
    /// </summary>
    private void ThrowIpBlocked(ColituVpnConfigResponse config, ColituVpnServer? server, int skipped)
    {
        var blockedServer = config.ServerId ?? server?.Id;
        _adaptive.Penalize(_networkKey, blockedServer, DateTimeOffset.UtcNow);
        SaveState();
        LogConnection($"Server {blockedServer}: the network resets TLS to its address (ip_blocked); {skipped} transport(s) skipped, none is marked");
        throw new ColituConnectException(Loc.I["err.ipBlocked"]);
    }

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

    /// <summary>
    /// Turning the kill switch off while connected in TUN mode: the core was started without strict
    /// route (the WFP filters did that job), so it must be restarted with it before the filters go.
    /// </summary>
    internal static bool NeedsStrictRouteBeforeRelease(bool connected, bool tun, bool strictRoute, bool killSwitchEngaged) =>
        connected && tun && !strictRoute && killSwitchEngaged;

    /// <summary>
    /// What to do with the kill switch's WFP filters after the strict-route restart was tried.
    /// A skipped restart (another connect holds the lock, the tunnel is not up) leaves the old
    /// non-strict core running, so the filters stay until a strict core runs.
    /// </summary>
    internal static ColituStrictReleaseAction DecideStrictRelease(bool restartNeeded, ColituCoreRestartOutcome outcome, bool userDisconnected) =>
        !restartNeeded ? ColituStrictReleaseAction.Release
        : outcome switch
        {
            ColituCoreRestartOutcome.Restarted => ColituStrictReleaseAction.Release,
            ColituCoreRestartOutcome.Failed when !userDisconnected => ColituStrictReleaseAction.ReleaseAndReconnect,
            ColituCoreRestartOutcome.Failed => ColituStrictReleaseAction.Release,
            _ => ColituStrictReleaseAction.Defer
        };

    /// <summary>
    /// Releases the kill switch because the user turned it off. A TUN core built without strict
    /// route is restarted with it first while the filters still hold, so Windows never asks the
    /// network adapter's DNS server in between. If that restart cannot run now, the filters stay
    /// (the tunnel keeps working) and the release is retried once the connection lock is free.
    /// </summary>
    private async Task ReleaseKillSwitchWithStrictRouteAsync(string reason, bool? coreUp = null)
    {
        if (await TryReleaseKillSwitchWithStrictRouteAsync(reason, coreUp ?? Status == ColituVpnStatus.Connected) == ColituStrictReleaseAction.Defer)
        {
            LogConnection($"Kill switch release waits for a strict-route core restart ({reason})");
            _ = RetryStrictReleaseAsync(reason);
        }
    }

    private async Task<ColituStrictReleaseAction> TryReleaseKillSwitchWithStrictRouteAsync(string reason, bool coreUp)
    {
        var tun = _config.TunModeItem.EnableTun;
        var restartNeeded = NeedsStrictRouteBeforeRelease(coreUp, tun, _coreStrictRoute, KillSwitchEngaged);
        var outcome = ColituCoreRestartOutcome.Skipped;
        if (restartNeeded)
        {
            _config.TunModeItem.StrictRoute = true;
            await ConfigHandler.SaveConfig(_config);
            outcome = await TryRestartCoreOutcomeAsync($"{reason}, strict route on", quick: true);
        }
        var action = DecideStrictRelease(restartNeeded, outcome, _userDisconnected);
        switch (action)
        {
            case ColituStrictReleaseAction.Release:
                await ReleaseKillSwitchAsync(reason);
                break;
            case ColituStrictReleaseAction.ReleaseAndReconnect:
                // The restart did not bring traffic back: open the internet and reconnect as usual.
                await ReleaseKillSwitchAsync(reason);
                await OnTunnelLostAsync(fresh: true);
                break;
        }
        return action;
    }

    private async Task RetryStrictReleaseAsync(string reason)
    {
        if (Interlocked.Exchange(ref _strictReleaseRetryRunning, 1) == 1)
        {
            return;
        }
        try
        {
            // About five minutes; after that the filters stay until the next connect, which builds
            // the core with strict route and then releases them (ApplyKillSwitchForConnectedTunnelAsync).
            for (var attempt = 0; attempt < 150; attempt++)
            {
                await Task.Delay(TimeSpan.FromSeconds(2));
                if (Preferences.KillSwitchEnabled || !KillSwitchEngaged)
                {
                    return;
                }
                await _connectionLock.WaitAsync();
                _connectionLock.Release();
                if (Status is ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting || Preferences.KillSwitchEnabled)
                {
                    continue;
                }
                if (await TryReleaseKillSwitchWithStrictRouteAsync(reason, Status == ColituVpnStatus.Connected) != ColituStrictReleaseAction.Defer)
                {
                    return;
                }
            }
            LogConnection($"Kill switch release still waits for a strict-route restart ({reason}); it happens on the next connect");
        }
        catch (Exception ex)
        {
            LogConnection($"Kill switch release retry failed: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _strictReleaseRetryRunning, 0);
        }
    }

    // The local network stays outside the tunnel unless the kill switch is told to block it.
    internal static bool LocalNetworkBypassed(ColituVpnPreferences preferences) =>
        !(preferences.KillSwitchEnabled && !preferences.KillSwitchAllowLan);

    // Same ranges the kill switch lets through (private, link-local, multicast, broadcast).
    internal static List<string> LocalNetworkRouteExclusions() =>
        [.. ColituKillSwitch.LocalNetworks.Select(net => $"{net.Address}/{net.Prefix}")];

    private async Task ApplyRuntimePreferencesAsync(ColituVpnPreferences preferences)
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
            _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = activeRouting.Id } };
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

    private void EnsureAdministratorForVpn()
    {
        if (Utils.IsWindows() && !Utils.IsAdministrator())
        {
            throw new ColituConnectException(Loc.I["err.admin"]);
        }
    }

    private async Task RestoreProxyPreferenceAsync()
    {
        if (_restoreSysProxyType == null) return;
        _config.SystemProxyItem.SysProxyType = _restoreSysProxyType.Value;
        _restoreSysProxyType = null;
        await ConfigHandler.SaveConfig(_config);
    }

    private async Task RestoreRoutingPreferenceAsync()
    {
        var previousRoutingId = _session.Preferences.PreviousRoutingId;
        if (previousRoutingId.IsNullOrEmpty()) return;

        var previous = await AppManager.Instance.GetRoutingItem(previousRoutingId);
        if (previous != null)
        {
            await ConfigHandler.SetDefaultRouting(_config, previous);
        }

        _session = _session with { Preferences = _session.Preferences with { PreviousRoutingId = null } };
        SaveState();
    }

    private async Task ReloadCoreAsync(CancellationToken token = default)
    {
        var profileItem = await ConfigHandler.GetDefaultServer(_config);
        if (profileItem == null)
        {
            throw new InvalidOperationException("No v2rayN profile is selected.");
        }

        // Send through the physical adapter, never through another VPN's tunnel.
        _config.CoreBasicItem.BindInterface = ColituNetwork.PhysicalInterfaceName();
        // TUN mode: the local SOCKS/HTTP port asks for a per-run account, so other programs and users
        // on this PC cannot use the tunnel through it. System-proxy mode keeps it open (Windows'
        // proxy setting cannot carry credentials); it stays on 127.0.0.1 either way.
        AppManager.Instance.LocalInboundAuth = _config.TunModeItem.EnableTun;
        LogConnection($"Building core config for profile={profileItem.IndexId}, type={profileItem.ConfigType}, outbound interface={_config.CoreBasicItem.BindInterface ?? "auto"}");
        var allResult = await CoreConfigContextBuilder.BuildAll(_config, profileItem);
        _coreStrictRoute = _config.TunModeItem.EnableTun && _config.TunModeItem.StrictRoute;
        if (!allResult.Success)
        {
            var errors = allResult.CombinedValidatorResult.Errors;
            throw new InvalidOperationException(errors.Count > 0 ? string.Join(Environment.NewLine, errors) : "Core config validation failed.");
        }

        var mainContext = allResult.MainResult.Context;
        var coreInfo = CoreInfoManager.Instance.GetCoreInfo(mainContext.RunCoreType);
        var coreExe = CoreInfoManager.Instance.GetCoreExecFile(coreInfo, out var coreMsg);
        var configPath = Utils.GetBinConfigPath(Global.CoreConfigFileName);
        LogConnection($"Core config path={configPath}");
        LogConnection(coreExe.IsNotEmpty()
            ? $"Core exe path={coreExe}"
            : $"Core exe missing: {coreMsg}");

        if (coreExe.IsNullOrEmpty())
        {
            throw new InvalidOperationException(coreMsg.IsNotEmpty() ? coreMsg : "Xray/sing-box core executable was not found.");
        }

        await EnsureLocalPortsFreeAsync();
        // Set again by the warm spare when this config gets one.
        _verifyInbound = null;
        _spareVerifyInbound = null;
        _checkInbound = null;
        _checkIndexId = profileItem.IndexId;
        // A csl-client of the previous core cannot reach the new one's inbounds.
        ColituCsl.Instance.Stop();
        _cslRun = null;
        _cslApplied = null;
        // gecko-client of the previous core: its SOCKS account is not in the new config.
        ColituGecko.Instance.Stop();
        _geckoRun = null;
        _geckoApplied = false;
        _geckoDirectRule = false;
        _geckoFailure = null;
        _geckoPlan = PlanGecko(profileItem);
        _cslPlan = PlanCsl(profileItem);
        await CoreManager.Instance.LoadCore(mainContext, allResult.PreSocksResult?.Context);

        // The core needs a moment to load its geo data, longer on the first run
        // while antivirus scans the binary: wait for the local port, not a fixed delay.
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        var started = Stopwatch.StartNew();
        var listening = false;
        while (started.Elapsed < TimeSpan.FromSeconds(12))
        {
            // The listener table answers at once, so a short poll costs nothing.
            await Task.Delay(100, token);
            if (!CoreManager.Instance.IsCoreRunning)
            {
                throw new InvalidOperationException(_lastCoreMessage.IsNotEmpty()
                    ? $"VPN core failed to start: {_lastCoreMessage}"
                    : $"VPN core failed to start. Check core executable and config path: {coreExe}, {configPath}");
            }
            if (await IsLocalPortListeningAsync(socksPort))
            {
                listening = true;
                break;
            }
        }
        LogConnection($"Core ready check: listening={listening} after {started.ElapsedMilliseconds} ms");
        if (!listening)
        {
            throw new InvalidOperationException($"VPN core started but local SOCKS port {socksPort} is not listening.");
        }
        if (!StartCsl())
        {
            // The core sends TCP to a csl-client that is not there: the same core without CSL.
            await ReloadCoreAsync(token);
            return;
        }
        // The Gecko-only profile: gecko-client carries everything, so it must be up (session) before the check.
        await StartGeckoAsync(_config.TunModeItem.EnableTun, token);

        if (_config.TunModeItem.EnableTun)
        {
            // TUN captures all traffic at the adapter level; the system proxy
            // must stay off or apps would double-route through the local proxy.
            await SysProxyHandler.UpdateSysProxy(_config, true);
            LogConnection($"TUN mode active, system proxy disabled. socks={Global.Loopback}:{socksPort}");
            return;
        }

        var proxyResult = await SysProxyHandler.UpdateSysProxy(_config, false);
        LogConnection($"System proxy result={proxyResult}, mode={_config.SystemProxyItem.SysProxyType}, socks={Global.Loopback}:{socksPort}, tun={_config.TunModeItem.EnableTun}");
        if (!proxyResult)
        {
            throw new InvalidOperationException("System proxy could not be applied.");
        }
    }

    /// <summary>
    /// A previous core process (crashed app, stuck switch) can keep the local
    /// inbound port bound, which makes the next start fail with
    /// "address already in use". Stop our core, kill orphans, and wait for the
    /// port to be released before starting a new core.
    /// </summary>
    private async Task EnsureLocalPortsFreeAsync()
    {
        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (!await IsLocalPortListeningAsync(socksPort))
        {
            return;
        }

        LogConnection($"Local port {socksPort} is already in use; stopping previous VPN core.");
        await StopCoreAsync();

        for (var attempt = 0; attempt < 10; attempt++)
        {
            await Task.Delay(400);
            if (!await IsLocalPortListeningAsync(socksPort))
            {
                return;
            }
            if (attempt == 3)
            {
                KillOrphanCoreProcesses();
            }
        }

        throw new InvalidOperationException(
            $"Local port {socksPort} is still in use. Close other VPN/proxy apps (or another Colitu instance) and try again.");
    }

    private void KillOrphanCoreProcesses()
    {
        var binPath = Utils.GetBinPath("");
        foreach (var name in new[] { "xray", "sing-box", "v2ray", "mihomo" })
        {
            foreach (var process in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = process.MainModule?.FileName ?? "";
                    if (path.IsNotEmpty() && path.StartsWith(binPath, StringComparison.OrdinalIgnoreCase))
                    {
                        LogConnection($"Killing orphan core process {name} (pid {process.Id})");
                        process.Kill(true);
                        process.WaitForExit(2000);
                    }
                }
                catch
                {
                    // Best effort; the port re-check reports if the conflict persists.
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    /// <param name="primaryOnly">
    /// The connect check: with a warm spare in the config, probe through the <c>colitu-verify</c>
    /// inbound, which reaches the primary outbound only. Otherwise (and for recovery checks) the
    /// <c>colitu-check</c> inbound, the tunnel as a whole; never the routing rules.
    /// </param>
    private async Task<ColituTrafficProbeResult> VerifyConnectionActiveAsync(ColituVpnServer? server, int rounds = 2, CancellationToken token = default, TimeSpan? roundTimeout = null, bool primaryOnly = false)
    {
        if (!CoreManager.Instance.IsCoreRunning)
        {
            throw new InvalidOperationException("VPN core stopped before the connection could be verified.");
        }

        var socksPort = AppManager.Instance.GetLocalPort(EInboundProtocol.socks);
        if (!await IsLocalPortListeningAsync(socksPort))
        {
            throw new InvalidOperationException($"VPN local proxy port {socksPort} is not listening.");
        }

        // The probe goes through the local SOCKS port, not the adapter, so both run at once.
        var tunWatch = Stopwatch.StartNew();
        var tunReady = Task.FromResult(true);
        using var tunWaitStop = CancellationTokenSource.CreateLinkedTokenSource(token);
        if (_config.TunModeItem.EnableTun)
        {
            LogConnection($"TUN mode enabled. autoRoute={_config.TunModeItem.AutoRoute}, strictRoute={_config.TunModeItem.StrictRoute}, stack={_config.TunModeItem.Stack}");
            tunReady = WaitForTunInterfaceAsync(TunWaitLimit(proxyVerified: true), tunWaitStop.Token);
        }

        var verify = primaryOnly ? _verifyInbound : null;
        if (verify != null)
        {
            LogConnection($"Checking the primary alone (warm spare in the config), loopback port {verify.Port}");
        }
        var (port, credentials) = verify != null ? (verify.Port, new NetworkCredential(verify.User, verify.Password)) : TunnelCheckTarget();
        // The server refusing our credentials will not change in a second round.
        var probe = await ProbeThroughLocalProxyAsync(port, rounds, token,
            () => _lastCoreMessage?.Contains("authentication failed", StringComparison.OrdinalIgnoreCase) == true, roundTimeout, credentials);
        // A core that carried the check through its SOCKS port works: on a slow PC (2-core
        // Pentium, 2026-12-11 ticket 7824351c) the adapter needed up to 8 s and the protocol was
        // dropped for it. Then the adapter gets longer; after a failed check the old limit stands.
        var tunLimit = TunWaitLimit(probe.Success);
        var tunUp = await WithinAsync(tunReady, tunLimit - tunWatch.Elapsed);
        tunWaitStop.Cancel();
        if (!tunUp)
        {
            LogConnection($"TUN adapter not up within {tunLimit.TotalSeconds:0} s (check through the core: {probe.Success})");
            throw new InvalidOperationException("VPN tunnel adapter or route was not activated.");
        }
        if (_config.TunModeItem.EnableTun)
        {
            LogConnection($"TUN adapter up within {tunWatch.ElapsedMilliseconds} ms");
        }
        LogConnection($"Traffic verification result={probe.Success}, detail={probe.Detail}, latency={probe.LatencyMs} ms, serverId={server?.Id}");
        if (!probe.Success)
        {
            LogConnection("Traffic probe failed after the VPN core became ready.");
        }
        return probe;
    }

    /// <summary>Generic connectivity checks, never the Colitu API; the first 2xx answer through the tunnel counts.</summary>
    internal static readonly string[] TrafficProbeUrls =
    [
        // No Cloudflare: it is throttled in Russia.
        "https://www.apple.com/library/test/success.html",
        "https://www.gstatic.com/generate_204",
        "http://www.msftconnecttest.com/connecttest.txt"
    ];

    /// <summary>At most this much of a check answer is read.</summary>
    internal const int TrafficProbeMaxBody = 4096;

    /// <summary>
    /// A traffic check answer that proves the tunnel carries traffic: the check page's own answer,
    /// not just a status code. A server that refused us (empty user list, a Reality fallback to its
    /// cover site, a captive portal) can still answer 200 with some page.
    /// </summary>
    internal static bool IsTrafficProbeSuccess(string url, int statusCode, string body)
    {
        if (url.EndsWith("/generate_204", StringComparison.Ordinal))
        {
            return statusCode == 204 && body.Length == 0;
        }
        if (url.EndsWith("/library/test/success.html", StringComparison.Ordinal))
        {
            return statusCode == 200 && body.Contains("<TITLE>Success</TITLE>", StringComparison.OrdinalIgnoreCase);
        }
        if (url.EndsWith("/connecttest.txt", StringComparison.Ordinal))
        {
            return statusCode == 200 && body.Trim() == "Microsoft Connect Test";
        }
        // A page without a known answer never proves the tunnel.
        return false;
    }

    private static async Task<string> ReadProbeBodyAsync(HttpResponseMessage response, CancellationToken token)
    {
        await using var stream = await response.Content.ReadAsStreamAsync(token);
        var buffer = new byte[TrafficProbeMaxBody];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), token);
            if (read == 0)
            {
                break;
            }
            total += read;
        }
        return System.Text.Encoding.UTF8.GetString(buffer, 0, total);
    }

    /// <summary>
    /// Fetches small "connectivity check" pages (<see cref="TrafficProbeUrls"/>) through the tunnel,
    /// all at once, and succeeds on the first 2xx answer. Two rounds of at most seven seconds (or <paramref name="roundTimeout"/>).
    /// </summary>
    internal static async Task<ColituTrafficProbeResult> ProbeThroughLocalProxyAsync(int port, int rounds = 2, CancellationToken token = default, Func<bool>? giveUp = null, TimeSpan? roundTimeout = null,
        NetworkCredential? credentials = null)
    {
        var timeout = roundTimeout ?? TimeSpan.FromSeconds(7);
        var handler = new SocketsHttpHandler
        {
            Proxy = new WebProxy($"{Global.Socks5Protocol}{Global.Loopback}:{port}") { Credentials = credentials },
            UseProxy = true,
            ConnectTimeout = timeout < TimeSpan.FromSeconds(5) ? timeout : TimeSpan.FromSeconds(5)
        };

        using var client = new HttpClient(handler) { Timeout = timeout };
        var probeUrls = TrafficProbeUrls;
        var errors = new System.Collections.Concurrent.ConcurrentQueue<string>();

        for (var round = 1; round <= rounds; round++)
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(timeout);
            var pending = probeUrls.Select(url => ProbeOnceAsync(client, url, errors, budget.Token)).ToList();
            while (pending.Count > 0)
            {
                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                if (await finished is { } success)
                {
                    budget.Cancel();
                    return success;
                }
            }

            token.ThrowIfCancellationRequested();
            if (round < rounds)
            {
                if (giveUp?.Invoke() == true)
                {
                    break;
                }
                await Task.Delay(800, token);
            }
        }

        var detail = errors.IsEmpty ? "No probe URLs were available." : string.Join(" | ", errors.TakeLast(6));
        return new(false, detail);
    }

    private static async Task<ColituTrafficProbeResult?> ProbeOnceAsync(HttpClient client, string url, System.Collections.Concurrent.ConcurrentQueue<string> errors, CancellationToken token)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url);
            request.Headers.UserAgent.TryParseAdd($"ColituVPN/{ColituAuthService.ClientVersion}");
            var watch = Stopwatch.StartNew();
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
            var body = await ReadProbeBodyAsync(response, token);
            if (IsTrafficProbeSuccess(url, (int)response.StatusCode, body))
            {
                return new(true, $"{url} returned {(int)response.StatusCode}", (int)watch.ElapsedMilliseconds);
            }
            errors.Enqueue($"{url}: HTTP {(int)response.StatusCode}, not the check page's answer ({body.Length} bytes)");
        }
        catch (Exception ex) when (!token.IsCancellationRequested || ex is not OperationCanceledException)
        {
            errors.Enqueue($"{url}: {ex.GetType().Name} {ex.Message}");
        }
        catch (OperationCanceledException)
        {
            errors.Enqueue($"{url}: timed out");
        }
        return null;
    }

    private static bool HasActiveTunInterface()
    {
        try
        {
            // Only our own adapter: any "Tunnel" type adapter (Teredo, 6to4, another VPN such as
            // a Clash/mihomo "Meta Tunnel") used to pass this check before ours was up.
            return NetworkInterface.GetAllNetworkInterfaces().Any(adapter =>
                adapter.OperationalStatus == OperationalStatus.Up &&
                (adapter.Name.Equals("singbox_tun", StringComparison.OrdinalIgnoreCase) ||
                 adapter.Name.Equals("xray_tun", StringComparison.OrdinalIgnoreCase)));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// How long the TUN adapter may take to come up: 8 s as before, 20 s when the core already
    /// carried the traffic check through its local SOCKS port (only the adapter is slow then).
    /// </summary>
    internal static TimeSpan TunWaitLimit(bool proxyVerified) =>
        TimeSpan.FromSeconds(proxyVerified ? 20 : 8);

    /// <summary>The result of <paramref name="task"/> if it ends within <paramref name="left"/>, else false.</summary>
    internal static async Task<bool> WithinAsync(Task<bool> task, TimeSpan left)
    {
        if (task.IsCompleted) return await task;
        if (left <= TimeSpan.Zero) return false;
        try
        {
            return await task.WaitAsync(left);
        }
        catch (TimeoutException)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task<bool> WaitForTunInterfaceAsync(TimeSpan limit, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        while (watch.Elapsed < limit)
        {
            if (HasActiveTunInterface()) return true;
            try
            {
                await Task.Delay(200, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return HasActiveTunInterface();
    }

    /// <summary>
    /// Whether a TCP listener holds the local <paramref name="port"/> (on loopback or any address),
    /// read from the listener table without connecting: on Windows a connect to a closed loopback
    /// port is retried for about a second instead of failing at once, which cost 1.5 s on every
    /// core start (2.8.6). Only when the table cannot be read, a short loopback connect.
    /// </summary>
    internal static async Task<bool> IsLocalPortListeningAsync(int port)
    {
        try
        {
            return IsListening(IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners(), port);
        }
        catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException or PlatformNotSupportedException)
        {
            return await CanConnectLocalAsync(port, TimeSpan.FromMilliseconds(300));
        }
    }

    internal static bool IsListening(IEnumerable<IPEndPoint> listeners, int port) =>
        listeners.Any(endpoint => endpoint.Port == port
            && (IPAddress.IsLoopback(endpoint.Address) || endpoint.Address.Equals(IPAddress.Any) || endpoint.Address.Equals(IPAddress.IPv6Any)));

    private static async Task<bool> CanConnectLocalAsync(int port, TimeSpan timeout)
    {
        try
        {
            using var client = new TcpClient();
            using var cancel = new CancellationTokenSource(timeout);
            await client.ConnectAsync(IPAddress.Loopback, port, cancel.Token);
            return client.Connected;
        }
        catch
        {
            return false;
        }
    }

    private async Task UpdateCoreMessageAsync(bool notify, string message)
    {
        var line = ColituLogPrivacy.SanitizeCoreLine(message, _serverHosts);
        if (line != null)
        {
            _lastCoreMessage = line;
            if (line.Contains("authentication failed", StringComparison.OrdinalIgnoreCase))
            {
                _credentialsRefused = true;
            }
            LogConnection($"core notify={notify}: {line}");
            LastError = notify && Status == ColituVpnStatus.Error ? line : LastError;
        }
        await Task.CompletedTask;
    }

    /// <summary>Stops the core and removes its generated config files, which contain the server credentials.</summary>
    private static async Task StopCoreAsync()
    {
        // csl-client first (it also deletes the credential file); it only talks to the core.
        ColituCsl.Instance.Stop();
        // gecko-client too: without the core nothing may use it.
        ColituGecko.Instance.Stop();
        await CoreManager.Instance.CoreStop();
        foreach (var name in new[] { Global.CoreConfigFileName, Global.CorePreConfigFileName })
        {
            try
            {
                var path = Utils.GetBinConfigPath(name);
                if (File.Exists(path)) File.Delete(path);
            }
            catch
            {
                // Best effort; the folder is readable by administrators only.
            }
        }
    }

    private static string FirstNonEmpty(params string?[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static string FriendlyConnectionError(Exception ex)
    {
        var loc = Loc.I;
        if (ex is ColituConnectException connect) return connect.Message;
        if (ex is ColituApiException api) return IsNetworkFailure(api) ? loc["err.network"] : api.Message;
        if (IsNetworkFailure(ex)) return loc["err.network"];
        var message = ex.Message;
        if (message.Contains("core executable", StringComparison.OrdinalIgnoreCase)) return loc["err.core"];
        if (message.Contains("adapter or route", StringComparison.OrdinalIgnoreCase)) return loc["err.tun"];
        if (message.Contains("still in use", StringComparison.OrdinalIgnoreCase)) return loc["err.port"];
        if (message.Contains("Server config", StringComparison.OrdinalIgnoreCase) || message.Contains("transport supported", StringComparison.OrdinalIgnoreCase)) return loc["err.noServers"];
        return loc["err.generic"];
    }

    private static string? NormalizeCountryCode(string? countryCode, string? countryName, string? serverName)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
        {
            code = "GB";
        }
        if (code.Length == 2 && code.All(ch => ch is >= 'A' and <= 'Z')) return code;

        var lookup = FirstNonEmpty(countryName, serverName).Trim().ToLowerInvariant();
        if (lookup.Length == 0) return null;

        var known = new Dictionary<string, string>
        {
            ["argentina"] = "AR",
            ["australia"] = "AU",
            ["austria"] = "AT",
            ["belgium"] = "BE",
            ["brazil"] = "BR",
            ["bulgaria"] = "BG",
            ["canada"] = "CA",
            ["denmark"] = "DK",
            ["finland"] = "FI",
            ["france"] = "FR",
            ["germany"] = "DE",
            ["hong kong"] = "HK",
            ["india"] = "IN",
            ["ireland"] = "IE",
            ["italy"] = "IT",
            ["japan"] = "JP",
            ["netherlands"] = "NL",
            ["norway"] = "NO",
            ["poland"] = "PL",
            ["romania"] = "RO",
            ["singapore"] = "SG",
            ["spain"] = "ES",
            ["sweden"] = "SE",
            ["switzerland"] = "CH",
            ["turkey"] = "TR",
            ["turkiye"] = "TR",
            ["türkiye"] = "TR",
            ["united kingdom"] = "GB",
            ["uk"] = "GB",
            ["united states"] = "US",
            ["usa"] = "US"
        };

        return known.FirstOrDefault(item => lookup.Contains(item.Key, StringComparison.OrdinalIgnoreCase)).Value;
    }

    public static string? NormalizeCountryCodeForApi(string? countryCode, string? countryName, string? serverName)
    {
        return NormalizeCountryCode(countryCode, countryName, serverName);
    }

    private void LogConnection(string message)
    {
        Logging.SaveLog($"ColituVpnService | {message}");
    }

    private void SetStatus(ColituVpnStatus status)
    {
        if (status != Status && status is ColituVpnStatus.Connected or ColituVpnStatus.Disconnected or ColituVpnStatus.Error)
        {
            ResetDirectConnections();
        }
        Status = status;
        if (status == ColituVpnStatus.Connected)
        {
            _verifiedNetwork = ColituNetwork.PhysicalNetworkFingerprint();
        }
        _session = _session with { Status = status, ConnectedAt = ConnectedAt };
        SaveState();
        StatusChanged?.Invoke(status);
    }

    private const int CurrentPreferencesMigration = 2;

    /// <summary>Whether a saved state names its connection mode (older builds always wrote it, but be sure).</summary>
    internal static bool SavedConnectionMode(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().FirstOrDefault(item => item.NameEquals("Preferences") || item.Name.Equals("preferences", StringComparison.OrdinalIgnoreCase)) is { Value.ValueKind: JsonValueKind.Object } preferences
                && preferences.Value.EnumerateObject().Any(item => item.Name.Equals("ConnectionMode", StringComparison.OrdinalIgnoreCase)
                    && item.Value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(item.Value.GetString()));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Proxy mode, chosen before TUN became the default, and the one-time question not asked yet.</summary>
    public bool ShouldOfferTunMode => !Preferences.IsTunMode && !Preferences.TunModePromptShown && !ColituHardening.ElevatedAsAnotherUser;

    /// <summary>Proxy mode is in effect: DNS, UDP/WebRTC, IPv6 and apps ignoring the system proxy are not covered.</summary>
    public bool ProxyCoverageLimited => !EffectiveTunMode;

    private void LoadState()
    {
        try
        {
            if (!File.Exists(StatePath()))
            {
                // Fresh install: privacy mode (all traffic through the VPN) is the default. A saved state
                // without the property keeps the old behaviour (the record default stays false).
                _session = _session with { PreferencesMigration = CurrentPreferencesMigration, Preferences = ColituVpnPreferences.ForNewInstall() };
                return;
            }
            var json = File.ReadAllText(StatePath());
            _session = JsonSerializer.Deserialize<ColituVpnSession>(json, _jsonOptions) ?? new();
            // Before SaveState below, which writes the memory back (expired entries pruned).
            _adaptive.Load(_session.AdaptiveMemory, DateTimeOffset.UtcNow);
            _fpMemory.Load(_session.FingerprintMemory);
            // SaveState below writes this run's status (Disconnected); recovery needs the old one.
            _previousRunStatus = _session.Status;
            if (_session.PreferencesMigration < 1)
            {
                // 1.6.5 made Kill Switch and Auto-Connect on by default; apply once to states saved by older builds.
                _session = _session with
                {
                    Preferences = _session.Preferences with { KillSwitchEnabled = true, AutoConnectEnabled = true }
                };
            }
            if (_session.PreferencesMigration < 2 && !SavedConnectionMode(json))
            {
                // 2.6.0 made TUN the default for new installs. A state saved without a mode was proxy
                // mode: keep it (the user is asked once, never switched silently).
                _session = _session with { Preferences = _session.Preferences with { ConnectionMode = ColituConnectionModes.Proxy } };
            }
            _session = _session with
            {
                Preferences = _session.Preferences.Normalize(),
                PreferencesMigration = CurrentPreferencesMigration
            };
            SaveState();
        }
        catch
        {
            _session = new ColituVpnSession { PreferencesMigration = CurrentPreferencesMigration };
        }
        // The panel's last Adaptive Connect 3.0 switch holds until the next server list.
        ColituAdaptiveConnect3.SetRemote(_session.AdaptiveConnect3Remote == true);
    }

    private void SaveState()
    {
        _session = _session with
        {
            Status = Status,
            SelectedServerId = SelectedServer?.Id ?? _session.SelectedServerId,
            ConnectedAt = ConnectedAt,
            SelectionMode = _session.SelectionMode,
            Preferences = _session.Preferences.Normalize(),
            AdaptiveMemory = _adaptive.Snapshot(DateTimeOffset.UtcNow),
            FingerprintMemory = _fpMemory.Snapshot()
        };
        // The UI and the watchdog (thread pool) both save; one writer at a time, never a torn file.
        lock (_stateLock)
        {
            var temp = $"{StatePath()}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(_session, _jsonOptions));
                File.Move(temp, StatePath(), overwrite: true);
            }
            catch (Exception ex)
            {
                // A locked or unwritable file must not break connecting or status updates.
                Logging.SaveLog("ColituVpnService.SaveState", ex);
                try { File.Delete(temp); } catch { }
            }
        }
    }

    private static string StatePath() => Utils.GetConfigPath("colitu-vpn-state.json");

    internal sealed record ColituTrafficProbeResult(bool Success, string Detail, int? LatencyMs = null);
}

/// <summary>What a direct check outside the tunnel found when the tunnel stopped carrying traffic.</summary>
public enum ColituPathState
{
    /// <summary>Internet and server answer: the transport stalled.</summary>
    Reachable,
    /// <summary>The internet works but the server does not answer.</summary>
    ServerUnreachable,
    /// <summary>Nothing answers: the computer's own connection is down.</summary>
    Offline
}

public enum ColituVpnStatus
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Error
}

/// <summary>The account has no active plan; the UI sends the user to the plan page.</summary>
public sealed class ColituPlanRequiredException() : Exception(Loc.I["err.noPlan"]);

/// <summary>The plan's device limit paused this computer (403 DEVICE_OVER_LIMIT).</summary>
public sealed class ColituDevicePausedException(ColituDeviceOverLimit info) : Exception(Loc.I["paused.short"])
{
    public ColituDeviceOverLimit Info { get; } = info;
}

/// <summary>A connection failure whose message is already localized for the user.</summary>
public sealed class ColituConnectException(string message, Exception? inner = null, bool offline = false) : Exception(message, inner)
{
    /// <summary>The device itself had no internet: no server or transport is to blame.</summary>
    public bool Offline { get; } = offline;

    /// <summary>Whether <paramref name="ex"/> or one of its inner exceptions is an offline <see cref="ColituConnectException"/>.</summary>
    public static bool IsOffline(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is ColituConnectException { Offline: true })
            {
                return true;
            }
        }
        return false;
    }
}

public sealed class ColituDashboardData
{
    public ColituAccount? Account { get; init; }
    public ColituServersResponse Servers { get; init; } = new();
    public ColituStatsResponse Stats { get; init; } = new();
    public ColituVpnServer? SelectedServer { get; init; }
    public ColituVpnStatus Status { get; init; }
}

public sealed class ColituServersResponse
{
    public bool ActiveSubscription { get; set; }
    public bool PremiumAllowed { get; set; }
    public bool Unlimited { get; set; }
    public string? Tier { get; set; }
    public ColituFreeQuota? FreeQuota { get; set; }
    public List<ColituVpnServer> Servers { get; set; } = [];
    /// <summary>Multihop (double VPN) routes; empty when the panel offers none.</summary>
    public List<ColituVpnServer> Multihop { get; set; } = [];
    public ColituVpnServer? SelectedServer { get; set; }
    /// <summary>ISO-2 country of this device's IP as the panel saw it; null when unknown (or the VPN was on).</summary>
    public string? ClientCountry { get; set; }
    /// <summary>The panel's opaque key of this device's ISP network; null when unknown.</summary>
    public string? ClientNetwork { get; set; }
    /// <summary>Opaque token of that network for protocol observations; null when unknown.</summary>
    public string? NetworkToken { get; set; }
    /// <summary>Protocols the network hints call blocked on that network (empty: none).</summary>
    public List<string> NetworkHintsBlocked { get; set; } = [];
    /// <summary>Protocols that worked for most devices on that network, best first (Adaptive Connect 3.0).</summary>
    public List<string> NetworkHintsPreferred { get; set; } = [];
    /// <summary>Servers the hints call blocked in this country (an address block): tried last in automatic mode.</summary>
    public List<string> NetworkHintsServers { get; set; } = [];
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device; null when the panel did not send one.</summary>
    public bool? AdaptiveConnect3 { get; set; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>); null when the panel did not send one.</summary>
    public bool? AcEngine4 { get; set; }
    /// <summary>AC4 whitelist check: domestic hosts per country (upper-case ISO-2); empty when none.</summary>
    public Dictionary<string, List<string>> WhitelistProbe { get; set; } = [];
    /// <summary>TLS measurement targets (<c>measure_targets</c>); null when absent or empty.</summary>
    public ColituMeasureTargets? MeasureTargets { get; set; }
    /// <summary><c>features.tls_probe_events</c>: the panel takes the TLS probe event fields (false when absent).</summary>
    public bool TlsProbeEvents { get; set; }
    /// <summary><c>fingerprint_policy</c> (FP-SPEC §2); null when the panel sent none (old panel: the endpoint's own fingerprint).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; set; }
    /// <summary><c>features.fp_events</c>: the panel takes the <c>fingerprint</c> of connect events (false when absent).</summary>
    public bool FingerprintEvents { get; set; }
    /// <summary>The panel refused the list because the account has no active plan.</summary>
    public bool PlanRequired { get; set; }
}

public sealed class ColituVpnServer
{
    public string? Id { get; set; }
    public string? LocationId { get; set; }
    public string? Name { get; set; }
    public string? DisplayName { get; set; }
    public string? City { get; set; }
    public string? Region { get; set; }
    public string? CountryCode { get; set; }
    public string? Country { get; set; }
    public bool Premium { get; set; }
    public bool Free { get; set; }
    public bool? AllowFree { get; set; }
    public bool? AllowPremium { get; set; }
    public bool Available { get; set; } = true;
    public bool Locked { get; set; }
    /// <summary>A hidden CSL test node (alpha tester accounts): a manual choice only, automatic mode never picks it.</summary>
    public bool Alpha { get; set; }
    /// <summary>The panel recommends this server (<c>recommended</c> in /servers): first inside its country, with a badge.</summary>
    public bool Recommended { get; set; }
    /// <summary>AC4: works under mobile operators' whitelists (<c>whitelist_ok</c>); only these are candidates in whitelist mode.</summary>
    public bool WhitelistOk { get; set; }
    /// <summary>Protocols the panel lists for the server (lower case); the AC4 candidates are server × protocol.</summary>
    public List<string> Protocols { get; set; } = [];
    /// <summary>The panel's load as sent: low, medium, high; null when unknown.</summary>
    public string? LoadLevel { get; set; }
    public string? RequiredPlan { get; set; }
    public bool Hidden { get; set; }
    public bool RetainedHiddenSelection { get; set; }
    public bool Online { get; set; }
    public int? Ping { get; set; }
    public bool IsPingLoading { get; set; }
    public bool PingFailed { get; set; }
    public bool PingEstimated { get; set; }
    public double? Load { get; set; }
    public string? Host { get; set; }
    public int? Port { get; set; }
    public string? HealthCheckedAt { get; set; }
    public string? TestUrl { get; set; }
    /// <summary>Use-case categories from the panel (streaming, gaming, privacy, speed, torrent, ai).</summary>
    public List<string> Categories { get; set; } = [];
    /// <summary>Service tags from the panel (chatgpt, netflix, youtube_adfree...); only <c>youtube_adfree</c> is shown here, unknown keys are ignored.</summary>
    public List<string> Services { get; set; } = [];
    public bool HasAdFreeYoutube => Services.Contains("youtube_adfree");
    /// <summary>A multihop route (double VPN): <see cref="Entry"/> node, then <see cref="Exit"/> node. The list item's id is the route id.</summary>
    public bool IsMultihop { get; set; }
    public string? RouteSlug { get; set; }
    public ColituRouteEndpoint? Entry { get; set; }
    public ColituRouteEndpoint? Exit { get; set; }
    public string Quality => PingQuality(Ping);
    public string PingDisplay => IsPingLoading
        ? "Checking..."
        : Ping is > 0
            ? $"{Ping.Value} ms"
            : "— ms";
    public int PingSortValue => Ping is > 0 ? Ping.Value : 9999;
    public string PingColor => Ping is > 0
        ? Ping <= 80 ? "#00E5A0" : Ping <= 200 ? "#FFB547" : "#FF6B81"
        : "#5A6896";
    /// <summary>Locations list section header; assigned when the list is built.</summary>
    public string? GroupLabel { get; set; }
    public string PlanLabel => Locked ? "LOCKED" : Load switch
    {
        <= 40 => "LOW LOAD",
        <= 70 => "MEDIUM LOAD",
        > 70 => "HIGH LOAD",
        _ => "ONLINE"
    };
    public string Location => string.Join(", ", new[] { City, Country }.Where(item => !string.IsNullOrWhiteSpace(item)));
    public string FlagCode
    {
        get
        {
            var code = (CountryCode ?? "").Trim().ToUpperInvariant();
            if (string.Equals(code, "UK", StringComparison.OrdinalIgnoreCase))
            {
                code = "GB";
            }
            return IsValidCountryCode(code) ? code.ToLowerInvariant() : "xx";
        }
    }
    public Uri FlagResourceUri => new($"pack://application:,,,/flags/{FlagCode}.svg", UriKind.Absolute);
    /// <summary>The bundled flag of a country code; null for a code that is not two letters.</summary>
    public static Uri? FlagUriFor(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (code == "UK") code = "GB";
        return IsValidCountryCode(code) ? new Uri($"pack://application:,,,/flags/{code.ToLowerInvariant()}.svg", UriKind.Absolute) : null;
    }
    public bool HasLocalFlag => FlagCode != "xx";
    public string FlagEmoji => CountryFlag(FlagCode.ToUpperInvariant());
    public bool HasFlagImage => HasLocalFlag;
    public string FlagFallbackText => HasLocalFlag ? FlagEmoji : "--";
    public string? FlagSvgUrl => FlagResourceUri.ToString();
    public string? FlagImageUrl => null;

    public void ApplyPing(int? ping, bool measured = true)
    {
        if (ping is > 0)
        {
            Ping = ping;
            PingFailed = false;
            PingEstimated = !measured;
            return;
        }

        Ping = null;
        PingFailed = !measured;
        PingEstimated = false;
    }

    private static string PingQuality(int? ping)
    {
        if (ping is null or <= 0) return "Unknown";
        if (ping <= 80) return "Excellent";
        if (ping <= 200) return "Good";
        return "High";
    }

    private static string CountryFlag(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        if (!IsValidCountryCode(code)) return "??";

        var chars = code
            .SelectMany(ch => char.ConvertFromUtf32(0x1F1E6 + ch - 'A'))
            .ToArray();
        return new string(chars);
    }

    private static bool IsValidCountryCode(string? countryCode)
    {
        var code = (countryCode ?? "").Trim().ToUpperInvariant();
        return code.Length == 2 && code.All(ch => ch is >= 'A' and <= 'Z');
    }
}

public sealed class ColituVpnConfigResponse
{
    public string? ServerId { get; set; }
    public ColituVpnServer? Server { get; set; }
    public string? ConfigType { get; set; }
    public string? ProtocolType { get; set; }
    /// <summary>Share links for every candidate transport, primary first.</summary>
    public string? RawConfig { get; set; }
    public List<ColituConfigCandidate> Candidates { get; set; } = [];
    public ulong Revision { get; set; }
    public string? ExpiresAt { get; set; }
    public DateTimeOffset? OfflineGraceUntil { get; set; }
    public bool Unlimited { get; set; }
    /// <summary>CSL alpha settings of this server for this device; null when it offers none.</summary>
    public ColituCslConfig? Csl { get; set; }
    /// <summary>The panel's credentials_pending: the node had not confirmed this device's new credential yet.</summary>
    public bool CredentialsPending { get; set; }
}

public sealed class ColituConnectResponse
{
    public bool Ok { get; set; }
    public string? Status { get; set; }
    public ColituVpnServer? SelectedServer { get; set; }
}

public sealed class ColituStatsResponse
{
    public bool Ok { get; set; }
    public ColituSubscription? Subscription { get; set; }
    public bool Unlimited { get; set; }
    public ColituUsageStats Stats { get; set; } = new();
}

public sealed class ColituUsageStats
{
    public long TotalUsedBytes { get; set; }
    public long TotalConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
    public ColituUsageDay Today { get; set; } = new();
    public List<ColituUsageDay> Days { get; set; } = [];
}

public sealed class ColituUsageDay
{
    public string? Date { get; set; }
    public long UsedBytes { get; set; }
    public long ConnectedSeconds { get; set; }
    [JsonConverter(typeof(FlexibleIntJsonConverter))]
    public int ServersUsed { get; set; }
}

public sealed class FlexibleIntJsonConverter : JsonConverter<int>
{
    public override int Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt32(out var value) ? value : 0,
            JsonTokenType.String => int.TryParse(reader.GetString(), out var value) ? value : 0,
            JsonTokenType.StartArray => CountArrayItems(ref reader),
            JsonTokenType.Null => 0,
            _ => SkipAndReturnZero(ref reader)
        };
    }

    public override void Write(Utf8JsonWriter writer, int value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value);
    }

    private static int CountArrayItems(ref Utf8JsonReader reader)
    {
        var count = 0;
        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray)
            {
                return count;
            }

            count += 1;
            if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
            {
                reader.Skip();
            }
        }

        return count;
    }

    private static int SkipAndReturnZero(ref Utf8JsonReader reader)
    {
        if (reader.TokenType is JsonTokenType.StartArray or JsonTokenType.StartObject)
        {
            reader.Skip();
        }

        return 0;
    }
}

public sealed class ColituBestServerResponse
{
    public bool Ok { get; set; }
    public ColituVpnServer? Server { get; set; }
    public int Score { get; set; }
}

public sealed class ColituPingEntry
{
    public string? ServerId { get; set; }
    public int? Ping { get; set; }
    public string? Quality { get; set; }
    public bool Online { get; set; }
    public string? MeasuredAt { get; set; }
}

public sealed class ColituPingAllResponse
{
    public bool Ok { get; set; }
    public string? RequestId { get; set; }
    public List<ColituPingEntry> Pings { get; set; } = [];
}

public sealed record ColituVpnPreferences(
    bool KillSwitchEnabled = true,
    bool DnsLeakProtectionEnabled = true,
    bool AutoConnectEnabled = true,
    bool SplitTunnelingEnabled = false,
    List<string>? SplitTunnelApps = null,
    string? PreviousRoutingId = null,
    string Language = "",
    // 2.6.0: new installs start in TUN mode (the whole computer); saved proxy-mode states keep proxy mode.
    string ConnectionMode = ColituConnectionModes.Tun,
    bool CloseToTray = true,
    bool AdBlockEnabled = false,
    // Privacy mode: no direct-routing exceptions (Russian sites and addresses go through the tunnel too).
    // Off here so states saved before the setting existed keep their behaviour; new installs start with ForNewInstall() (on).
    bool PrivacyModeEnabled = false,
    // The one-time notice about Russian sites leaving outside the tunnel has been shown.
    bool RuDirectNoticeShown = false,
    // Split tunnelling: off, bypass (listed apps/sites/addresses outside the VPN) or only (only they use it).
    string SplitTunnelMode = ColituSplitTunnelModes.Off,
    List<string>? SplitTunnelDomains = null,
    List<string>? SplitTunnelNetworks = null,
    // The kill switch keeps the local network (printers, the router page) reachable.
    bool KillSwitchAllowLan = true,
    // A proxy-mode user from before 2.6.0 was asked once whether to switch to TUN mode.
    bool TunModePromptShown = false,
    // Local date (yyyy-MM-dd) the trial-ending banner was dismissed; it comes back the next day.
    string? TrialBannerDismissedOn = null,
    // Warm spare: a second path inside the core takes over within seconds when the first one dies.
    bool WarmSpareEnabled = true,
    // Advanced mode shows split tunnelling, connection mode, kill switch and the other expert settings.
    // On here, so users updating from a version without the setting keep what they saw; new installs
    // start in Simple mode (ForNewInstall).
    bool AdvancedMode = true,
    // Order of the Locations list: name (the order before 2.9), ping or load (ColituLocationSort).
    string LocationSort = ColituLocationSort.Name,
    // CSL alpha (Advanced mode): open TCP connections survive a carrier change; only on servers whose settings carry "csl".
    bool CslAlphaEnabled = false,
    // Growth cards: set the first time the app saw a connected tunnel (never reset); the home invite card needs it.
    bool InviteCardEligible = false,
    // ISO-8601 UTC time the home invite card was closed; it stays hidden for ColituReferral.CardDismissDays.
    string? InviteCardDismissedAt = null,
    // The connection method the user picked on the home screen ("" = automatic): it is tried first, the others stay as fallback.
    string PreferredTransport = "",
    // Expiry of the last Premium (bought, gifted or from an invite) seen on this install: back on the free
    // plan, home says once that it ended (ColituUpsell). Cleared when the user closes that banner.
    string? PremiumSeenUntil = null,
    // Starred servers (ids), newest first: Locations, Home and the tray offer them (ColituServerPicks).
    List<string>? FavoriteServerIds = null,
    // The last three servers connected to (ids), newest first.
    List<string>? RecentServerIds = null,
    // ColituGecko F-14/F-15: the highest configuration "issued" gecko-client accepted and the highest revision it held per skin;
    // given back at the next start so that an older configuration or skin descriptor is refused.
    long GeckoMinIssued = 0,
    Dictionary<string, long>? GeckoSkinRevs = null)
{
    /// <summary>
    /// Preferences of a first run (no saved state yet): privacy mode on, Simple mode. The record
    /// defaults stay as they were for saved states that predate the settings.
    /// </summary>
    public static ColituVpnPreferences ForNewInstall() => new() { PrivacyModeEnabled = true, AdvancedMode = false };

    public bool IsTunMode => string.Equals(ConnectionMode, ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase);

    public ColituVpnPreferences Normalize()
    {
        var language = Loc.Normalize(Language);
        var connectionMode = string.Equals(ConnectionMode?.Trim(), ColituConnectionModes.Tun, StringComparison.OrdinalIgnoreCase)
            ? ColituConnectionModes.Tun
            : ColituConnectionModes.Proxy;

        return this with
        {
            // Full paths since 2.6.0; bare names saved by older builds can't be picked in the list and are dropped.
            SplitTunnelApps = ColituSplitTunnel.NormalizeList(SplitTunnelApps, ColituSplitTunnel.NormalizeApp, ColituSplitTunnel.MaxApps),
            SplitTunnelDomains = ColituSplitTunnel.NormalizeList(SplitTunnelDomains, ColituSplitTunnel.NormalizeDomain, ColituSplitTunnel.MaxDomains),
            SplitTunnelNetworks = ColituSplitTunnel.NormalizeList(SplitTunnelNetworks, ColituSplitTunnel.NormalizeNetwork, ColituSplitTunnel.MaxNetworks),
            SplitTunnelMode = ColituSplitTunnelModes.Normalize(SplitTunnelMode),
            Language = language,
            ConnectionMode = connectionMode,
            LocationSort = ColituLocationSort.Normalize(LocationSort),
            PreferredTransport = ColituTransportChoice.Normalize(PreferredTransport),
            FavoriteServerIds = ColituServerPicks.Normalize(FavoriteServerIds, ColituServerPicks.MaxFavorites),
            RecentServerIds = ColituServerPicks.Normalize(RecentServerIds, ColituServerPicks.MaxRecent)
        };
    }

}

/// <summary>The warm spare planned for the next core start: which primary profile it backs and with what.</summary>
/// <summary>Retry window for a server whose new credentials the node has not confirmed yet.</summary>
internal static class ColituCredentialSettle
{
    public static TimeSpan Window(bool automatic) => automatic ? ColituVpnService.CredentialSettleAutomatic : ColituVpnService.CredentialSettleManual;

    /// <summary>Another retry fits when it starts (after the retry interval) inside the window.</summary>
    public static bool ShouldRetry(TimeSpan elapsed, TimeSpan window) => elapsed + ColituVpnService.CredentialRetryInterval < window;
}

internal sealed record ColituSparePlan(string PrimaryIndexId, ProfileItem Spare, string Protocol, string? ServerId, string Reason = "", string? NextServerId = null);

/// <summary>Another server's transports for the warm spare (automatic mode).</summary>
internal sealed record ColituSpareServer(string ServerId, List<(string Protocol, ProfileItem Item)> Items, ColituVpnConfigResponse Config, bool Cached);

/// <summary>Parallel connect: only the spare on the next server carried traffic; it becomes the primary.</summary>
internal sealed class ColituSpareServerWins(ColituSpareServer spare, string protocol)
    : Exception($"the warm spare {spare.ServerId}/{protocol} carried traffic, the primary did not")
{
    public ColituSpareServer Spare { get; } = spare;
    public string Protocol { get; } = protocol;
}

/// <summary>The spare server's settings on their way.</summary>
internal sealed record ColituSpareFetch(string ServerId, Task<ColituSpareServer?> Task);

public sealed record ColituVpnSession
{
    public ColituVpnStatus Status { get; init; } = ColituVpnStatus.Disconnected;
    public string? SelectedServerId { get; init; }
    /// <summary>The selection is the virtual "Beyaz Liste" row of that server (vless-ws forced).</summary>
    public bool SelectedWhitelist { get; init; }
    public DateTimeOffset? ConnectedAt { get; init; }
    public string SelectionMode { get; init; } = ColituServerSelectionModes.Manual;
    public ColituVpnPreferences Preferences { get; init; } = new();
    /// <summary>Highest one-time preference migration applied to this saved state.</summary>
    public int PreferencesMigration { get; init; }
    /// <summary>Last non-empty <c>client_country</c> of the server list (the panel sends none through the VPN).</summary>
    public string? ClientCountry { get; init; }
    /// <summary>Last non-empty <c>client_network</c> of the server list; part of the Adaptive Connect network key.</summary>
    public string? ClientNetwork { get; init; }
    /// <summary>Adaptive Connect memory (expiring, per network).</summary>
    public List<ColituAdaptiveEntry>? AdaptiveMemory { get; init; }
    /// <summary>Learned uTLS fingerprint outcomes per network key (FP-SPEC §3; at most 8 networks × 10 names).</summary>
    public Dictionary<string, Dictionary<string, ColituFpRecord>>? FingerprintMemory { get; init; }
    /// <summary>The panel's <c>fingerprint_policy</c> of this network; null on an old panel (FP-SPEC §2).</summary>
    public ColituFpPolicy? FingerprintPolicy { get; init; }
    /// <summary>Network hints: the last network token, the client_network it belongs to and when it came.</summary>
    public string? NetworkToken { get; init; }
    public string? NetworkTokenNetwork { get; init; }
    public DateTimeOffset? NetworkTokenAt { get; init; }
    /// <summary>The physical network (<see cref="ColituNetwork.PhysicalNetworkFingerprint"/>) the token was issued on.</summary>
    public string? NetworkTokenPlace { get; init; }
    /// <summary>Protocols blocked on <see cref="NetworkHintsNetwork"/> according to the panel.</summary>
    public List<string>? NetworkHintsBlocked { get; init; }
    /// <summary>Protocols that worked for most devices on <see cref="NetworkHintsNetwork"/>, best first (stored with the blocked ones).</summary>
    public List<string>? NetworkHintsPreferred { get; init; }
    /// <summary>Servers blocked in the country of <see cref="NetworkHintsNetwork"/> according to the panel (stored with the blocked protocols).</summary>
    public List<string>? NetworkHintsServers { get; init; }
    public string? NetworkHintsNetwork { get; init; }
    /// <summary>The panel's Adaptive Connect 3.0 switch for this device, kept while the panel cannot be reached.</summary>
    public bool? AdaptiveConnect3Remote { get; init; }
    /// <summary>The panel's Adaptive Connect 4 switch (<c>features.ac_engine_4</c>), kept while the panel cannot be reached.</summary>
    public bool? AcEngine4Remote { get; init; }
    /// <summary>AC4 whitelist check: the panel's domestic hosts per country (<c>whitelist_probe</c>).</summary>
    public Dictionary<string, List<string>>? WhitelistProbe { get; init; }
    /// <summary>The last TLS measurement list of this account (cleared at sign-out).</summary>
    public ColituMeasureTargets? MeasureTargets { get; init; }
    /// <summary>Last TLS measurement run per network key.</summary>
    public Dictionary<string, DateTimeOffset>? MeasureRuns { get; init; }
    /// <summary>Recovery set: the last fetch attempt (at most one per 6 h) and the account it was made for.</summary>
    public DateTimeOffset? RecoveryAttemptAt { get; init; }
    public string? RecoveryAttemptUser { get; init; }
}

public static class ColituServerSelectionModes
{
    public const string Manual = "manual";
    public const string Best = "best";
}

public static class ColituConnectionModes
{
    public const string Proxy = "proxy";
    public const string Tun = "tun";
}

/// <summary>Result of a same-server core restart.</summary>
internal enum ColituCoreRestartOutcome
{
    Restarted,
    /// <summary>Did not run: the connection lock was busy, the tunnel was not up, or it was cancelled.</summary>
    Skipped,
    Failed
}

/// <summary>What turning the kill switch off does with its filters after the strict-route restart.</summary>
internal enum ColituStrictReleaseAction
{
    Release,
    ReleaseAndReconnect,
    /// <summary>Keep the filters: the non-strict core still runs; retry when the lock is free.</summary>
    Defer
}
