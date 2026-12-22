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

public partial class ColituVpnService : IColituKillSwitchControl
{
    public static ColituVpnService Instance { get; } = new(live: true);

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
    private volatile bool _userDisconnected;
    /// <summary>Counts Disconnect: a connect asked for before one, and still waiting for its turn, is dropped.</summary>
    private int _disconnects;
    /// <summary>Every read-change-write of <see cref="_session"/>: the UI, the watchdog and gecko-client's output all change it.</summary>
    private readonly object _sessionGate = new();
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

    /// <summary>
    /// <paramref name="live"/> false: the simulation tests' service, which has no timers and hears no real
    /// process. What touches the computer or the network (<c>private protected virtual</c> members) is replaced there.
    /// </summary>
    private protected ColituVpnService(bool live)
    {
        _hold = new ColituKillSwitchHold(this);
        ColituInsights.Instance.Touch();
        // The API path order: RU relays earlier in Russia, the whitelist relay first in whitelist mode.
        ColituEndpointList.RouteContextProvider = () => new ColituRouteContext(_session.ClientCountry, _whitelistMode);
        LoadState();
        if (!live)
        {
            return;
        }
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
        ColituGeckoStore.Instance.AccountForgotten += OnGeckoAccountForgotten;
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { LocationSort = mode } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { FavoriteServerIds = favorites } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { RecentServerIds = recent } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { PreferredTransport = normalized } };
        }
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
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { InviteCardEligible = true } };
        }
        SaveState();
    }

    /// <summary>Remembers (or forgets, with null) the end of the last Premium seen; only the preference is saved.</summary>
    public void SetPremiumSeenUntil(string? until)
    {
        if (Preferences.PremiumSeenUntil == until)
        {
            return;
        }
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { PremiumSeenUntil = until } };
        }
        SaveState();
    }

    /// <summary>The user closed the home invite card: hide it for ColituReferral.CardDismissDays days.</summary>
    public void DismissInviteCard(DateTimeOffset at)
    {
        lock (_sessionGate)
        {
            _session = _session with
            {
                Preferences = _session.Preferences with { InviteCardDismissedAt = at.UtcDateTime.ToString("o", System.Globalization.CultureInfo.InvariantCulture) }
            };
        }
        SaveState();
    }

    /// <summary>
    /// Switches between Simple and Advanced mode: only what the screens show changes (no reconnect).
    /// Going Simple with a multihop route picked, the next connect uses the automatic choice; a live
    /// connection is not touched.
    /// </summary>
    public void SetAdvancedMode(bool advanced)
    {
        lock (_sessionGate)
        {
            _session = _session with { Preferences = _session.Preferences with { AdvancedMode = advanced } };
        }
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

    /// <summary>Connects to <paramref name="server"/>, or to the panel's recommended node when null.</summary>
    public async Task ConnectAsync(ColituVpnServer? server)
    {
        var disconnects = Volatile.Read(ref _disconnects);
        await _connectionLock.WaitAsync();
        try
        {
            if (!TakeConnectTurn(disconnects))
            {
                return;
            }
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

    /// <summary>Under the connection lock: false when the user pressed Disconnect after asking for this connect.</summary>
    private bool TakeConnectTurn(int disconnects)
    {
        if (disconnects == Volatile.Read(ref _disconnects))
        {
            _userDisconnected = false;
            // Again after the flag: a Disconnect in between counted first and may have set it before.
            if (disconnects == Volatile.Read(ref _disconnects))
            {
                return true;
            }
        }
        _userDisconnected = true;
        LogConnection("Connect dropped: the user disconnected while it waited");
        return false;
    }

    /// <summary>The user (or Windows shutting down) wants no tunnel: ends a connect in progress and every retry.</summary>
    private void WantNoTunnel()
    {
        Interlocked.Increment(ref _disconnects);
        _userDisconnected = true;
        _connectCts?.Cancel();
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
        WantNoTunnel();
        ColituInsights.Instance.AbandonRecovery();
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
        try
        {
            await EnsureCoreReadyAsync();
            await StopCoreAsync();
            var proxyResult = await SetSystemProxyAsync(true);
            LogConnection($"Disconnect proxy restore result={proxyResult}");
            await RestoreProxyPreferenceAsync();
            await RestoreRoutingPreferenceAsync();
        }
        finally
        {
            // Whatever failed above: a disconnect never leaves the internet closed.
            ConnectedAt = null;
            ConnectedServer = null;
            await ReleaseKillSwitchAsync("disconnected by the user");
            SetStatus(ColituVpnStatus.Disconnected);
        }
    }

    /// <summary>Moves an active connection to <paramref name="server"/> (null = best server).</summary>
    public async Task SwitchServerAsync(ColituVpnServer? server)
    {
        var disconnects = Volatile.Read(ref _disconnects);
        _connectCts?.Cancel();
        await _connectionLock.WaitAsync();
        try
        {
            if (!TakeConnectTurn(disconnects))
            {
                return;
            }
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
            if (_userDisconnected)
            {
                LogConnection("Reconnect dropped: the user disconnected while it waited");
                return;
            }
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
        lock (_sessionGate)
        {
            _session = _session with
            {
                SelectedServerId = server?.Id,
                SelectedWhitelist = server != null && (whitelist ?? (_session.SelectedWhitelist && string.Equals(_session.SelectedServerId, server.Id, StringComparison.OrdinalIgnoreCase))),
                SelectionMode = server == null ? ColituServerSelectionModes.Best : ColituServerSelectionModes.Manual
            };
        }
        SaveState();
    }

    public async Task UpdatePreferencesAsync(ColituVpnPreferences preferences)
    {
        if (preferences.AdBlockEnabled != _session.Preferences.AdBlockEnabled)
        {
            // The user's switch: a pause from dead servers starts over.
            ColituAdBlock.Health.Reset();
        }
        lock (_sessionGate)
        {
            // gecko-client raises these while the settings screen holds its copy: never lowered by it.
            var current = _session.Preferences;
            var floor = ColituGeckoRules.MergeFloor(new ColituGeckoFloor(current.GeckoMinIssued, current.GeckoSkinRevs), preferences.GeckoMinIssued, preferences.GeckoSkinRevs);
            _session = _session with
            {
                Preferences = (preferences with { GeckoMinIssued = floor.MinIssued, GeckoSkinRevs = floor.SkinFloor?.ToDictionary(r => r.Key, r => r.Value) }).Normalize()
            };
        }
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
            await SetSystemProxyAsync(true);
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
            WantNoTunnel();
            SetStatus(ColituVpnStatus.Disconnected);
            Task.Run(async () =>
            {
                await StopCoreAsync();
                await SetSystemProxyAsync(true);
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
        lock (_sessionGate)
        {
            _session = _session with { RecoveryAttemptAt = null, RecoveryAttemptUser = null, AdaptiveConnect3Remote = null, MeasureTargets = null, MeasureRuns = null };
        }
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
    private protected virtual async Task StopCoreAsync()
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

    /// <summary>Points Windows at the local proxy, or (<paramref name="off"/>) gives the previous setting back.</summary>
    private protected virtual Task<bool> SetSystemProxyAsync(bool off) => SysProxyHandler.UpdateSysProxy(_config, off);

    /// <summary>Waits of the reconnect loops.</summary>
    private protected virtual Task PauseAsync(TimeSpan time) => Task.Delay(time);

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
        lock (_sessionGate)
        {
            _session = _session with { Status = status, ConnectedAt = ConnectedAt };
        }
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
        lock (_sessionGate)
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
        }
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
