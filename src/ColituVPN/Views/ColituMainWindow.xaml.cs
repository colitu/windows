using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;
using v2rayN.Services;

namespace v2rayN.Views;

/// <summary>
/// The Colitu shell: one window that hosts sign-in and the signed-in app, styled
/// like colitu.com. Page logic lives in the partial files next to this one.
/// </summary>
public partial class ColituMainWindow
{
    private static readonly IEasingFunction Ease = new ExponentialEase { EasingMode = EasingMode.EaseOut, Exponent = 6 };

    private readonly ColituVpnService _vpn = ColituVpnService.Instance;
    private readonly ColituAuthService _auth = ColituAuthService.Instance;
    private readonly ColituUpdateService _updater = ColituUpdateService.Instance;
    private readonly DispatcherTimer _clock;
    private readonly DispatcherTimer _refresh;
    private readonly DispatcherTimer _toastTimer;
    /// <summary>Every minute: runs the periodic update check when <see cref="ColituUpdateSchedule"/> says it is due.</summary>
    private readonly DispatcherTimer _updateTimer;
    private bool _exiting;
    private bool _trayHintShown;
    private string _page = "home";
    private bool _offline;
    private bool _navigating;
    /// <summary>Bumped on every sign-out: answers to requests of the previous account are dropped.</summary>
    private int _accountEpoch;
    private Task<bool>? _refreshRun;
    private int _refreshRunEpoch;

