using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using v2rayN.Services;

namespace v2rayN.Views;

public partial class ColituMainWindow
{
    private List<ColituVpnServer> _servers = [];
    private ColituStatsResponse? _usage;
    private bool _planRequired;
    private ColituVpnStatus? _shownStatus;

    // ── Orb ────────────────────────────────────────────────────────────────
    private static readonly Color Violet = Color.FromRgb(0x9F, 0x8C, 0xFF);
    private static readonly Color Blue2 = Color.FromRgb(0x94, 0x83, 0xFF);
    private static readonly Color Lilac = Color.FromRgb(0xC4, 0xB5, 0xFD);
    private static readonly Color Pink = Color.FromRgb(0xE2, 0xD6, 0xFF);

    /// <summary>
    /// Drives the particle ring and the button glow like the phone power button:
    /// the ring idles when off, churns while connecting and glows when on.
    /// </summary>
    private void AnimateOrb(ColituVpnStatus status)
    {
        var busy = status is ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting;
        var on = status == ColituVpnStatus.Connected;

        OrbParticles.Energy = on ? 0.62 : busy ? 1.0 : 0.22;
        OrbParticles.Color = on ? Violet : Blue2;
        OrbParticles.Color2 = on ? Pink : Lilac;

        ConnectButton.ApplyTemplate();
        if (ConnectButton.Template.FindName("Glow", ConnectButton) is Ellipse glow)
        {
            if (on || busy)
            {
                glow.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 0.55 : 0.35, 0.8, TimeSpan.FromMilliseconds(on ? 1600 : 800))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new SineEase { EasingMode = EasingMode.EaseInOut }
                });
            }
            else
            {
                glow.BeginAnimation(OpacityProperty, new DoubleAnimation(0.28, TimeSpan.FromMilliseconds(600)) { EasingFunction = Ease });
            }
        }

        if (_shownStatus != status && on)
        {
            // A small spring when the tunnel comes up.
            var pop = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(700) };
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(1.06, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)), new SineEase()));
            pop.KeyFrames.Add(new EasingDoubleKeyFrame(1, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(700)), new BackEase { Amplitude = 0.4, EasingMode = EasingMode.EaseOut }));
            ConnectScale.BeginAnimation(ScaleTransform.ScaleXProperty, pop);
            ConnectScale.BeginAnimation(ScaleTransform.ScaleYProperty, pop);
        }

        var dotColor = on ? Color.FromRgb(0x5E, 0xE0, 0xA0) : busy ? Color.FromRgb(0xF5, 0xC3, 0x6B) : Color.FromRgb(0xFF, 0x6B, 0x7A);
        StatusDot.Fill = new SolidColorBrush(dotColor);
        StatusDotHalo.Fill = new SolidColorBrush(dotColor);
        if (on || busy)
        {
            var pulse = TimeSpan.FromSeconds(1.8);
            StatusDotHalo.BeginAnimation(OpacityProperty, new DoubleAnimation(0.6, 0, pulse) { RepeatBehavior = RepeatBehavior.Forever });
            StatusDotHaloScale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.8, 2.4, pulse) { RepeatBehavior = RepeatBehavior.Forever });
            StatusDotHaloScale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.8, 2.4, pulse) { RepeatBehavior = RepeatBehavior.Forever });
        }
        else
        {
            StatusDotHalo.BeginAnimation(OpacityProperty, null);
            StatusDotHalo.Opacity = 0;
        }
    }

    // ── Status ─────────────────────────────────────────────────────────────
    private void ApplyStatus()
    {
        if (HomeTitle == null)
        {
            return;
        }
        ApplyConnectionInfo();

        var status = _vpn.Status;
        var on = status == ColituVpnStatus.Connected;
        var busy = status is ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting;
        var blocked = !on && _vpn.KillSwitchEngaged;
        var loc = Loc.I;

        HomeTitle.Text = on ? loc["home.title.on"]
            : blocked ? loc["home.title.blocked"]
            : busy ? loc["home.title.connecting"]
            : _planRequired ? loc["home.title.noplan"]
            : _upsell.BlocksConnect ? loc["upsell.out.title"]
            : loc["home.title.off"];
        var overGecko = on && _vpn.ConnectedOverGecko;
        HomeSubtitle.Text = overGecko ? loc.Format("home.sub.on", ("server", $"ColituGecko · {loc["gecko.autoExit"]}"))
            : on ? loc.Format("home.sub.on", ("server", ServerLabel(_vpn.ConnectedServer) ?? loc["server.auto"]))
            : blocked ? loc[_vpn.KillSwitchHeldAfterCrash ? "home.sub.blockedCrash"
                : _vpn.KillSwitchHeldAfterFailure ? "home.sub.blockedFailed"
                : "home.sub.blocked"]
            : busy ? loc[_vpn.ConnectStage ?? "home.sub.connecting"]
            : _planRequired ? loc["home.sub.noplan"]
            : _upsell.BlocksConnect ? $"{UsedUpRenewText()} {loc["upsell.out.premium"]}"
            : status == ColituVpnStatus.Error && _vpn.LastError is { Length: > 0 } error ? error
            : loc["home.sub.off"];
        ConnectLabel.Text = on ? loc["home.tapOff"]
            : busy ? loc["home.tapCancel"]
            : _planRequired ? loc["plan.choose"]
            : _upsell.BlocksConnect ? loc["upsell.cta"]
            : loc["home.tap"];
        ConnectButton.ToolTip = on ? loc["home.disconnect"] : busy ? loc["home.cancel"] : loc["home.connect"];
        // Screen readers: what the button does now ("Connect" / "Disconnect"), not just "button".
        System.Windows.Automation.AutomationProperties.SetName(ConnectButton, loc[on || busy ? "home.disconnect" : "home.connect"]);
        if (on && !_vpn.IsAutoSelection && _vpn.ConnectedServer?.Id is { Length: > 0 } connectedId)
        {
            // Recently used: a server the user picked and the tunnel came up on (not the automatic choice).
            try
            {
                _vpn.RememberRecentServer(connectedId);
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituMainWindow.RememberRecentServer", ex);
            }
        }
        // Connected: the method in use. Otherwise the pick for the next connect (automatic when none).
        var protocol = on && _vpn.ConnectedProtocol is { Length: > 0 } active ? active : ColituTransportChoice.Shown(_vpn.PreferredTransport, _vpn.GeckoOffer);
        // A Whitelist row is a way in, not a protocol: the chip shows it, locked; the pick is kept.
        var whitelistChip = ColituTransportChoice.WhitelistChipLabel(_vpn.WhitelistSelected, loc["transport.vless-reality-relay"]);
        var method = whitelistChip ?? (protocol.Length > 0 ? ColituTransportNames.Of(protocol, loc) : loc["transport.auto"]);
        ProtocolChip.Visibility = Visibility.Visible;
        ProtocolChip.ToolTip = loc["home.protocol.hint"];
        // ColituGecko (connected over it, or picked for the next connect): the word shows as the animated
        // brand gradient instead of a plain method name.
        var geckoChip = whitelistChip == null && protocol == ColituTransportChoice.Gecko;
        ProtocolChipText.Text = geckoChip
            ? $"{loc["home.protocol"]} · ".ToUpper(loc.Culture)
            : whitelistChip != null
                ? $"{loc["home.protocol"]} · {method}".ToUpper(loc.Culture)
                : $"{loc["home.protocol"]} · {method} ▾".ToUpper(loc.Culture);
        ProtocolChipGecko.Visibility = geckoChip ? Visibility.Visible : Visibility.Collapsed;
        ProtocolChipGecko.ShowDot = overGecko;
        ProtocolChipTail.Visibility = geckoChip ? Visibility.Visible : Visibility.Collapsed;

        StatusChipText.Text = on ? loc["status.protected"]
            : blocked ? loc["status.blocked"]
            : status == ColituVpnStatus.Reconnecting ? loc["status.reconnecting"]
            : busy ? loc["status.connecting"]
            : loc["status.unprotected"];
        TrayIcon.ToolTipText = $"Colitu VPN · {StatusChipText.Text}";
        TrayConnectItem.Header = on || busy || blocked ? loc["tray.disconnect"] : loc["tray.connect"];
        UnblockButton.Visibility = blocked ? Visibility.Visible : Visibility.Collapsed;
        TryFastestButton.Visibility = status == ColituVpnStatus.Error && _vpn.OfferFastestServer && !_vpn.IsAutoSelection ? Visibility.Visible : Visibility.Collapsed;
        ApplyRuDirectIndicator();
        ApplySplitChip();
        ApplyProxyCoverageChip();

        if (_shownStatus != status)
        {
            AnimateOrb(status);
            _shownStatus = status;
        }
        ApplyLocationCard();
        UpdateSessionTimer();
        ApplyHomeMode();

        if (on && !_vpn.Preferences.InviteCardEligible)
        {
            // The first tunnel on this install: from now on the home screen may offer the invite card.
            try
            {
                _vpn.SetInviteCardEligible();
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituMainWindow.SetInviteCardEligible", ex);
            }
        }
        ApplyInviteCard();
    }

    private void UpdateSessionTimer()
    {
        if (SessionTimer == null)
        {
            return;
        }
        var duration = _vpn.GetConnectionDuration();
        SessionTimer.Text = $"{(int)duration.TotalHours:00}:{duration.Minutes:00}:{duration.Seconds:00}";
        // The button shows the session clock while connected and the power glyph otherwise.
        var on = _vpn.Status == ColituVpnStatus.Connected;
        SessionTimer.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        PowerIcon.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        // The clock ticks every second: the rotation countdown rides on it.
        ApplyRouteChip();
    }

    // ── Multihop route and rotating exit IP ────────────────────────────────
    private ColituRotationStatus? _rotationStatus;
    private string? _rotationNode;
    private DateTimeOffset _rotationPollAt = DateTimeOffset.MinValue;
    private DateTimeOffset _lastRotationPoll = DateTimeOffset.MinValue;
    private bool _rotationPolling;
    private int _rotationEpoch;

    /// <summary>
    /// A chip under the status: "Entry FI → Exit DE" on a multihop route; with a rotating IP the
    /// current exit and the time to the next change.
    /// </summary>
    private void ApplyRouteChip()
    {
        if (RouteChip == null)
        {
            return;
        }
        string? text = null;
        var connected = _vpn.Status == ColituVpnStatus.Connected;
        var server = connected ? _vpn.ConnectedServer : null;
        if (server is { IsMultihop: true })
        {
            ForgetRotationStatus();
            text = Loc.I.Format("multihop.home", ("entry", RouteEndText(server.Entry)), ("exit", RouteEndText(server.Exit)));
        }
        else if (connected && _vpn.RotationActive && server?.Id is { Length: > 0 } nodeId)
        {
            if (_rotationNode != nodeId)
            {
                // Another node: what the last one reported does not apply.
                _rotationNode = nodeId;
                ResetRotationStatus();
            }
            text = RotationText();
            PollRotationIfDue();
        }
        else
        {
            ForgetRotationStatus();
        }
        RouteChip.Visibility = text == null || !_vpn.AdvancedMode ? Visibility.Collapsed : Visibility.Visible;
        RouteChipText.Text = text?.ToUpper(Loc.I.Culture) ?? "";
    }

    private static string RouteEndText(ColituRouteEndpoint? end)
    {
        if (end?.Country is { } country)
        {
            return country;
        }
        var label = ColituServerNames.DisplayName(end?.Label);
        return label.Length > 0 ? label : "?";
    }

    private string? RotationText()
    {
        if (_rotationStatus is not { Active: true, CurrentExit: { } exit, NextChangeAt: { } next })
        {
            return null;
        }
        var exitName = ColituServerNames.DisplayName(exit.Label, exit.Country);
        var label = exit.Country is { Length: 2 } country && !string.Equals(exit.Label, country, StringComparison.OrdinalIgnoreCase)
            ? $"{exitName} ({country})"
            : exitName;
        var left = next - DateTimeOffset.UtcNow;
        return left > TimeSpan.Zero
            ? Loc.I.Format("rotation.home", ("exit", label), ("time", ColituRotation.FormatCountdown(left)))
            : Loc.I.Format("rotation.homeDue", ("exit", label));
    }

    /// <summary>Asks for the status at the announced change time, never more often than every 60 s.</summary>
    private void PollRotationIfDue()
    {
        var now = DateTimeOffset.UtcNow;
        if (_rotationPolling || now < _rotationPollAt || now - _lastRotationPoll < TimeSpan.FromSeconds(ColituRotation.MinStatusPollSeconds))
        {
            return;
        }
        _ = PollRotationAsync();
    }

    private async Task PollRotationAsync()
    {
        _rotationPolling = true;
        _lastRotationPoll = DateTimeOffset.UtcNow;
        var epoch = _rotationEpoch;
        try
        {
            var status = await _vpn.GetRotationStatusAsync();
            if (epoch != _rotationEpoch)
            {
                return;
            }
            _rotationStatus = status;
            var now = DateTimeOffset.UtcNow;
            // Inactive (the node is not in the rotation mesh, too few exits): look again later.
            _rotationPollAt = now + (status is { Active: true } ? ColituRotation.NextPollDelay(status.NextChangeAt, now) : TimeSpan.FromMinutes(5));
        }
        catch (Exception ex)
        {
            if (epoch == _rotationEpoch)
            {
                _rotationPollAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(ColituRotation.MinStatusPollSeconds);
            }
            Logging.SaveLog("ColituMainWindow.PollRotationAsync", ex);
        }
        finally
        {
            _rotationPolling = false;
        }
    }

    /// <summary>The shown status is stale (new node, new preference): poll again as soon as allowed.</summary>
    private void ResetRotationStatus()
    {
        _rotationStatus = null;
        _rotationPollAt = DateTimeOffset.MinValue;
        _rotationEpoch++;
    }

    private void ForgetRotationStatus()
    {
        if (_rotationStatus != null || _rotationNode != null)
        {
            _rotationNode = null;
            ResetRotationStatus();
        }
    }

    private async void ConnectButton_Click(object sender, RoutedEventArgs e) => await ToggleConnectionAsync();

    private async void Unblock_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            await _vpn.DisconnectAsync();
            ShowToast(Loc.I["info.disconnected"]);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.Unblock", ex);
            ShowToast(Loc.I["err.generic"], true);
        }
        ApplyStatus();
    }

    private DateTime _lastToggle;

    /// <summary>"Try the fastest server": automatic mode, then connect (only on this tap).</summary>
    private async void TryFastest_Click(object sender, RoutedEventArgs e)
    {
        _vpn.SelectAuto();
        ApplyLocationCard();
        _lastToggle = DateTime.MinValue;
        await ToggleConnectionAsync();
    }

    private async Task ToggleConnectionAsync()
    {
        // A double click would start a connection and cancel it again right away.
        if (DateTime.UtcNow - _lastToggle < TimeSpan.FromMilliseconds(600))
        {
            return;
        }
        _lastToggle = DateTime.UtcNow;
        var status = _vpn.Status;
        if (status is ColituVpnStatus.Connected or ColituVpnStatus.Connecting or ColituVpnStatus.Reconnecting)
        {
            try
            {
                await _vpn.DisconnectAsync();
                ShowToast(Loc.I["info.disconnected"]);
            }
            catch (Exception ex)
            {
                Logging.SaveLog("ColituMainWindow.Disconnect", ex);
            }
            ApplyStatus();
            return;
        }

        if (_planRequired && !_offline)
        {
            Navigate("plan");
            return;
        }

        if (_upsell.BlocksConnect && !_offline)
        {
            // The panel would refuse: look again first (a new month, or Premium bought on the website).
            await RefreshDataAsync();
            if (_upsell.BlocksConnect)
            {
                ShowQuotaUsedUp();
                return;
            }
        }

        try
        {
            await _vpn.ConnectSavedAsync();
            _ = RefreshUsageSoonAsync();
        }
        catch (ColituPlanRequiredException)
        {
            _planRequired = true;
            ApplyAccount();
            ShowToast(Loc.I["err.noPlan"], true);
            Navigate("plan");
        }
        catch (ColituDevicePausedException paused)
        {
            await ShowPausedAsync(paused.Info);
        }
        catch (Exception ex) when (ColituUpsell.IsQuotaError(ex))
        {
            // The free month's traffic is used up: fresh numbers for the banner, then the way to Premium.
            await RefreshDataAsync();
            ShowQuotaUsedUp();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, true);
        }
        finally
        {
            ApplyStatus();
        }
    }

    private async Task RefreshUsageSoonAsync()
    {
        await Task.Delay(TimeSpan.FromSeconds(3));
        _usage = await _vpn.GetStatsAsync().ContinueWith(task => task.IsCompletedSuccessfully ? task.Result : _usage);
        ApplyAccount();
    }

    // ── Location card ──────────────────────────────────────────────────────
    private void ApplyLocationCard()
    {
        if (_vpn.ConnectedOverGecko)
        {
            // ColituGecko picks its exit itself: no server city, the protocol and "automatic exit".
            var gecko = new ColituServerRow { IsAuto = true, Title = "ColituGecko", Subtitle = Loc.I["gecko.autoExit"] };
            HomeFlag.Content = gecko;
            HomeServerTitle.Text = gecko.Title;
            HomeServerSubtitle.Text = gecko.Subtitle;
            HomeServerCheck.Background = (Brush)FindResource("SuccessBrush");
            HomeServerCheck.BorderBrush = (Brush)FindResource("SuccessBrush");
            HomeServerCheckMark.Visibility = Visibility.Visible;
            ApplyServerShortcuts();
            return;
        }
        // "Best server" shows the server it connects to first (the same rank[0] the connect uses).
        var server = _vpn.Status is ColituVpnStatus.Connected && _vpn.ConnectedServer != null
            ? _vpn.ConnectedServer
            : _vpn.IsAutoSelection ? _vpn.RecommendedServer : _vpn.SelectedServer ?? _servers.FirstOrDefault(s => s.Id == _vpn.SavedServerId);
        var row = server == null ? ColituServerRow.Auto() : ColituServerRow.From(server);
        if (_vpn.IsAutoSelection && server != null)
        {
            row.Subtitle = Loc.I["server.auto"] + " · " + row.Subtitle;
        }
        HomeFlag.Content = row;
        HomeServerTitle.Text = row.Title;
        HomeServerSubtitle.Text = row.Subtitle;
        var connected = _vpn.Status == ColituVpnStatus.Connected;
        HomeServerCheck.Background = connected ? (Brush)FindResource("SuccessBrush") : Brushes.Transparent;
        HomeServerCheck.BorderBrush = (Brush)FindResource(connected ? "SuccessBrush" : "DimBrush");
        HomeServerCheckMark.Visibility = connected ? Visibility.Visible : Visibility.Collapsed;
        ApplyServerShortcuts();
    }

    /// <summary>
    /// Up to three favourite / recently used servers under "Change server": one click does what a
    /// click on that row in Locations does. Hidden while there are none.
    /// </summary>
    private void ApplyServerShortcuts()
    {
        if (HomeShortcuts == null)
        {
            return;
        }
        HomeShortcuts.Children.Clear();
        var shortcuts = ShortcutServers();
        HomeShortcuts.Visibility = shortcuts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        HomeShortcuts.Columns = Math.Max(1, shortcuts.Count);
        var pickedId = _vpn.IsAutoSelection ? null : _vpn.SavedServerId;
        foreach (var server in shortcuts)
        {
            var row = ColituServerRow.From(server);
            var label = Loc.I.Format("home.shortcut", ("server", row.Title));
            var picked = string.Equals(server.Id, pickedId, StringComparison.OrdinalIgnoreCase);
            var content = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
            content.Children.Add(new Viewbox
            {
                Width = 18,
                Height = 18,
                Margin = new Thickness(0, 0, 6, 0),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new ContentPresenter { Content = row, ContentTemplate = (DataTemplate)FindResource(server.IsMultihop ? "FlagPairTemplate" : "FlagTemplate") }
            });
            content.Children.Add(new TextBlock { Text = row.Title, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 76 });
            var button = new Button
            {
                Content = content,
                Height = 32,
                Padding = new Thickness(8, 0, 8, 0),
                Margin = new Thickness(3, 0, 3, 0),
                Style = (Style)FindResource("SecondaryButton"),
                ToolTip = label,
                Tag = server
            };
            if (picked)
            {
                button.BorderBrush = (Brush)FindResource("ActiveTileEdgeBrush");
            }
            System.Windows.Automation.AutomationProperties.SetName(button, label);
            button.Click += ServerShortcut_Click;
            HomeShortcuts.Children.Add(button);
        }
    }

    private async void ServerShortcut_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ColituVpnServer server })
        {
            await PickServerAsync(server, ColituServerRow.From(server).Title);
        }
    }

    private static string? ServerLabel(ColituVpnServer? server)
    {
        if (server == null)
        {
            return null;
        }
        return ColituServerRow.From(server).Title;
    }

    private void LocationCard_Click(object sender, MouseButtonEventArgs e)
    {
        // A click on one of the card's buttons (a server shortcut) is that button's, not the card's.
        for (var node = e.OriginalSource as DependencyObject; node != null && node != sender; node = VisualTreeHelper.GetParent(node) ?? LogicalTreeHelper.GetParent(node))
        {
            if (node is System.Windows.Controls.Primitives.ButtonBase)
            {
                return;
            }
        }
        Navigate("locations");
    }

    private void ChangeServer_Click(object sender, RoutedEventArgs e) => Navigate("locations");

    // ── Plan card and account summary ──────────────────────────────────────
    private void ApplyAccount()
    {
        if (PlanName == null)
        {
            return;
        }

        var subscription = _auth.CurrentSubscription;
        var loc = Loc.I;
        var active = subscription?.Active == true;
        var status = subscription?.Status ?? "inactive";

        PlanName.Text = active ? PlanTitle(subscription!) : loc["plan.none"];
        PlanDetail.Text = active ? PlanDetailText(subscription!) : loc["plan.noneHint"];
        SetBadge(PlanBadge, PlanBadgeText, status);

        var limit = subscription?.TrafficLimitBytes;
        var used = _usage?.Stats.TotalUsedBytes ?? subscription?.TrafficUsedBytes ?? 0;
        TrafficBlock.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        if (limit is > 0)
        {
            TrafficText.Text = loc.Format("home.trafficOf", ("used", FormatBytes(used)), ("limit", FormatBytes(limit.Value)));
            TrafficTrack.Visibility = Visibility.Visible;
            var ratio = Math.Clamp((double)used / limit.Value, 0, 1);
            Dispatcher.BeginInvoke(() =>
            {
                TrafficFill.BeginAnimation(WidthProperty, new DoubleAnimation(Math.Max(6, TrafficTrack.ActualWidth * ratio), TimeSpan.FromMilliseconds(900)) { EasingFunction = Ease });
            }, DispatcherPriority.Loaded);
        }
        else
        {
            TrafficText.Text = used > 0 ? FormatBytes(used) : loc["home.unlimited"];
            TrafficTrack.Visibility = Visibility.Collapsed;
        }

        DevicesText.Text = subscription == null ? "—" : $"{Math.Max(1, subscription.DevicesUsed)} / {Math.Max(1, subscription.DeviceLimit)}";

        var free = IsFreePlan(subscription);
        var expiresSoon = active && !free && ExpiresAt(subscription!) is { } end && end - DateTimeOffset.UtcNow < TimeSpan.FromDays(3);
        PlanCtaButton.Visibility = !active || expiresSoon || free ? Visibility.Visible : Visibility.Collapsed;
        PlanCtaText.Text = free ? loc["upsell.cta"] : active ? loc["plan.extend"] : loc["plan.choose"];
        System.Windows.Automation.AutomationProperties.SetName(PlanCtaButton, PlanCtaText.Text);

        // Account page
        var email = _auth.CurrentUser?.Email ?? "";
        AccountEmail.Text = email;
        AvatarText.Text = email.Length >= 2 ? email[..2].ToUpperInvariant() : "C";
        AccountId.Text = _auth.CurrentUser?.Id is { Length: > 0 } id ? $"ID · {id[..Math.Min(8, id.Length)]}" : "";
        if (_auth.CurrentUser?.Company is { Name: { Length: > 0 } companyName })
        {
            AccountCompany.Text = loc.Format("account.company", ("name", companyName));
            AccountCompany.Visibility = Visibility.Visible;
        }
        else
        {
            AccountCompany.Visibility = Visibility.Collapsed;
        }
        AccountPlan.Text = active ? PlanTitle(subscription!) : loc["plan.none"];
        SetBadge(AccountPlanBadge, AccountPlanBadgeText, status);
        AccountUntil.Text = free ? loc["plan.freeHint"]
            : ExpiresAt(subscription) is { } until ? (ColituBillingService.IsLifetime(until, DateTimeOffset.UtcNow) ? loc["plan.lifetime"] : FormatDate(until))
            : "—";

        // Plan page strip
        CurrentPlanText.Text = active ? $"{PlanTitle(subscription!)} · {PlanDetailText(subscription!)}" : loc["plan.none"];
        SetBadge(CurrentPlanBadge, CurrentPlanBadgeText, status);
        CreditText.Text = loc.Format("brand.credit", ("brand", "COLITU LIMITED"));
        ApplyTrialBanner();
        ApplyUpsell();
    }

    /// <summary>The free plan: 1 GB a month, renewed on the 1st.</summary>
    private static bool IsFreePlan(ColituSubscription? subscription) =>
        string.Equals(subscription?.PlanName, "Free", StringComparison.OrdinalIgnoreCase);

    private string PlanTitle(ColituSubscription subscription)
    {
        if (IsFreePlan(subscription))
        {
            return Loc.I["plan.freeName"];
        }
        if (string.Equals(subscription.Status, "trialing", StringComparison.OrdinalIgnoreCase))
        {
            return Loc.I["plan.trialName"];
        }
        return string.IsNullOrWhiteSpace(subscription.PlanName) ? "Colitu VPN" : subscription.PlanName!;
    }

    private string PlanDetailText(ColituSubscription subscription)
    {
        if (IsFreePlan(subscription))
        {
            return Loc.I["plan.freeHint"];
        }
        if (ExpiresAt(subscription) is not { } end)
        {
            return "";
        }
        if (ColituBillingService.IsLifetime(end, DateTimeOffset.UtcNow))
        {
            // A lifetime plan ends in 2126: "No expiry", not "36,493 days left".
            return Loc.I["plan.lifetime"];
        }
        var left = end - DateTimeOffset.UtcNow;
        var leftText = left.TotalDays >= 1
            ? Loc.I.Count("day", (long)Math.Floor(left.TotalDays))
            : Loc.I.Count("hour", Math.Max(1, (long)Math.Ceiling(left.TotalHours)));
        return $"{Loc.I.Format("plan.until", ("date", FormatDate(end)))} · {Loc.I.Format("plan.left", ("left", leftText))}";
    }

    private static DateTimeOffset? ExpiresAt(ColituSubscription? subscription)
    {
        return DateTimeOffset.TryParse(subscription?.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var value)
            ? value
            : null;
    }

    private void SetBadge(Border badge, TextBlock text, string status)
    {
        var key = status switch
        {
            "active" => "plan.status.active",
            "trialing" => "plan.status.trialing",
            "expired" => "plan.status.expired",
            "quota_exceeded" => "plan.status.quota",
            _ => "plan.status.inactive"
        };
        text.Text = Loc.I[key];
        var active = status is "active" or "trialing";
        // Lavender badge with dark text when active, rose glass otherwise (ColituBadge).
        // Active: the lavender gradient slowly breathes between the brand violets (ActiveBadgeBrush).
        badge.Background = active ? ActiveBadgeBrush(badge) : new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0x6B, 0x7A));
        badge.BorderBrush = Brushes.Transparent;
        text.Foreground = (Brush)FindResource(active ? "OnAccentBrush" : "DangerBrush");
    }

    /// <summary>Free plan: Plans opens with the plan that fits preselected (<see cref="OpenPlans"/>).</summary>
    private void PlanCta_Click(object sender, RoutedEventArgs e) => OpenPlans(suggest: IsFreePlan(_auth.CurrentSubscription));

    private static string FormatDate(DateTimeOffset value) => value.ToLocalTime().ToString(Loc.I.Language == "zh" ? "yyyy年M月d日" : "d MMMM yyyy", Loc.I.Culture);

    private static string FormatBytes(long bytes)
    {
        string[] units = Loc.I.Language == "ru" ? ["Б", "КБ", "МБ", "ГБ", "ТБ"] : ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return $"{value.ToString(unit == 0 ? "0" : "0.#", Loc.I.Culture)} {units[unit]}";
    }

    // ── Preferences (home quick settings and the settings page) ───────────
    private bool _applyingPreferences;

    private void ApplyPreferencesToUi()
    {
        _applyingPreferences = true;
        try
        {
            var preferences = _vpn.Preferences;
            var tun = preferences.IsTunMode;
            HomeModeTun.IsChecked = SettingsModeTun.IsChecked = tun;
            HomeModeProxy.IsChecked = SettingsModeProxy.IsChecked = !tun;
            HomeKillSwitch.IsChecked = SettingsKillSwitch.IsChecked = preferences.KillSwitchEnabled;
            SettingsKillSwitchLan.IsChecked = preferences.KillSwitchAllowLan;
            HomeAutoConnect.IsChecked = SettingsAutoConnect.IsChecked = preferences.AutoConnectEnabled;
            SettingsDns.IsChecked = preferences.DnsLeakProtectionEnabled;
            SettingsAdBlock.IsChecked = preferences.AdBlockEnabled;
            SettingsAdBlockRow.Visibility = ColituVpnService.AdBlockAvailable ? Visibility.Visible : Visibility.Collapsed;
            SettingsAdBlockPaused.Visibility = ColituVpnService.AdBlockPaused(preferences) ? Visibility.Visible : Visibility.Collapsed;
            SettingsPrivacy.IsChecked = preferences.PrivacyModeEnabled;
            SettingsWarmSpare.IsChecked = preferences.WarmSpareEnabled;
            SettingsCsl.IsChecked = preferences.CslAlphaEnabled;
            SettingsTray.IsChecked = preferences.CloseToTray;
            SettingsStartup.IsChecked = _vpn.LaunchAtStartup;
            ApplyInsightUi();
            ApplyModeHint();
            ApplySplitUi();
            ApplyRotationUi();
            ApplyUiMode();
        }
        finally
        {
            _applyingPreferences = false;
        }
    }

    private void ApplyModeHint()
    {
        if (ModeHint != null)
        {
            ModeHint.Text = Loc.I[_vpn.Preferences.IsTunMode ? "settings.mode.tunHint" : "settings.mode.proxyHint"];
        }
    }

    private async void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_applyingPreferences || !IsLoaded || sender is not RadioButton { Tag: string mode })
        {
            return;
        }
        var normalized = mode == ColituConnectionModes.Tun ? ColituConnectionModes.Tun : ColituConnectionModes.Proxy;
        if (_vpn.Preferences.ConnectionMode == normalized)
        {
            return;
        }
        await SavePreferencesAsync(_vpn.Preferences with { ConnectionMode = normalized, TunModePromptShown = true });
        if (normalized == ColituConnectionModes.Proxy)
        {
            // Said every time proxy mode is chosen: what it leaves unprotected.
            ShowToast(Loc.I["proxy.coverage"], true);
        }
    }

    private async void Preference_Click(object sender, RoutedEventArgs e)
    {
        if (_applyingPreferences || !IsLoaded || sender is not CheckBox box)
        {
            return;
        }
        var on = box.IsChecked == true;
        var preferences = _vpn.Preferences;
        preferences = box == HomeKillSwitch || box == SettingsKillSwitch ? preferences with { KillSwitchEnabled = on }
            : box == HomeAutoConnect || box == SettingsAutoConnect ? preferences with { AutoConnectEnabled = on }
            : box == SettingsDns ? preferences with { DnsLeakProtectionEnabled = on }
            : box == SettingsAdBlock ? preferences with { AdBlockEnabled = on }
            : box == SettingsPrivacy ? preferences with { PrivacyModeEnabled = on, RuDirectNoticeShown = true }
            : box == SettingsTray ? preferences with { CloseToTray = on }
            : box == SettingsKillSwitchLan ? preferences with { KillSwitchAllowLan = on }
            : box == SettingsWarmSpare ? preferences with { WarmSpareEnabled = on }
            : box == SettingsCsl ? preferences with { CslAlphaEnabled = on }
            : preferences;
        await SavePreferencesAsync(preferences);
    }

    private async Task SavePreferencesAsync(ColituVpnPreferences preferences)
    {
        // In TUN mode the kill switch also decides the core's strict routing, so it needs a
        // reconnect too (in proxy mode it only acts when the tunnel drops).
        var tunnelSettingsChanged = preferences.ConnectionMode != _vpn.Preferences.ConnectionMode
            || preferences.DnsLeakProtectionEnabled != _vpn.Preferences.DnsLeakProtectionEnabled
            || preferences.AdBlockEnabled != _vpn.Preferences.AdBlockEnabled
            || preferences.PrivacyModeEnabled != _vpn.Preferences.PrivacyModeEnabled
            || preferences.WarmSpareEnabled != _vpn.Preferences.WarmSpareEnabled
            || preferences.CslAlphaEnabled != _vpn.Preferences.CslAlphaEnabled
            || SplitSettingsChanged(preferences, _vpn.Preferences)
            || (preferences.IsTunMode && preferences.KillSwitchEnabled != _vpn.Preferences.KillSwitchEnabled);
        try
        {
            await _vpn.UpdatePreferencesAsync(preferences);
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.SavePreferencesAsync", ex);
        }
        ApplyPreferencesToUi();

        if (tunnelSettingsChanged && _vpn.Status == ColituVpnStatus.Connected)
        {
            // Mode, kill switch, DNS protection, ad blocking and privacy mode are part of the core config: reconnect to apply.
            try
            {
                await _vpn.ReconnectAsync();
            }
            catch (Exception ex)
            {
                ShowToast(ex.Message, true);
            }
            ApplyStatus();
        }
        else if (!tunnelSettingsChanged)
        {
            ShowToast(Loc.I["settings.saved"]);
        }
    }

    // ── Privacy mode (Russian sites outside the tunnel) ───────────────────
    private const string SplitTunnelingDocPath = "split-tunneling";

    /// <summary>
    /// Russian destinations are always direct, so the chip and the one-time notice that used to
    /// announce the exception are no longer shown.
    /// </summary>
    private void ApplyRuDirectIndicator()
    {
        if (RuDirectChip == null)
        {
            return;
        }
        RuDirectChip.Visibility = Visibility.Collapsed;
        RuDirectNotice.Visibility = Visibility.Collapsed;
    }

    private void RuDirectChip_Click(object sender, MouseButtonEventArgs e)
    {
        Navigate("settings");
        SettingsPrivacyRow.BringIntoView();
    }

    private void PrivacyScope_Click(object sender, RoutedEventArgs e) =>
        OpenUrl($"https://docs.colitu.com/{Loc.I.Language}/{SplitTunnelingDocPath}");

    private async void RuDirectNoticeKeep_Click(object sender, RoutedEventArgs e)
    {
        RuDirectNotice.Visibility = Visibility.Collapsed;
        try
        {
            await _vpn.UpdatePreferencesAsync(_vpn.Preferences with { RuDirectNoticeShown = true });
        }
        catch (Exception ex)
        {
            Logging.SaveLog("ColituMainWindow.RuDirectNoticeKeep_Click", ex);
        }
    }

    private async void RuDirectNoticeEnable_Click(object sender, RoutedEventArgs e)
    {
        RuDirectNotice.Visibility = Visibility.Collapsed;
        await SavePreferencesAsync(_vpn.Preferences with { PrivacyModeEnabled = true, RuDirectNoticeShown = true });
    }
    /// <summary>The protocol chip opens the connection method menu; a new pick reconnects a live tunnel.</summary>
    private void ProtocolChip_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_vpn.WhitelistSelected)
        {
            // Locked while a Whitelist row is picked: there is no method to choose there.
            e.Handled = true;
            return;
        }
        var loc = Loc.I;
        var offer = _vpn.GeckoOffer;
        var current = ColituTransportChoice.Shown(_vpn.PreferredTransport, offer);
        var menu = new ContextMenu { PlacementTarget = ProtocolChip, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        foreach (var entry in ColituTransportChoice.Menu(offer))
        {
            var method = entry.Method;
            var item = new MenuItem
            {
                Header = method == ColituTransportChoice.Gecko ? GeckoMenuHeader(entry.Enabled, loc)
                    : method.Length == 0 ? loc["transport.auto"] : ColituTransportNames.Of(method, loc),
                IsCheckable = entry.Enabled,
                IsChecked = method == current,
                IsEnabled = entry.Enabled
            };
            if (method == ColituTransportChoice.Gecko)
            {
                System.Windows.Automation.AutomationProperties.SetName(item, entry.Enabled ? "ColituGecko" : $"ColituGecko, {loc["gecko.unavailable"]}");
            }
            item.Click += async (_, _) => await PickTransportAsync(method);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
        e.Handled = true;
    }

    /// <summary>The ColituGecko menu entry: the animated label; offered but unavailable now: greyed out with the reason.</summary>
    private static FrameworkElement GeckoMenuHeader(bool enabled, Loc loc)
    {
        var header = new StackPanel { Orientation = Orientation.Horizontal };
        header.Children.Add(new ColituGeckoLabel { Palette = ColituGeckoPalette.Auto, ShowDot = enabled });
        if (!enabled)
        {
            header.Children.Add(new TextBlock { Text = $" · {loc["gecko.unavailable"]}", VerticalAlignment = VerticalAlignment.Center });
        }
        return header;
    }

    private async Task PickTransportAsync(string method)
    {
        if (method == _vpn.PreferredTransport)
        {
            return;
        }
        _vpn.SetPreferredTransport(method);
        ApplyStatus();
        if (_vpn.Status != ColituVpnStatus.Connected)
        {
            return;
        }
        try
        {
            await _vpn.ReconnectAsync();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message, true);
        }
        ApplyStatus();
    }
}