    public ColituMainWindow()
    {
        InitializeComponent();
        ApplyLanguage(_vpn.Preferences.Language);
        Loc.I.Changed += OnLanguageChanged;

        _vpn.StatusChanged += _ => Dispatcher.BeginInvoke(ApplyStatus);
        // ColituGecko comes and goes in the protocol menu with the panel's offer.
        _vpn.GeckoOfferChanged += () => Dispatcher.BeginInvoke(ApplyStatus);
        _vpn.Notice += key => Dispatcher.BeginInvoke(() =>
        {
            ShowToast(Loc.I[key], key.StartsWith("err", StringComparison.Ordinal));
            if (key is "warn.adBlockPaused" or "info.adBlockBack")
            {
                ApplyPreferencesToUi();
            }
            ApplyStatus();
        });
        _auth.SessionExpired += _ => Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await OnSessionExpiredAsync();
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituMainWindow.SessionExpired", ex);
            }
        });
        _updater.UpdateAvailable += info => Dispatcher.BeginInvoke(() => ShowUpdate(info));
        _vpn.StatusChanged += status => Dispatcher.BeginInvoke(() => OnStatusForUpdates(status));
        _updateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _updateTimer.Tick += (_, _) => OnUpdateTimerTick();

        _clock = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _clock.Tick += (_, _) => UpdateSessionTimer();
        _clock.Start();

        _refresh = new DispatcherTimer { Interval = TimeSpan.FromMinutes(5) };
        _refresh.Tick += async (_, _) => await RefreshDataAsync();

        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(4.5) };
        _toastTimer.Tick += (_, _) => HideToast();

        Loaded += OnLoaded;
        Closing += OnClosing;
        SourceInitialized += (_, _) => ApplyRoundedCorners();
        StateChanged += (_, _) =>
        {
            ApplyWindowShape();
            UpdateSupportPolling();
        };
        IsVisibleChanged += (_, _) => UpdateSupportPolling();
        Activated += async (_, _) => await AnswerDiagnosticsRequestAsync();
        Root.SizeChanged += (_, _) => UpdateRootClip();
        HeaderBar.SizeChanged += (_, _) => FitNav();

        BuildLanguageSelectors();
        InitPassport();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        TrayIcon.TrayMouseDoubleClick += (_, _) => ShowFromTray();
        TrayIcon.TrayLeftMouseUp += (_, _) => ShowFromTray();
        VersionText.Text = Loc.I.Format("settings.version", ("version", ColituAuthService.ClientVersion));
        try
        {
            await StartAsync();
        }
        catch (Exception ex)
        {
            // Never stay on the loading screen: offer sign-in (a saved session is kept).
            Logging.SaveLog("ColituMainWindow.StartAsync", ex);
            ShowAuth();
            ShowAuthError(Loc.I["err.generic"]);
        }
    }

    private async Task StartAsync()
    {
        ShowView(LoadingView);
        _ = CheckForUpdatesAsync(quiet: true, ColituUpdateTrigger.Startup);
        // Not only at start: every 6 hours, 15 minutes after a failed check, and after a connection.
        _updateTimer.Start();
        await _vpn.RecoverFromPreviousRunAsync();
        var initialize = _auth.InitializeAsync();
        // A slow or unreachable panel (common from Russia) kept the loading screen up and the
        // auto-connect waiting for up to a minute. With a saved session, continue after a few
        // seconds with the cached account; the check finishes in the background.
        var panelWait = StartupPanelWaitFor(_vpn.KillSwitchHeldAfterCrash);
        if (_auth.HasSession && await Task.WhenAny(initialize, Task.Delay(panelWait)) != initialize)
        {
            Logging.SaveLog($"ColituMainWindow | Panel did not answer within {panelWait.TotalSeconds:0} s at startup; starting with the saved account");
            _ = initialize.ContinueWith(task => Dispatcher.BeginInvoke(async () => await OnLateStartupStateAsync(task.Result)),
                CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
            await EnterAppAsync(offline: true);
            return;
        }
        var state = await initialize;
        if (state == ColituStartupState.DevicePaused)
        {
            await EnterAppAsync(offline: false);
            await ShowPausedAsync(_auth.DevicePaused);
            return;
        }
        if (state == ColituStartupState.VerificationRequired)
        {
            ShowVerify(codeJustSent: false);
            return;
        }
        if (state == ColituStartupState.SignedOut)
        {
            ShowAuth();
            if (_auth.SessionWasRevoked)
            {
                ShowAuthError(Loc.I["auth.expired"]);
            }
            return;
        }

        await EnterAppAsync(state == ColituStartupState.Offline);
    }

    private static readonly TimeSpan StartupPanelWait = TimeSpan.FromSeconds(6);

    /// <summary>
    /// How long start-up waits for the panel before it continues with the saved account. While the
    /// kill switch is held from the previous run (crash, reboot with auto-connect) the PC has no
    /// internet until the automatic connect: 2 s, so that connect is not held back for 6 s.
    /// </summary>
    internal static TimeSpan StartupPanelWaitFor(bool killSwitchHeld) => killSwitchHeld ? TimeSpan.FromSeconds(2) : StartupPanelWait;

    /// <summary>The startup check answered after the app had opened with the saved account.</summary>
    private async Task OnLateStartupStateAsync(ColituStartupState state)
    {
        try
        {
            switch (state)
            {
                case ColituStartupState.SignedOut:
                    await OnSessionExpiredAsync();
                    break;
                case ColituStartupState.VerificationRequired:
                    ShowVerify(codeJustSent: false);
                    break;
                case ColituStartupState.DevicePaused:
                    await ShowPausedAsync(_auth.DevicePaused);
                    break;
                case ColituStartupState.SignedIn when _offline && _auth.HasSession:
                    _offline = false;
                    _refresh.Interval = TimeSpan.FromMinutes(5);
                    await RefreshDataAsync(includeAccount: false);
                    break;
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.OnLateStartupStateAsync", ex);
        }
    }

    private async Task EnterAppAsync(bool offline)
    {
        _offline = offline;
        ShowView(AppView);
        NavHome.IsChecked = true;
        Navigate("home", animate: false);
        ApplyPreferencesToUi();
        ApplyAccount();
        ApplyStatus();
        _ = Dispatcher.BeginInvoke(FitNav, DispatcherPriority.Loaded);

        // A previous offline spell may have left the 20 s retry interval behind.
        _refresh.Interval = offline ? TimeSpan.FromSeconds(20) : TimeSpan.FromMinutes(5);
        _refresh.Start();
        StartSupportPolling();

        // Before the server list and usage are loaded: the tunnel must not wait for the panel
        // (up to 40 s more when it is slow). A plan that has run out is reported by the connect.
        // Not awaited: sign-in, verification and reset screens finish right away instead of
        // waiting (with a spinner) until the tunnel is up.
        if ((!_planRequired || offline) && _auth.DevicePaused == null)
        {
            _ = AutoConnectAsync();
        }
        else
        {
            // No auto-connect will come for a connection the kill switch held the internet for.
            _ = _vpn.ReleaseHeldKillSwitchAsync("no auto-connect (no plan or paused device)");
        }
        // Proxy-mode users from before 2.6.0 are asked once about TUN mode (never switched silently).
        if (_vpn.ShouldOfferTunMode && _auth.DevicePaused == null)
        {
            ShowTunPrompt();
        }

        if (offline)
        {
            ShowToast(Loc.I["home.offline"], true);
        }
        else
        {
            await RefreshDataAsync(includeAccount: false);
        }
    }

    private async Task AutoConnectAsync()
    {
        try
        {
            if (await _vpn.TryAutoConnectAsync())
            {
                ApplyStatus();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.AutoConnectAsync", ex);
            ApplyStatus();
        }
    }

    /// <summary>
    /// Reloads the account, plan, servers and usage. Also resumes an offline session.
    /// False when the panel could not be reached (the cached details stay on screen).
    /// Callers share a run that is still going for the same account: during an outage one run
    /// can outlast the 20 s timer, and runs that piled up behind it all hit the API at once
    /// when the network came back.
    /// </summary>
    private Task<bool> RefreshDataAsync(bool includeAccount = true)
    {
        if (_refreshRun is { IsCompleted: false } running && _refreshRunEpoch == _accountEpoch)
        {
            return running;
        }
        _refreshRunEpoch = _accountEpoch;
        _refreshRun = RefreshDataOnceAsync(includeAccount);
        return _refreshRun;
    }

    private async Task<bool> RefreshDataOnceAsync(bool includeAccount)
    {
        if (!_auth.HasSession)
        {
            return false;
        }
        var epoch = _accountEpoch;

        try
        {
            if (_offline)
            {
                var state = await _auth.ResumeAsync();
                if (epoch != _accountEpoch)
                {
                    return false;
                }
                if (state == ColituStartupState.SignedOut)
                {
                    await OnSessionExpiredAsync();
                    return false;
                }
                if (state == ColituStartupState.VerificationRequired)
                {
                    ShowVerify(codeJustSent: false);
                    return false;
                }
                if (state == ColituStartupState.Offline)
                {
                    return false;
                }
                _offline = false;
                _refresh.Interval = TimeSpan.FromMinutes(5);
            }
            else if (includeAccount)
            {
                await _auth.RefreshAccountAsync();
            }

            var servers = await _vpn.GetServersAsync();
            if (epoch != _accountEpoch)
            {
                return false;
            }
            _servers = servers.Servers;
            BuildCategoryFilter();
            _planRequired = servers.PlanRequired || _auth.CurrentSubscription?.Active != true;
            _usage = _planRequired ? null : await _vpn.GetStatsAsync();
            ApplyAccount();
            RenderServers();
            ApplyStatus();
            _ = MeasurePingsAsync();
            _ = RefreshNoticesAsync();
            OnInsightTick();
            if (_page == "account")
            {
                await LoadDevicesAsync();
            }
            return true;
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "SIGNED_OUT")
        {
            // Signed out while this ran; nothing to show.
            return false;
        }
        catch (ColituApiException ex) when (ex.ErrorCode is "DEVICE_OVER_LIMIT")
        {
            await ShowPausedAsync(ex.OverLimit);
            return false;
        }
        catch (ColituApiException ex) when (ex.Terminal)
        {
            await OnSessionExpiredAsync();
            return false;
        }
        catch (Exception ex) when (ColituVpnService.IsNetworkFailure(ex))
        {
            if (!_offline)
            {
                _offline = true;
                _refresh.Interval = TimeSpan.FromSeconds(20);
            }
            return false;
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.RefreshDataAsync", ex);
            return false;
        }
    }

    private async Task OnSessionExpiredAsync()
    {
        if (AuthView.Visibility == Visibility.Visible)
        {
            return;
        }
        try
        {
            await _vpn.ForgetAccountAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.OnSessionExpiredAsync", ex);
        }
        // A 403 DEVICE_REVOKED (not a 401) ends the session too: drop the saved tokens.
        _auth.DiscardSession();
        ClearAccountViews();
        ShowAuth();
        ShowAuthError(Loc.I["auth.expired"]);
        ShowFromTray();
    }

    /// <summary>Forgets what the signed-out account showed, so the next account never sees it.</summary>
    private void ClearAccountViews()
    {
        _accountEpoch++;
        StopSupportPolling();
        _servers = [];
        _usage = null;
        _planRequired = false;
        _offline = false;
        DeviceList.ItemsSource = null;
        DevicesTitle.Text = "";
        ClearInvite();
        HideSurvey();
        ClearNotices();
        ForgetPassport();
    }

    // ── Views and navigation ───────────────────────────────────────────────
    private void ShowView(FrameworkElement view)
    {
        foreach (var candidate in new FrameworkElement[] { LoadingView, AuthView, ResetView, VerifyView, MfaView, AppView })
        {
            candidate.Visibility = candidate == view ? Visibility.Visible : Visibility.Collapsed;
        }
        FadeIn(view, 10);
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        // Navigate checks the tab itself; that must not navigate (and load the page) twice.
        if (!_navigating && sender is RadioButton { Tag: string page } && IsLoaded)
        {
            Navigate(page);
        }
    }

    private void Navigate(string page, bool animate = true)
    {
        _page = page;
        var target = page switch
        {
            "locations" => (FrameworkElement)LocationsPage,
            "plan" => PlanPage,
            "account" => AccountPage,
            "settings" => SettingsPage,
            "support" => SupportPage,
            "invite" => InvitePage,
            "passport" => PassportPage,
            _ => HomePage
        };
        foreach (FrameworkElement child in Pages.Children)
        {
            child.Visibility = child == target ? Visibility.Visible : Visibility.Collapsed;
        }
        HomeBackdrop.Visibility = target == HomePage ? Visibility.Visible : Visibility.Collapsed;

        var nav = page switch
        {
            "locations" => NavLocations,
            "plan" => NavPlan,
            "account" => NavAccount,
            "settings" => NavSettings,
            "support" => NavSupport,
            "invite" or "passport" => null,
            _ => NavHome
        };
        if (nav == null)
        {
            foreach (var item in NavList.Children.OfType<RadioButton>())
            {
                item.IsChecked = false;
            }
        }
        else if (nav.IsChecked != true)
        {
            _navigating = true;
            try
            {
                nav.IsChecked = true;
            }
            finally
            {
                _navigating = false;
            }
        }
        NavThumb.BeginAnimation(OpacityProperty, new DoubleAnimation(nav == null ? 0 : 1, TimeSpan.FromMilliseconds(260)));
        MoveNavThumb(animate);
        if (animate)
        {
            FadeIn(target, 14);
        }
        if (target == HomePage)
        {
            StaggerIn(HomeCards);
        }

        switch (page)
        {
            case "locations":
                RenderServers();
                _ = MeasurePingsAsync();
                break;
            case "plan":
                _ = LoadPricingAsync();
                _ = LoadUsageHistoryAsync();
                break;
            case "account":
                _ = LoadDevicesAsync();
                break;
            case "support":
                _ = OpenSupportAsync();
                break;
            case "invite":
                _ = LoadInviteAsync();
                break;
            case "passport":
                OnPassportOpened();
                break;
            case "home":
                ApplyPassportHome();
                break;
        }
        UpdateSupportPolling();
    }

    /// <summary>
    /// Keeps the tab pill inside the header at every window width and language (six tabs, Russian
    /// labels are the longest): first centred between the fixed side columns with the normal
    /// spacing; then the side columns take only what they need and the tabs come closer; then
    /// the wordmark gives way to the mark alone; last a slightly smaller font.
    /// </summary>
    private void FitNav()
    {
        if (HeaderBar == null || HeaderBar.ActualWidth <= 0)
        {
            return;
        }
        var unlimited = new Size(double.PositiveInfinity, double.PositiveInfinity);
        var tabs = NavList.Children.OfType<RadioButton>().Where(tab => tab.Visibility == Visibility.Visible).ToList();
        double Tabs(double padding, double font)
        {
            var width = 8.0; // the pill's padding and border
            foreach (var tab in tabs)
            {
                tab.Padding = new Thickness(padding, 0, padding, 0);
                tab.FontSize = font;
                tab.Measure(unlimited);
                width += tab.DesiredSize.Width;
            }
            return width;
        }
        BrandWordmark.Visibility = Visibility.Visible;
        BrandLogoMark.Visibility = Visibility.Collapsed;
        BrandMark.Measure(unlimited);
        HeaderRight.Measure(unlimited);
        var total = HeaderBar.ActualWidth;
        var logo = BrandMark.DesiredSize.Width;
        // The C mark alone (28 px high) when the wordmark does not fit.
        const double mark = 34;
        var right = HeaderRight.DesiredSize.Width;
        const double Gap = 32;
        // Equal side columns keep the tab pill centred in the window.
        const double SideColumn = 240;

        void Columns(bool fixedSides)
        {
            HeaderLeftColumn.Width = fixedSides ? new GridLength(SideColumn) : GridLength.Auto;
            HeaderRightColumn.Width = fixedSides ? new GridLength(SideColumn) : GridLength.Auto;
        }

        var placed = false;
        if (logo <= SideColumn && right <= SideColumn && Tabs(20, 14) <= total - 2 * SideColumn - Gap)
        {
            Columns(true);
            placed = true;
        }
        foreach (var (wordmark, padding, font) in new[] { (true, 20.0, 14.0), (true, 16.0, 14.0), (true, 12.0, 14.0), (false, 16.0, 14.0), (false, 12.0, 14.0), (false, 10.0, 13.0) })
        {
            if (placed)
            {
                break;
            }
            var side = (wordmark ? logo : mark) + right;
            if (Tabs(padding, font) <= total - side - Gap || (padding == 10.0 && font == 13.0))
            {
                Columns(false);
                BrandWordmark.Visibility = wordmark ? Visibility.Visible : Visibility.Collapsed;
                BrandLogoMark.Visibility = wordmark ? Visibility.Collapsed : Visibility.Visible;
                placed = true;
            }
        }
        Dispatcher.BeginInvoke(() => MoveNavThumb(false), DispatcherPriority.Loaded);
    }

    private void MoveNavThumb(bool animate)
    {
        var active = NavList.Children.OfType<RadioButton>().FirstOrDefault(item => item.IsChecked == true);
        if (active == null || active.ActualWidth <= 0)
        {
            return;
        }

        var x = active.TranslatePoint(new Point(0, 0), NavList).X;
        if (!animate)
        {
            NavThumbShift.BeginAnimation(TranslateTransform.XProperty, null);
            NavThumb.BeginAnimation(WidthProperty, null);
            NavThumbShift.X = x;
            NavThumb.Width = active.ActualWidth;
            return;
        }

        var duration = TimeSpan.FromMilliseconds(520);
        NavThumbShift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(x, duration) { EasingFunction = Ease });
        NavThumb.BeginAnimation(WidthProperty, new DoubleAnimation(active.ActualWidth, duration) { EasingFunction = Ease });
    }

    private static void FadeIn(FrameworkElement element, double offset)
    {
        var shift = new TranslateTransform(0, offset);
        element.RenderTransform = shift;
        var duration = TimeSpan.FromMilliseconds(560);
        element.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { EasingFunction = Ease });
        shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offset, 0, duration) { EasingFunction = Ease });
    }

    // ── Language ───────────────────────────────────────────────────────────
    private void ApplyLanguage(string? language)
    {
        Loc.I.SetLanguage(language);
        var culture = Loc.I.Culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        FlowDirection = Loc.I.FlowDirection;
    }

    private void OnLanguageChanged()
    {
        var culture = Loc.I.Culture;
        CultureInfo.CurrentUICulture = culture;
        CultureInfo.DefaultThreadCurrentUICulture = culture;
        FlowDirection = Loc.I.FlowDirection;
        BuildLanguageSelectors();
        VersionText.Text = Loc.I.Format("settings.version", ("version", ColituAuthService.ClientVersion));
        ApplyAuthMode();
        ApplyAccount();
        ApplyStatus();
        ApplyModeHint();
        BuildCategoryFilter();
        RenderServers();
        ApplyVerifyTexts();
        ApplyMfaTexts();
        ApplySplitUi();
        RenderSupportList();
        RenderSupportChat();
        ApplyInvite();
        RenderSurvey();
        _ = LoadDevicesAsync();
        if (AppView.Visibility == Visibility.Visible)
        {
            // The panel writes the notices in the app's language.
            _ = RefreshNoticesAsync();
        }
        Dispatcher.BeginInvoke(FitNav, DispatcherPriority.Loaded);
    }

    private static string LanguageName(string language) =>
        language switch { "ru" => "Русский", "tr" => "Türkçe", "zh" => "中文", "fa" => "فارسی", _ => "English" };

    /// <summary>The country flag of each app language on the sign-in screen.</summary>
    private static string LanguageFlag(string language) =>
        language switch { "en" => "gb", "zh" => "cn", "fa" => "ir", _ => language };

    private void BuildLanguageSelectors()
    {
        // Sign-in: round flags (as on the phones and colitu.com/login).
        AuthFlagList.Children.Clear();
        foreach (var language in Loc.Languages)
        {
            var option = new RadioButton
            {
                GroupName = "AuthLang",
                Tag = language,
                Style = (Style)FindResource("FlagOption"),
                IsChecked = language == Loc.I.Language,
                ToolTip = LanguageName(language),
                FlowDirection = FlowDirection.LeftToRight
            };
            System.Windows.Automation.AutomationProperties.SetName(option, LanguageName(language));
            if (ColituVpnServer.FlagUriFor(LanguageFlag(language)) is { } flag)
            {
                option.Content = new SharpVectors.Converters.SvgViewbox { Source = flag, Width = 30, Height = 30, Stretch = Stretch.UniformToFill };
            }
            option.Checked += LanguageOption_Checked;
            AuthFlagList.Children.Add(option);
        }

        SettingsLanguageList.Children.Clear();
        foreach (var language in Loc.Languages)
        {
            var option = new RadioButton
            {
                Content = LanguageName(language),
                GroupName = "SettingsLang",
                Tag = language,
                Style = (Style)FindResource("SegmentOption"),
                IsChecked = language == Loc.I.Language,
                MinHeight = 40,
                FontSize = 13.5
            };
            option.Checked += LanguageOption_Checked;
            SettingsLanguageList.Children.Add(option);
        }
    }

    private async void LanguageOption_Checked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton { Tag: string language } || language == Loc.I.Language)
        {
            return;
        }

        try
        {
            // Rebuilding the selectors inside their own Checked event would recurse; defer it.
            await Dispatcher.InvokeAsync(() => ApplyLanguage(language), DispatcherPriority.Background);
            await _vpn.UpdatePreferencesAsync(_vpn.Preferences with { Language = language });
            // The account's e-mails and notices follow the app's language.
            _ = ColituAuthService.Instance.ReportLanguageAsync();
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.LanguageOption_Checked", ex);
        }
    }

    // ── Toast ──────────────────────────────────────────────────────────────
    private void ShowToast(string text, bool error = false)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }
        ToastText.Text = text;
        ToastDot.Fill = (Brush)FindResource(error ? "DangerBrush" : "SuccessBrush");
        var duration = TimeSpan.FromMilliseconds(450);
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(1, duration) { EasingFunction = Ease });
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(0, duration) { EasingFunction = Ease });
        _toastTimer.Stop();
        _toastTimer.Interval = TimeSpan.FromSeconds(Math.Clamp(text.Length / 14.0, 3.5, 8));
        _toastTimer.Start();
    }

    private void HideToast()
    {
        _toastTimer.Stop();
        var duration = TimeSpan.FromMilliseconds(400);
        Toast.BeginAnimation(OpacityProperty, new DoubleAnimation(0, duration) { EasingFunction = Ease });
        ToastShift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(16, duration) { EasingFunction = Ease });
    }

    // ── Motion ─────────────────────────────────────────────────────────────
    /// <summary>Fades and lifts the children of a panel in one after another.</summary>
    private static void StaggerIn(Panel panel, double offset = 18)
    {
        var index = 0;
        foreach (UIElement child in panel.Children)
        {
            var shift = new TranslateTransform(0, offset);
            child.RenderTransform = shift;
            var begin = TimeSpan.FromMilliseconds(80 * index++);
            var duration = TimeSpan.FromMilliseconds(640);
            child.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, duration) { BeginTime = begin, EasingFunction = Ease });
            shift.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(offset, 0, duration) { BeginTime = begin, EasingFunction = Ease });
        }
    }

    // ── Window chrome and tray ─────────────────────────────────────────────
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting)
        {
            return;
        }

        var keepRunning = _vpn.Preferences.CloseToTray && AppView.Visibility == Visibility.Visible;
        if (keepRunning)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                TrayIcon.ShowNotification("Colitu VPN", Loc.I["tray.hidden"]);
            }
            return;
        }

        e.Cancel = true;
        _ = ExitAsync();
    }

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Activate();
        Topmost = true;
        Topmost = false;
    }

    /// <summary>Called when a second copy of the app is started.</summary>
    public void BringToFront() => ShowFromTray();

    private void TrayOpen_Click(object sender, RoutedEventArgs e) => ShowFromTray();

    private async void TrayConnect_Click(object sender, RoutedEventArgs e)
    {
        if (AppView.Visibility != Visibility.Visible)
        {
            ShowFromTray();
            return;
        }
        if (_vpn.KillSwitchEngaged && _vpn.Status != ColituVpnStatus.Connected)
        {
            try
            {
                await _vpn.DisconnectAsync();
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituMainWindow.TrayConnect", ex);
            }
            ApplyStatus();
            return;
        }
        await ToggleConnectionAsync();
    }

    private async void TrayExit_Click(object sender, RoutedEventArgs e) => await ExitAsync();

    /// <summary>
    /// Rebuilt every time the tray menu opens: "Fastest server" and up to three favourite / recent
    /// servers between Connect and Quit, the current choice ticked. Picking one does what the
    /// Locations row does (a live tunnel moves over).
    /// </summary>
    private void TrayMenu_Opened(object sender, RoutedEventArgs e)
    {
        var menu = TrayMenu;
        foreach (var stale in menu.Items.OfType<FrameworkElement>().Where(item => Equals(item.Tag, TrayServerTag)).ToList())
        {
            menu.Items.Remove(stale);
        }
        if (AppView.Visibility != Visibility.Visible || !_auth.HasSession)
        {
            return;
        }

        var index = menu.Items.IndexOf(TrayExitSeparator);
        void Add(FrameworkElement item)
        {
            item.Tag = TrayServerTag;
            menu.Items.Insert(index++, item);
        }

        Add(new Separator());
        var auto = _vpn.IsAutoSelection;
        var fastest = new MenuItem { Header = Loc.I["tray.fastest"], IsCheckable = true, IsChecked = auto };
        fastest.Click += async (_, _) => await TrayPickAsync(null, Loc.I["server.auto"]);
        Add(fastest);
        var pickedId = auto ? null : _vpn.SavedServerId;
        // Favourites in a submenu (all of them), then up to three recently used ones; a click connects.
        var favorites = ResolveServers(_vpn.FavoriteServerIds).Where(server => server.Available).ToList();
        if (favorites.Count > 0)
        {
            var submenu = new MenuItem { Header = Loc.I["tray.favorites"] };
            foreach (var server in favorites)
            {
                submenu.Items.Add(TrayServerItem(server, pickedId));
            }
            Add(submenu);
        }
        foreach (var server in ResolveServers(_vpn.RecentServerIds).Where(server => server.Available && !favorites.Contains(server)).Take(3))
        {
            Add(TrayServerItem(server, pickedId));
        }
    }

    private MenuItem TrayServerItem(ColituVpnServer server, string? pickedId)
    {
        var title = ColituServerRow.From(server).Title;
        var item = new MenuItem
        {
            Header = title,
            IsCheckable = true,
            IsChecked = string.Equals(server.Id, pickedId, StringComparison.OrdinalIgnoreCase)
        };
        item.Click += async (_, _) => await TrayConnectToAsync(server, title);
        return item;
    }

    /// <summary>A server from the tray menu: picks it and, when the VPN is off, connects right away.</summary>
    private async Task TrayConnectToAsync(ColituVpnServer server, string title)
    {
        await TrayPickAsync(server, title);
        if (_vpn.Status == ColituVpnStatus.Disconnected && !_vpn.KillSwitchEngaged)
        {
            await ToggleConnectionAsync();
        }
    }

    private const string TrayServerTag = "tray-server";

    private async Task TrayPickAsync(ColituVpnServer? server, string title)
    {
        try
        {
            await PickServerAsync(server, title);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.TrayPickAsync", ex);
        }
    }

    private async Task ExitAsync()
    {
        if (_exiting)
        {
            return;
        }
        _exiting = true;
        Hide();
        try
        {
            // Also with the kill switch holding the internet closed (a failed connect, fail-closed):
            // quitting opens it again. Only a crash keeps it closed.
            if (ColituKillSwitchHold.DisconnectOnExit(_vpn.Status, _vpn.KillSwitchEngaged))
            {
                await _vpn.DisconnectAsync();
            }
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.ExitAsync", ex);
        }
        TrayIcon.Dispose();
        Application.Current.Shutdown();
    }

    private const double FrameRadius = 18;

    private void ApplyRoundedCorners()
    {
        // The window is transparent and draws its own rounded frame (WindowFrame), so the
        // corners are soft on Windows 10 and 11 alike. A maximized borderless window must
        // stop at the work area instead of covering the taskbar.
        var area = SystemParameters.WorkArea;
        MaxWidth = area.Width + 14;
        MaxHeight = area.Height + 14;
        try
        {
            var handle = new WindowInteropHelper(this).Handle;
            var dark = 1;
            DwmSetWindowAttribute(handle, 20, ref dark, sizeof(int));
        }
        catch
        {
            // Older Windows: no dark title-bar hint needed.
        }
        ApplyWindowShape();
    }

    private void ApplyWindowShape()
    {
        var maximized = WindowState == WindowState.Maximized;
        // A maximized chrome window hangs 7px past each screen edge.
        WindowFrame.Margin = maximized ? new Thickness(7) : new Thickness(0);
        WindowFrame.CornerRadius = new CornerRadius(maximized ? 0 : FrameRadius);
        WindowFrame.BorderThickness = new Thickness(maximized ? 0 : 1);
        UpdateRootClip();
    }

    private void UpdateRootClip()
    {
        if (Root.ActualWidth <= 0 || Root.ActualHeight <= 0)
        {
            return;
        }
        var radius = WindowState == WindowState.Maximized ? 0 : FrameRadius - 1;
        Root.Clip = new RectangleGeometry(new Rect(0, 0, Root.ActualWidth, Root.ActualHeight), radius, radius);
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    private static void OpenUrl(string url) => ColituShell.OpenUrl(url);

    private string LocalizedPath(string path) => $"{ColituAuthService.WebBaseUrl}{path}";
}
