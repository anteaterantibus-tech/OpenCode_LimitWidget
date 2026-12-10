using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using OpenCodeWidget.Controls;
using OpenCodeWidget.Models;
using OpenCodeWidget.Services;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace OpenCodeWidget;

public partial class MainWindow : Window
{
    private enum ErrorAction
    {
        Retry,
        Settings,
        Console,
    }

    private enum LoadLevel
    {
        Ok,
        Degraded,
        Outage,
    }

    private const double NormalWindowWidth = 412;
    private const double CompactWindowWidth = 332;
    private const double TaskbarBarWidth = 380;
    private const double TaskbarBarHeight = 36;

    private static CultureInfo Ru => Loc.Culture;

    private static readonly Dictionary<string, string> ModelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["deepseek-v4.1-flash"] = "DeepSeek V4.1 Flash",
        ["deepseek-v4-pro"] = "DeepSeek V4 Pro",
        ["gpt-6-luna"] = "GPT 6 Luna",
        ["gpt-5.6-luna"] = "GPT 5.6 Luna",
        ["glm-5.3"] = "GLM-5.3",
        ["glm-5.3-flash"] = "GLM-5.3 Flash",
        ["glm-5.2"] = "GLM-5.2",
        ["kimi-k3"] = "Kimi K3",
        ["kimi-k3.1-pro"] = "Kimi K3.1 Pro",
        ["kimi-k2.7-code"] = "Kimi K2.7 Code",
        ["qwen3.8-max"] = "Qwen3.8 Max",
        ["qwen3.8-flash"] = "Qwen3.8 Flash",
        ["grok-4.7"] = "Grok 4.7",
        ["minimax-m3"] = "MiniMax M3",
        ["minimax-m3.1-flash"] = "MiniMax M3.1 Flash",
    };

    private readonly SettingsStore _store;
    private readonly AppSettings _settings;
    private readonly DispatcherTimer _refreshTimer;
    private readonly DispatcherTimer _savePositionTimer;
    private readonly DispatcherTimer _fullscreenTimer;
    private readonly DispatcherTimer _taskbarTimer;
    private readonly ForegroundWatcher _foregroundWatcher;

    private GoApiClient _api;
    private readonly StatusApiClient _statusApi = new();
    private readonly RefreshPolicy _policy = new();
    private CancellationTokenSource? _refreshCts;
    private GoSnapshot? _lastSnapshot;
    private ServiceStatusResponse? _lastServiceStatus;
    private LoadForecast? _lastForecast;
    private LoadForecast? _modelForecast;
    private string? _focusModel;
    private LoadWindow? _loadWindow;
    private ErrorAction _errorAction = ErrorAction.Retry;
    private int _refreshGeneration;
    private bool _refreshing;
    private bool _exiting;
    private bool _settingsPrompted;
    private bool _settingsOpen;
    private bool _fullscreenActive;
    private bool _autoHidden;
    private bool _hiddenByUser;
    private long? _lastFiveHourUsed;
    private DateTimeOffset? _lastWorkAt;
    private string? _lastPeakToastWindow;
    private string? _peakSummary;
    private string? _forecastSummary;
    private string? _taskbarPlanTooltip;
    private double? _lastNormalLeft;
    private double? _lastNormalTop;
    private IntPtr _taskbarOwner = IntPtr.Zero;
    private uint _taskbarCreatedMessage;
    private bool _limitStateInitialized;
    private readonly Dictionary<string, LimitState> _limitState = new(StringComparer.Ordinal);
    private LimitToastWindow? _limitToast;
    private readonly List<MenuItem> _screenItems = new();

    private sealed class LimitState
    {
        public DateTimeOffset? ResetsAt { get; init; }
        public int Level { get; set; }
    }

    public MainWindow(SettingsStore store, AppSettings settings)
    {
        _store = store;
        _settings = settings;

        InitializeComponent();

        _api = new GoApiClient(store.GetApiKey(settings) ?? "");
        LimitSoundPlayer.Preload(_settings.NotifySoundId);

        _refreshTimer = new DispatcherTimer();
        _refreshTimer.Tick += (_, _) => _ = RefreshAsync();

        _savePositionTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        _savePositionTimer.Tick += (_, _) =>
        {
            _savePositionTimer.Stop();
            SaveWindowPosition();
        };

        _fullscreenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        _fullscreenTimer.Tick += (_, _) => CheckFullscreen();
        _fullscreenTimer.Start();

        _taskbarTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _taskbarTimer.Tick += (_, _) =>
        {
            if (!_settings.TaskbarMode || _fullscreenActive)
                return;

            if (_settings.HideInFullscreen && IsFullscreenOnWidgetMonitor())
                return;

            PositionTaskbar();
            EnsureTaskbarBarVisible();
        };

        _foregroundWatcher = new ForegroundWatcher();
        _foregroundWatcher.ForegroundChanged += OnForegroundChanged;
        _foregroundWatcher.Start();
        Closed += (_, _) => _foregroundWatcher.Dispose();

        Loc.Changed += OnLanguageChanged;
        Closed += (_, _) => Loc.Changed -= OnLanguageChanged;

        ApplySettings();
        ApplyMode(initial: true);
        PositionWindow();
        ApplyCachedSnapshot();

        Loaded += OnLoaded;
        Closing += OnClosing;
        LocationChanged += (_, _) =>
        {
            if (!IsVisible)
                return;
            _savePositionTimer.Stop();
            _savePositionTimer.Start();
        };

        if (Application.Current is { } application)
            application.SessionEnding += (_, _) => _exiting = true;
    }

    public bool HasKey => _api.HasKey;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        BeginAnimation(OpacityProperty, fade);

        if (!_api.HasKey)
        {
            ShowEmptyState();
            ShowBanner(
                Loc.Get("ErrNoKey"),
                ErrorAction.Settings,
                Loc.Get("ErrNoKeyTitle"));
            ApplyLinkState(LinkState.Down);
            PromptForSettings();
            return;
        }

        await RefreshAsync();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        _taskbarCreatedMessage = TaskbarLocator.RegisterWindowMessage("TaskbarCreated");
        TaskbarLocator.HideFromTaskbar(new WindowInteropHelper(this).Handle);

        if (PresentationSource.FromVisual(this) is HwndSource source)
        {
            source.AddHook(WndProc);
            Closed += (_, _) => source.RemoveHook(WndProc);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!_settings.TaskbarMode || _hiddenByUser || _fullscreenActive)
                    return;

                var handle = new WindowInteropHelper(this).Handle;
                if (handle == IntPtr.Zero)
                    return;

                if (_settings.HideInFullscreen && IsFullscreenOnWidgetMonitor())
                    return;

                _taskbarOwner = IntPtr.Zero;

                if (!IsVisible)
                    Show();

                PositionTaskbar();
                TaskbarLocator.KeepOnTop(handle);
            }), DispatcherPriority.Send);
        }

        return IntPtr.Zero;
    }

    private TimeSpan NormalRefreshInterval =>
        TimeSpan.FromSeconds(Math.Clamp(_settings.RefreshSeconds, 30, 3600));

    private void OnLanguageChanged()
    {
        if (_lastSnapshot is not null)
            ApplySnapshot(_lastSnapshot, cached: true);

        if (_lastServiceStatus is not null)
            ApplyServiceStatus(_lastServiceStatus, _lastSnapshot?.Activity);

        _ = RefreshAsync();
    }

    private void ResetRefreshInterval()
    {
        _refreshTimer.Interval = NormalRefreshInterval;
    }

    private void ApplySettings()
    {
        Topmost = _settings.TaskbarMode || _settings.AlwaysOnTop;
        _refreshTimer.Interval = NormalRefreshInterval;
        _refreshTimer.Start();
        _api = new GoApiClient(_store.GetApiKey(_settings) ?? "");
        FooterText.Text = Loc.Format("AutoRefreshFormat", FormatInterval(_settings.RefreshSeconds));
        LimitSoundPlayer.Preload(_settings.NotifySoundId);

        if (!_settings.NotifyOnLimits)
            _limitToast?.HideToast();
    }

    private void ApplyCachedSnapshot()
    {
        var cached = _store.LoadSnapshot();
        if (cached?.Status is null)
            return;

        _lastSnapshot = cached;
        _policy.SeedFromCache(cached.FetchedAt);
        _lastFiveHourUsed = cached.Status?.Access?.Meters?.FiveHour?.UsedMicroCents;
        ApplySnapshot(cached, cached: true);
    }

    public async Task RefreshAsync()
    {
        if (_refreshing)
            return;

        if (!_api.HasKey)
        {
            ShowEmptyState();
            ShowBanner(
                Loc.Get("ErrNoKey"),
                ErrorAction.Settings,
                Loc.Get("ErrNoKeyTitle"));
            ApplyLinkState(LinkState.Down);
            return;
        }

        _refreshing = true;
        var generation = ++_refreshGeneration;
        SetRefreshing(true);

        _refreshCts?.Cancel();
        _refreshCts = new CancellationTokenSource();
        var token = _refreshCts.Token;

        try
        {
            var status = await _api.GetStatusAsync(token);
            var activity = await _api.GetActivityAsync(token);
            var serviceStatus = await _statusApi.GetAsync(token);
            token.ThrowIfCancellationRequested();

            if (generation != _refreshGeneration)
                return;

            if (serviceStatus is not null)
                ApplyServiceStatus(serviceStatus, activity);

            var snapshot = new GoSnapshot
            {
                Status = status,
                Activity = activity,
                FetchedAt = DateTimeOffset.Now,
            };

            var fiveHourUsed = status.Access?.Meters?.FiveHour?.UsedMicroCents;
            if (fiveHourUsed is { } current && _lastFiveHourUsed is { } previous && current > previous)
                _lastWorkAt = DateTimeOffset.UtcNow;

            _lastFiveHourUsed = fiveHourUsed;

            _lastSnapshot = snapshot;
            _store.SaveSnapshot(snapshot);
            ApplySnapshot(snapshot, cached: false);
            EvaluateLimitAlerts(snapshot);

            var wasNetwork = _policy.LastKind == GoApiErrorKind.Network;
            var failures = _policy.ConsecutiveFailures;
            _policy.OnSuccess(DateTimeOffset.Now);

            if (wasNetwork && failures > 0)
                App.LogNote($"network restored after {failures} failures");

            HideBanner();
            ApplyLinkState(LinkState.Ok);
            ResetRefreshInterval();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // A newer refresh replaced this one.
        }
        catch (GoApiException ex)
        {
            if (generation == _refreshGeneration)
                HandleApiError(ex);
        }
        catch (Exception ex)
        {
            if (generation == _refreshGeneration)
            {
                var delay = _policy.OnFailure(
                    GoApiErrorKind.Server,
                    NormalRefreshInterval,
                    DateTimeOffset.Now);

                _refreshTimer.Interval = delay;

                if (_policy.ShouldLog)
                    App.Log(ex);
                else
                    App.LogNote($"unexpected failure #{_policy.ConsecutiveFailures}, retry in {delay.TotalSeconds:0}s");

                ApplyLinkState(_policy.State);

                if (_policy.BannerVisible)
                    ShowBanner(
                        Loc.Get("ErrUpdate"),
                        ErrorAction.Retry,
                        Loc.Get("ErrUpdateTitle"));
                else
                    HideBanner();
            }
        }
        finally
        {
            if (generation == _refreshGeneration)
            {
                _refreshing = false;
                SetRefreshing(false);
            }
        }
    }

    private void ApplySnapshot(GoSnapshot snapshot, bool cached)
    {
        var status = snapshot.Status;

        if (status?.Access?.Meters is { } meters)
        {
            ApplyMeter(FiveHourMeter, meters.FiveHour, Loc.Get("FiveHours"));
            ApplyMeter(WeekMeter, meters.Week, Loc.Get("Week"));
            ApplyMeter(MonthMeter, meters.Month, Loc.Get("Month"));

            ApplyCompactMeter(CompactFiveHour, meters.FiveHour, Loc.Get("FiveHourShort"));
            ApplyCompactMeter(CompactWeek, meters.Week, Loc.Get("WeekShort"));
            ApplyCompactMeter(CompactMonth, meters.Month, Loc.Get("MonthShort"));

            var plan = PlanName(status.Product);
            PlanBadge.Text = plan;
            CompactPlanBadge.Text = plan;

            UpdateTaskbarMeters(meters);

            var renewal = status.Access.EndsAt.ToLocalTime().ToString("d MMM", Ru);
            var ended = status.CancelAtPeriodEnd || status.Access.CancelAtPeriodEnd;
            var planText = ended
                ? $"{plan} В· {Loc.Format("PlanEnds", renewal)}"
                : $"{plan} В· {Loc.Format("PlanRenewal", renewal)}";

            SubtitleText.Text = planText;
            var planTooltip = planText;

            if (status.UseBalance)
            {
                SubtitleText.Text += Loc.Get("PlanExtra");
                planTooltip += Loc.Get("PlanExtraUsage");
            }

            PlanBadgeHost.ToolTip = planTooltip;
            CompactPlanBadgeHost.ToolTip = planTooltip;
            _taskbarPlanTooltip = planTooltip;

            if (!cached)
                HideBanner();
        }
        else
        {
            var plan = PlanName(status?.Product);
            PlanBadge.Text = plan;
            CompactPlanBadge.Text = plan;
            PlanBadgeHost.ToolTip = null;
            CompactPlanBadgeHost.ToolTip = null;
            _taskbarPlanTooltip = null;

            UpdateTaskbarMeters(null);
            ShowEmptyState(Loc.Get("NoData"));
            SubtitleText.Text = Loc.Get("GoInactive");

            if (!cached)
                ShowBanner(
                    Loc.Get("ErrNoSub"),
                    ErrorAction.Console,
                    Loc.Get("ErrNoSubTitle"));
        }

        UpdateActivity(snapshot.Activity);
        UpdatedText.Text = FormatUpdated(snapshot.FetchedAt);
        CompactUpdatedText.Text = FormatUpdated(snapshot.FetchedAt);
        FooterText.Text = cached
            ? Loc.Get("CachedRefreshing")
            : Loc.Format("AutoRefreshFormat", FormatInterval(_settings.RefreshSeconds));

        UpdateForecast(snapshot);
        UpdatePeakState();
        UpdatePriceIndicators();
        UpdateTaskbarMeters(status?.Access?.Meters);
    }

    private void UpdatePriceIndicators()
    {
        var now = DateTimeOffset.UtcNow;
        var peak = PeakPricing.AppliesTo(_focusModel) && PeakPricing.IsPeak(now);

        var brush = (Brush)FindResource(peak ? "WarningBrush" : "SuccessBrush");
        var tooltip = peak && PeakPricing.CurrentPeakEnd(now) is { } end
            ? Loc.Format("PricePeakTooltipFormat", end.ToLocalTime().ToString("HH:mm", Ru))
            : Loc.Get("PriceNormalTip");

        if (PeakPricing.AppliesTo(_focusModel))
        {
            var (first, second) = PeakPricing.LocalWindows(now, Ru);
            tooltip += "\n" + Loc.Format(
                "PricePeakWindowsFormat",
                FriendlyModel(_focusModel!),
                first,
                second);
        }

        PriceIcon.Foreground = brush;
        PriceIcon.ToolTip = tooltip;
        CompactPriceIcon.Foreground = brush;
        CompactPriceIcon.ToolTip = tooltip;
        TaskbarPriceIcon.Foreground = brush;
        TaskbarPriceIcon.ToolTip = tooltip;
    }

    private void UpdateForecast(GoSnapshot snapshot)
    {
        _forecastSummary = null;

        var access = snapshot.Status?.Access;
        var month = access?.Meters?.Month;

        if (access is null || month is null || month.LimitMicroCents <= 0)
        {
            UsageForecastText.Text = "";
            UsageForecastText.ToolTip = null;
            return;
        }

        var now = DateTimeOffset.Now;
        var resetLocal = access.EndsAt.ToLocalTime().ToString("d MMM", Ru);
        var used = month.UsedUsd;
        var limit = month.LimitUsd;
        var remaining = limit - used;

        if (remaining <= 0)
        {
            UsageForecastText.Text = Loc.Get("MonthExhausted");
            UsageForecastText.Foreground = (Brush)FindResource("DangerBrush");
            UsageForecastText.ToolTip = null;
            _forecastSummary = UsageForecastText.Text;
            return;
        }

        var elapsed = (now - access.StartsAt).TotalDays;
        if (elapsed < 0.2 || used <= 0)
        {
            UsageForecastText.Text = Loc.Get("MonthForecastNoData");
            UsageForecastText.Foreground = (Brush)FindResource("FaintBrush");
            UsageForecastText.ToolTip = null;
            return;
        }

        var perDay = used / (decimal)elapsed;
        var daysLeft = remaining / perDay;
        var estimate = now.AddDays((double)daysLeft);
        var estimateLocal = estimate.ToLocalTime().ToString("d MMM", Ru);

        string text;
        Brush brush;
        string tooltip;

        if (estimate >= access.EndsAt)
        {
            text = Loc.Format("MonthForecastLasts", resetLocal);
            brush = (Brush)FindResource("MutedBrush");
            tooltip = Loc.Format("MonthForecastLastsTooltipFormat", FormatUsd(perDay), resetLocal);
        }
        else if ((access.EndsAt - estimate).TotalDays <= 2)
        {
            text = Loc.Format("MonthForecastTight", resetLocal);
            brush = (Brush)FindResource("WarningBrush");
            tooltip = Loc.Format("MonthForecastTooltipFormat", FormatUsd(perDay), estimateLocal, resetLocal);
        }
        else
        {
            text = Loc.Format("MonthForecastEnds", estimateLocal);
            brush = (Brush)FindResource("DangerBrush");
            tooltip = Loc.Format("MonthForecastTooltipFormat", FormatUsd(perDay), estimateLocal, resetLocal);
        }

        UsageForecastText.Text = text;
        UsageForecastText.Foreground = brush;
        UsageForecastText.ToolTip = tooltip;
        _forecastSummary = text;
    }

    private void UpdatePeakState()
    {
        _peakSummary = null;

        if (!_settings.PeakWarnings || !PeakPricing.AppliesTo(_focusModel))
            return;

        var now = DateTimeOffset.UtcNow;
        if (!PeakPricing.IsPeak(now))
            return;

        if (_lastWorkAt is not { } work || now - work > TimeSpan.FromMinutes(10))
            return;

        if (!IsOpenCodeRunning())
            return;

        var endLocal = PeakPricing.CurrentPeakEnd(now)?.ToLocalTime().ToString("HH:mm", Ru);
        if (string.IsNullOrEmpty(endLocal))
            return;

        _peakSummary = Loc.Format("PeakFooterFormat", endLocal, FormatInterval(_settings.RefreshSeconds));

        if (_policy.State == LinkState.Ok)
            FooterText.Text = _peakSummary;

        var window = PeakPricing.CurrentPeakWindowKey(now);
        if (_lastPeakToastWindow == window || PeakPricing.MinutesLeft(now) <= 10)
            return;

        if (ShowPeakToast(endLocal))
            _lastPeakToastWindow = window;
    }

    private bool ShowPeakToast(string endLocal)
    {
        if (_fullscreenActive || _limitToast is { IsVisible: true })
            return false;

        var toast = EnsureLimitToast();

        var mainRect = IsVisible && ActualWidth > 1
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : Rect.Empty;

        var fallbackWidth = _settings.CompactMode ? CompactWindowWidth : NormalWindowWidth;
        toast.ShowMessage(Loc.Format("PeakToastFormat", endLocal), 70, mainRect, fallbackWidth);
        return true;
    }

    private static bool IsOpenCodeRunning()
    {
        foreach (var name in new[] { "OpenCode", "opencode" })
        {
            var processes = Process.GetProcessesByName(name);
            if (processes.Length == 0)
                continue;

            foreach (var process in processes)
                process.Dispose();

            return true;
        }

        return false;
    }

    private static void ApplyMeter(RingMeter ring, GoMeter? meter, string title)
    {
        if (meter is null || meter.LimitMicroCents <= 0)
        {
            ring.SetEmpty(title, Loc.Get("NoData"));
            return;
        }

        if (meter.ResetsAt is not { } resetsAt)
        {
            var idleTooltip = Loc.Format(
                "MeterIdleTooltipFormat",
                title,
                FormatUsd(meter.UsedUsd),
                FormatUsd(meter.LimitUsd));

            ring.SetData(meter.Percent, title, Loc.Get("WindowIdle"), idleTooltip);
            return;
        }

        var resetAt = resetsAt.ToLocalTime().ToString("d MMM, HH:mm", Ru);
        var tooltip = Loc.Format(
            "MeterTooltipFormat",
            title,
            FormatUsd(meter.UsedUsd),
            FormatUsd(meter.LimitUsd),
            resetAt,
            FormatCountdown(resetsAt));

        ring.SetData(meter.Percent, title, FormatCountdown(resetsAt), tooltip);
    }

    private static void ApplyCompactMeter(MiniMeter meter, GoMeter? data, string title)
    {
        if (data is null || data.LimitMicroCents <= 0)
        {
            meter.SetEmpty(title, Loc.Get("NoData"));
            return;
        }

        if (data.ResetsAt is not { } resetsAt)
        {
            var idleTooltip = Loc.Format(
                "MeterIdleTooltipFormat",
                title,
                FormatUsd(data.UsedUsd),
                FormatUsd(data.LimitUsd));

            meter.SetData(data.Percent, title, Loc.Get("WindowIdleShort"), idleTooltip);
            return;
        }

        var resetAt = resetsAt.ToLocalTime().ToString("d MMM, HH:mm", Ru);
        var tooltip = Loc.Format(
            "MeterTooltipFormat",
            title,
            FormatUsd(data.UsedUsd),
            FormatUsd(data.LimitUsd),
            resetAt,
            FormatCompactCountdown(resetsAt));

        meter.SetData(data.Percent, title, FormatCompactCountdown(resetsAt), tooltip);
    }

    private void UpdateTaskbarMeters(GoMeters? meters)
    {
        UpdateTaskbarLogoGlow(meters?.Month?.Percent);

        var fiveHourTip = TaskbarMeterTooltip(meters?.FiveHour, Loc.Get("FiveHours"));
        TaskbarFiveHourGroup.ToolTip = fiveHourTip;
        TaskbarFiveHourLabel.ToolTip = fiveHourTip;
        TaskbarFiveHour.ToolTip = fiveHourTip;

        var weekTip = TaskbarMeterTooltip(meters?.Week, Loc.Get("Week"));
        TaskbarWeekGroup.ToolTip = weekTip;
        TaskbarWeekLabel.ToolTip = weekTip;
        TaskbarWeek.ToolTip = weekTip;

        var monthTip = AppendLine(
            _taskbarPlanTooltip,
            TaskbarMeterTooltip(meters?.Month, Loc.Get("Month")));
        monthTip = AppendLine(monthTip, _forecastSummary);
        TaskbarMonthGroup.ToolTip = monthTip;
        TaskbarMonthLabel.ToolTip = monthTip;
        TaskbarMonth.ToolTip = monthTip;

        if (meters is null)
        {
            TaskbarFiveHour.Text = "-";
            TaskbarWeek.Text = "-";
            TaskbarMonth.Text = "-";
            TaskbarFiveHour.Foreground = (Brush)FindResource("TextBrush");
            TaskbarWeek.Foreground = (Brush)FindResource("TextBrush");
            TaskbarMonth.Foreground = (Brush)FindResource("TextBrush");
            return;
        }

        TaskbarFiveHour.Text = FormatShortPercent(meters.FiveHour?.Percent);
        TaskbarWeek.Text = FormatShortPercent(meters.Week?.Percent);
        TaskbarMonth.Text = FormatShortPercent(meters.Month?.Percent);

        SetTaskbarMeterColor(TaskbarFiveHour, meters.FiveHour?.Percent);
        SetTaskbarMeterColor(TaskbarWeek, meters.Week?.Percent);
        SetTaskbarMeterColor(TaskbarMonth, meters.Month?.Percent);
    }

    private static string? TaskbarMeterTooltip(GoMeter? data, string title)
    {
        if (data is null || data.LimitMicroCents <= 0)
            return null;

        if (data.ResetsAt is not { } resetsAt)
        {
            return Loc.Format(
                "MeterIdleTooltipFormat",
                title,
                FormatUsd(data.UsedUsd),
                FormatUsd(data.LimitUsd));
        }

        var resetAt = resetsAt.ToLocalTime().ToString("d MMM, HH:mm", Ru);
        return Loc.Format(
            "MeterTooltipFormat",
            title,
            FormatUsd(data.UsedUsd),
            FormatUsd(data.LimitUsd),
            resetAt,
            FormatCompactCountdown(resetsAt));
    }

    private static string? AppendLine(string? text, string? line)
    {
        if (string.IsNullOrEmpty(line))
            return text;

        return string.IsNullOrEmpty(text) ? line : text + "\n" + line;
    }

    // The logo glow mirrors the month spend: green while the subscription has
    // room left, shifting to red as the monthly limit runs out.
    private void UpdateTaskbarLogoGlow(double? monthPercent)
    {
        if (TaskbarLogoImage.Effect is not DropShadowEffect glow)
            return;

        if (monthPercent is { } value)
        {
            glow.Color = LimitPalette.ColorFor(value);
            glow.Opacity = 0.95;
            return;
        }

        glow.Color = Color.FromRgb(0x7A, 0x7A, 0x7A);
        glow.Opacity = 0.35;
    }

    private void SetTaskbarMeterColor(TextBlock text, double? percent)
    {
        text.Foreground = percent is { } value
            ? LimitPalette.BrushFor(value)
            : (Brush)FindResource("TextBrush");
    }

    private void ApplyServiceStatus(ServiceStatusResponse status, GoActivityResponse? activity)
    {
        _lastServiceStatus = status;
        _focusModel = activity?.Models?
            .Where(m => !string.IsNullOrWhiteSpace(m.Model))
            .OrderByDescending(m => m.TotalRequests)
            .Select(m => m.Model)
            .FirstOrDefault();

        _lastForecast = LoadForecast.Build(status, DateTimeOffset.Now);
        _modelForecast = _focusModel is null
            ? null
            : LoadForecast.Build(status, DateTimeOffset.Now, modelId: _focusModel);

        var go = status.Components.FirstOrDefault(c =>
            string.Equals(c.Service, "go", StringComparison.OrdinalIgnoreCase));

        var state = go?.Status;
        if (string.IsNullOrWhiteSpace(state))
            state = status.Status;

        var level = state?.Trim().ToLowerInvariant() switch
        {
            "outage" => LoadLevel.Outage,
            "degraded" => LoadLevel.Degraded,
            _ => LoadLevel.Ok,
        };

        var forecast = ForecastText();

        if (level == LoadLevel.Ok)
        {
            var okTooltip = Loc.Get("LoadInNormTooltip");

            if (forecast is not null)
                okTooltip += "\n" + forecast;

            ApplyLoadState(LoadLevel.Ok, okTooltip);
            return;
        }

        var reason = ReasonText(go?.Reason);
        var models = go?.Models?
            .Select(m => FriendlyModel(m.Id))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray() ?? [];

        var lines = new List<string>
        {
            Loc.Get(level == LoadLevel.Outage ? "LoadOutageTitle" : "LoadDegradedTitle"),
        };

        if (reason.Length > 0)
            lines.Add(Loc.Format("LoadReasonFormat", reason));

        if (models.Length > 0)
            lines.Add(Loc.Format("LoadModelsFormat", string.Join(", ", models)));

        if (forecast is not null)
            lines.Add(Loc.Format("LoadForecastFormat", forecast));

        if (status.Stale)
            lines.Add(Loc.Get("LoadStale"));

        lines.Add(Loc.Format("UpdatedFormat", DateTimeOffset.Now.ToString("HH:mm", Ru)));

        ApplyLoadState(level, string.Join("\n", lines));
    }

    private string? ForecastText()
    {
        var forecast = _modelForecast ?? _lastForecast;
        if (forecast is null)
            return null;

        var prefix = _modelForecast is not null && _focusModel is not null
            ? FriendlyModel(_focusModel) + ": "
            : "";

        return forecast.HasPattern
            ? prefix + Loc.Format("ForecastPeakFormat", forecast.PeakRange, forecast.QuietRange)
            : prefix + Loc.Get("ForecastNoPeak");
    }

    private void ApplyLoadState(LoadLevel level, string? tooltip)
    {
        LoadChip.Visibility = Visibility.Visible;
        CompactLoadIcon.Visibility = Visibility.Visible;

        var brush = level switch
        {
            LoadLevel.Outage => (Brush)FindResource("DangerBrush"),
            LoadLevel.Degraded => (Brush)FindResource("WarningBrush"),
            _ => (Brush)FindResource("SuccessBrush"),
        };

        LoadChipIcon.Foreground = brush;
        CompactLoadIcon.Foreground = brush;
        TaskbarLoadIcon.Foreground = brush;
        TaskbarLoadLabel.Foreground = (Brush)FindResource("TextBrush");

        LoadChipText.Text = Loc.Get(level == LoadLevel.Outage ? "Outage" : "Load");
        LoadChipText.Foreground = brush;

        if (brush is SolidColorBrush solid)
        {
            var color = solid.Color;
            LoadChip.Background = new SolidColorBrush(Color.FromArgb(0x2E, color.R, color.G, color.B));
            LoadChip.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, color.R, color.G, color.B));
        }

        LoadChip.ToolTip = tooltip;
        CompactLoadIcon.ToolTip = tooltip;
        TaskbarLoadIcon.ToolTip = tooltip;
        TaskbarLoadLabel.ToolTip = tooltip;
    }

    private static string ReasonText(string? reason)
    {
        return reason?.Trim().ToLowerInvariant() switch
        {
            "upstream" => Loc.Get("ReasonUpstream"),
            "latency" => Loc.Get("ReasonLatency"),
            "errors" => Loc.Get("ReasonErrors"),
            "availability" => Loc.Get("ReasonAvailability"),
            "none" or null or "" => "",
            _ => reason!,
        };
    }

    private static string FormatMeterUsd(GoMeter? meter)
    {
        return meter is null
            ? "-"
            : $"{FormatUsd(meter.UsedUsd)} {Loc.Get("UsdOf")} {FormatUsd(meter.LimitUsd)}";
    }

    private static string FormatShortPercent(double? percent)
    {
        if (percent is null)
            return "-";

        var value = Math.Clamp(percent.Value, 0, 100);
        if (value > 0 && value < 1)
            return "<1%";
        if (value < 10)
            return value.ToString("0.0", Ru) + "%";
        return Math.Round(value).ToString("0", Ru) + "%";
    }

    private void UpdateActivity(GoActivityResponse? activity)
    {
        var today = DateTime.UtcNow.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var day = activity?.Daily?.LastOrDefault(d =>
                      string.Equals(d.Date, today, StringComparison.Ordinal))
                  ?? activity?.Daily?.LastOrDefault();

        if (day is null)
        {
            RequestsValue.Text = "-";
            TokensValue.Text = "-";
            CostValue.Text = "-";
            CompactTodayText.Text = Loc.Get("TodayDash");
        }
        else
        {
            RequestsValue.Text = day.TotalRequests.ToString("N0", Ru);
            TokensValue.Text = FormatTokens(day.TotalTokens);
            CostValue.Text = FormatUsd(day.TotalCostMicroCents / 100_000_000m);
            CompactTodayText.Text = Loc.Format(
                "TodayCompactFormat",
                day.TotalRequests.ToString("N0", Ru),
                FormatUsd(day.TotalCostMicroCents / 100_000_000m));
        }

        var top = activity?.Models?
            .OrderByDescending(m => m.TotalRequests)
            .FirstOrDefault();

        TopModelText.Text = top is null
            ? ""
            : $"{FriendlyModel(top.Model)} В· {top.TotalRequests.ToString("N0", Ru)}";
    }

    private void HandleApiError(GoApiException exception)
    {
        var delay = _policy.OnFailure(
            exception.Kind,
            NormalRefreshInterval,
            DateTimeOffset.Now);

        _refreshTimer.Interval = delay;

        if (_policy.ShouldLog)
            App.Log(exception);
        else
            App.LogNote($"api failure #{_policy.ConsecutiveFailures} ({exception.Kind}), retry in {delay.TotalSeconds:0}s");

        ApplyLinkState(_policy.State);

        if (_policy.BannerVisible)
        {
            switch (exception.Kind)
            {
                case GoApiErrorKind.Unauthorized:
                    SubtitleText.Text = Loc.Get("ErrNoAccess");
                    ShowBanner(
                        Loc.Get("ErrBadKey"),
                        ErrorAction.Settings,
                        Loc.Get("ErrBadKeyTitle"));
                    break;

                case GoApiErrorKind.RateLimited:
                    ShowBanner(
                        Loc.Get("ErrRateLimit"),
                        ErrorAction.Retry,
                        Loc.Get("ErrRateLimitTitle"));
                    break;

                case GoApiErrorKind.Network:
                    ShowNetworkBanner();
                    break;

                default:
                    ShowBanner(
                        Loc.Get("ErrService"),
                        ErrorAction.Retry,
                        Loc.Get("ErrServiceTitle"));
                    break;
            }
        }
        else
        {
            HideBanner();
        }

        if (exception.Kind == GoApiErrorKind.Network)
            UpdateStaleFooter(delay);

        if (_lastSnapshot is null)
        {
            ShowEmptyState(Loc.Get("NoData"));
            SubtitleText.Text = Loc.Get("ErrNoData");
        }
    }

    private void ShowNetworkBanner()
    {
        ShowBanner(
            BuildNetworkStatusTip(LinkState.Down),
            ErrorAction.Retry,
            Loc.Get("ErrNetworkTitle"),
            warning: true);
    }

    private string BuildNetworkStatusTip(LinkState state)
    {
        var last = _policy.LastSuccessAt?.ToLocalTime().ToString("HH:mm", Ru);

        return state switch
        {
            LinkState.Degraded => last is null
                ? Loc.Get("LinkDegradedTip")
                : Loc.Get("LinkDegradedTip") + "\n" + Loc.Format("UpdatedFormat", last),
            LinkState.Down => (last is null
                ? Loc.Get("ErrNetwork")
                : Loc.Format("ErrNetworkStale", last)) + "\n" + Loc.Get("ErrNetworkHint"),
            _ => Loc.Get("LinkOkTip"),
        };
    }

    private void UpdateStaleFooter(TimeSpan delay)
    {
        var retry = FormatInterval((int)Math.Round(delay.TotalSeconds));

        FooterText.Text = _policy.LastSuccessAt is { } last
            ? Loc.Format("StaleFooterFormat", last.ToLocalTime().ToString("HH:mm", Ru), retry)
            : Loc.Format("StaleFooterNoDataFormat", retry);
    }

    private void ShowEmptyState(string? message = null)
    {
        message ??= Loc.Get("NoKey");

        FiveHourMeter.SetEmpty(Loc.Get("FiveHours"), message);
        WeekMeter.SetEmpty(Loc.Get("Week"), message);
        MonthMeter.SetEmpty(Loc.Get("Month"), message);
        CompactFiveHour.SetEmpty(Loc.Get("FiveHourShort"), message);
        CompactWeek.SetEmpty(Loc.Get("WeekShort"), message);
        CompactMonth.SetEmpty(Loc.Get("MonthShort"), message);
        RequestsValue.Text = "-";
        TokensValue.Text = "-";
        CostValue.Text = "-";
        TopModelText.Text = "";
        CompactTodayText.Text = Loc.Get("TodayDash");
        TaskbarFiveHour.Text = "-";
        TaskbarWeek.Text = "-";
        TaskbarMonth.Text = "-";
        UsageForecastText.Text = "";
        UsageForecastText.ToolTip = null;
        _forecastSummary = null;
        _peakSummary = null;
        StopAlertGlow();
    }

    private void ApplyLinkState(LinkState state)
    {
        var brush = (Brush)FindResource(state switch
        {
            LinkState.Degraded => "WarningBrush",
            LinkState.Down => "DangerBrush",
            _ => "SuccessBrush",
        });

        LiveIcon.Foreground = brush;
        CompactLiveIcon.Foreground = brush;
        TaskbarNetIcon.Foreground = brush;
        TaskbarNetLabel.Foreground = (Brush)FindResource("TextBrush");
        var linkTip = BuildNetworkStatusTip(state);

        TaskbarNetGroup.ToolTip = linkTip;
        TaskbarNetIcon.ToolTip = linkTip;
        TaskbarNetLabel.ToolTip = linkTip;
    }

    private void CheckFullscreen()
    {
        if (_settingsOpen)
        {
            _fullscreenActive = false;
            return;
        }

        if (!_settings.HideInFullscreen)
        {
            if (_autoHidden)
            {
                _autoHidden = false;
                ShowFromTray();
            }

            _fullscreenActive = false;
            return;
        }

        var fullscreen = IsFullscreenOnWidgetMonitor();

        if (fullscreen)
        {
            if (_fullscreenActive)
                return;

            _fullscreenActive = true;
            _limitToast?.HideToast();

            if (IsVisible)
            {
                _autoHidden = true;
                Hide();
            }

            // Do not keep the taskbar as the owner while a fullscreen app is
            // active: an owned topmost window can pull the panel over the video.
            if (_taskbarOwner != IntPtr.Zero)
            {
                TaskbarLocator.SetOwner(new WindowInteropHelper(this).Handle, IntPtr.Zero);
                _taskbarOwner = IntPtr.Zero;
            }

            return;
        }

        if (!_fullscreenActive)
            return;

        _fullscreenActive = false;

        if (_autoHidden)
        {
            _autoHidden = false;

            if (_settings.TaskbarMode)
                PositionTaskbar();

            ShowFromTray(activate: false);
        }
    }

    private bool IsFullscreenOnWidgetMonitor()
    {
        if (_settings.TaskbarMode)
        {
            var monitor = TaskbarLocator.GetMonitor(_settings.TaskbarScreen);
            if (monitor is not null)
                return FullscreenDetector.IsFullscreenOnMonitor(monitor.Handle);
        }

        var handle = new WindowInteropHelper(this).Handle;
        return handle != IntPtr.Zero &&
               FullscreenDetector.IsFullscreenOnSameMonitor(handle);
    }

    private void SetRefreshing(bool refreshing)
    {
        RefreshButton.IsEnabled = !refreshing;

        if (refreshing)
        {
            var rotate = new RotateTransform(0);
            RefreshGlyph.RenderTransform = rotate;
            var animation = new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(900))
            {
                RepeatBehavior = RepeatBehavior.Forever,
            };
            rotate.BeginAnimation(RotateTransform.AngleProperty, animation);
        }
        else
        {
            RefreshGlyph.RenderTransform = Transform.Identity;
        }
    }

    private void EvaluateLimitAlerts(GoSnapshot snapshot)
    {
        var meters = snapshot.Status?.Access?.Meters;
        if (meters is null)
            return;

        var entries = new (string Key, string Short, GoMeter? Meter)[]
        {
            ("fiveHour", Loc.Get("FiveHourShort"), meters.FiveHour),
            ("week", Loc.Get("WeekShort"), meters.Week),
            ("month", Loc.Get("MonthShort"), meters.Month),
        };

        var initialize = !_limitStateInitialized;
        var alerts = new List<(string Short, GoMeter Meter, int Level)>();

        foreach (var (key, shortLabel, meter) in entries)
        {
            if (meter is null)
                continue;

            var level = HighestThreshold(meter.Percent);

            if (!_limitState.TryGetValue(key, out var state) || state.ResetsAt != meter.ResetsAt)
            {
                _limitState[key] = new LimitState { ResetsAt = meter.ResetsAt, Level = level };
                if (!initialize && level > 0)
                    alerts.Add((shortLabel, meter, level));
                continue;
            }

            if (level <= state.Level)
                continue;

            state.Level = level;
            if (!initialize && level > 0)
                alerts.Add((shortLabel, meter, level));
        }

        _limitStateInitialized = true;

        if (alerts.Count == 0 || !_settings.NotifyOnLimits)
            return;

        var top = alerts
            .OrderByDescending(a => a.Level)
            .ThenByDescending(a => a.Meter.Percent)
            .First();

        if (top.Meter.ResetsAt is not { } resetAt)
            return;

        var reset = FormatCountdown(resetAt);
        var text = top.Level >= 100
            ? Loc.Format("AlertLimitFormat", top.Short, reset)
            : Loc.Format("AlertPercentFormat", top.Short, FormatAlertPercent(top.Meter.Percent), reset);

        if (_fullscreenActive)
            return;

        ShowLimitToast(text, top.Level);
        PlayLimitSound();
    }

    private LimitToastWindow EnsureLimitToast()
    {
        if (_limitToast is null)
        {
            _limitToast = new LimitToastWindow();
            _limitToast.ToastShown += (_, level) => UpdateAlertGlow(level);
            _limitToast.ToastHidden += (_, _) => StopAlertGlow();
        }

        return _limitToast;
    }

    private void ShowLimitToast(string text, int level, bool force = false)
    {
        if (!force && (!_settings.NotifyOnLimits || _fullscreenActive))
            return;

        var toast = EnsureLimitToast();

        var mainRect = IsVisible && ActualWidth > 1
            ? new Rect(Left, Top, ActualWidth, ActualHeight)
            : Rect.Empty;

        var fallbackWidth = _settings.CompactMode ? CompactWindowWidth : NormalWindowWidth;
        toast.ShowMessage(text, level, mainRect, fallbackWidth);
    }

    public void ShowTestNotification(string? soundId = null, bool playSound = true)
    {
        var text = Loc.Get("TestNotificationText");

        var toast = EnsureLimitToast();
        var fallbackWidth = _settings.CompactMode ? CompactWindowWidth : NormalWindowWidth;
        toast.ShowMessage(text, 90, Rect.Empty, fallbackWidth);

        if (playSound)
            LimitSoundPlayer.Play(soundId ?? _settings.NotifySoundId);
    }

    private void PlayLimitSound()
    {
        if (!_settings.NotifySound)
            return;

        LimitSoundPlayer.Play(_settings.NotifySoundId);
    }

    private void UpdateAlertGlow(int level)
    {
        if (!_settings.AnimateOnLimit || level < 70)
        {
            StopAlertGlow();
            return;
        }

        var brush = (Brush)FindResource(level >= 90 ? "DangerBrush" : "WarningBrush");
        var color = brush is SolidColorBrush solid ? solid.Color : Colors.OrangeRed;

        AlertGlow.BorderBrush = brush;
        AlertGlow.Opacity = 0.9;
        AlertGlow.Effect = new DropShadowEffect
        {
            Color = color,
            BlurRadius = 22,
            ShadowDepth = 0,
            Opacity = 0.4,
        };
    }

    private void StopAlertGlow()
    {
        AlertGlow.BeginAnimation(OpacityProperty, null);
        AlertGlow.Opacity = 0;
        AlertGlow.Effect = null;
    }

    private static int HighestThreshold(double percent)
    {
        if (percent >= 100)
            return 100;
        if (percent >= 90)
            return 90;
        if (percent >= 70)
            return 70;
        return 0;
    }

    private static string FormatAlertPercent(double percent)
    {
        return Math.Clamp(percent, 0, 100).ToString("0.#", Ru) + "%";
    }

    private void ShowBanner(
        string text,
        ErrorAction action,
        string? compactText = null,
        bool warning = false)
    {
        _errorAction = action;
        ErrorText.Text = text;
        ErrorActionButton.Content = action switch
        {
            ErrorAction.Settings => Loc.Get("ActionSettings"),
            ErrorAction.Console => Loc.Get("ActionConsole"),
            _ => Loc.Get("Retry"),
        };

        var background = warning
            ? Color.FromArgb(0x1F, 0xFF, 0x9F, 0x0A)
            : Color.FromArgb(0x1F, 0xFF, 0x6B, 0x6B);
        var border = warning
            ? Color.FromArgb(0x44, 0xFF, 0x9F, 0x0A)
            : Color.FromArgb(0x44, 0xFF, 0x6B, 0x6B);
        var foreground = warning
            ? Color.FromArgb(0xFF, 0xFF, 0xE0, 0xB2)
            : Color.FromArgb(0xFF, 0xFF, 0xC9, 0xC9);

        ErrorBanner.Background = new SolidColorBrush(background);
        ErrorBanner.BorderBrush = new SolidColorBrush(border);
        ErrorText.Foreground = new SolidColorBrush(foreground);

        CompactError.Background = new SolidColorBrush(background);
        CompactError.BorderBrush = new SolidColorBrush(border);
        CompactErrorText.Foreground = new SolidColorBrush(foreground);

        ErrorBanner.Visibility = Visibility.Visible;

        CompactErrorText.Text = compactText ?? text;
        CompactError.ToolTip = text;
        CompactError.Visibility = Visibility.Visible;
    }

    private void HideBanner()
    {
        ErrorBanner.Visibility = Visibility.Collapsed;
        CompactError.Visibility = Visibility.Collapsed;
    }

    private void PromptForSettings()
    {
        if (_settingsPrompted)
            return;

        _settingsPrompted = true;
        Dispatcher.BeginInvoke(
            new Action(OpenSettings),
            DispatcherPriority.ApplicationIdle);
    }

    public void ShowFromTray(bool activate = true)
    {
        _autoHidden = false;
        _hiddenByUser = false;

        if (!IsVisible)
            Show();

        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;

        if (activate)
            Activate();

        Topmost = false;
        Topmost = _settings.TaskbarMode || _settings.AlwaysOnTop;
    }

    public void OpenSettings()
    {
        ShowFromTray();

        var dialog = new SettingsWindow(_store, _settings)
        {
            Owner = this,
        };

        bool? result;
        _settingsOpen = true;

        try
        {
            result = dialog.ShowDialog();
        }
        finally
        {
            _settingsOpen = false;
        }

        if (result != true)
            return;

        _api = new GoApiClient(_store.GetApiKey(_settings) ?? "");
        ApplySettings();
        _store.ClearSnapshot();
        _lastSnapshot = null;
        _limitState.Clear();
        _limitStateInitialized = false;
        HideBanner();
        _policy.Reset();
        _lastFiveHourUsed = null;
        _lastWorkAt = null;
        _lastPeakToastWindow = null;
        _peakSummary = null;
        _forecastSummary = null;
        ApplyLinkState(LinkState.Down);

        _refreshCts?.Cancel();
        _refreshing = false;
        _ = RefreshAsync();
    }

    public void ToggleCompactMode()
    {
        if (_settings.TaskbarMode)
        {
            SetMode(WidgetMode.Compact);
            return;
        }

        _settings.CompactMode = !_settings.CompactMode;
        ApplyMode(initial: false);

        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;

        try
        {
            _store.Save(_settings);
        }
        catch
        {
            // The mode still applies for this session.
        }
    }

    public void SetMode(WidgetMode mode)
    {
        var wasTaskbar = _settings.TaskbarMode;

        if (!wasTaskbar && mode == WidgetMode.Taskbar)
        {
            _lastNormalLeft = Left;
            _lastNormalTop = Top;
        }

        _settings.TaskbarMode = mode == WidgetMode.Taskbar;
        _settings.CompactMode = mode == WidgetMode.Compact;

        ApplyMode(initial: false);

        if (wasTaskbar && !_settings.TaskbarMode)
        {
            _settings.WindowLeft = _lastNormalLeft;
            _settings.WindowTop = _lastNormalTop;
            PositionWindow();
        }

        if (!_settings.TaskbarMode)
        {
            _settings.WindowLeft = Left;
            _settings.WindowTop = Top;
        }

        try
        {
            _store.Save(_settings);
        }
        catch
        {
            // The mode still applies for this session.
        }
    }

    private void ApplyMode(bool initial)
    {
        var taskbar = _settings.TaskbarMode;
        var compact = !taskbar && _settings.CompactMode;

        NormalCard.Visibility = !taskbar && !compact ? Visibility.Visible : Visibility.Collapsed;
        CompactCard.Visibility = compact ? Visibility.Visible : Visibility.Collapsed;
        TaskbarCard.Visibility = taskbar ? Visibility.Visible : Visibility.Collapsed;

        AlertGlow.Margin = taskbar ? new Thickness(0) : new Thickness(16);
        AlertGlow.CornerRadius = taskbar ? new CornerRadius(10) : new CornerRadius(18);
        Topmost = taskbar || _settings.AlwaysOnTop;

        if (taskbar)
        {
            MaxWidth = TaskbarBarWidth;
            SizeToContent = SizeToContent.Width;
            Width = double.NaN;
            Height = TaskbarBarHeight;
            _hiddenByUser = false;
            _taskbarOwner = IntPtr.Zero;
            _taskbarTimer.Start();
            PositionTaskbar();
            return;
        }

        _taskbarTimer.Stop();

        if (_taskbarOwner != IntPtr.Zero)
        {
            TaskbarLocator.SetOwner(new WindowInteropHelper(this).Handle, IntPtr.Zero);
            _taskbarOwner = IntPtr.Zero;
        }

        MaxWidth = double.PositiveInfinity;
        SizeToContent = SizeToContent.Height;
        Height = double.NaN;

        var targetWidth = compact ? CompactWindowWidth : NormalWindowWidth;
        if (Math.Abs(Width - targetWidth) < 0.1)
            return;

        var oldWidth = ActualWidth > 1 ? ActualWidth : Width;
        var oldRight = Left + oldWidth;
        Width = targetWidth;

        if (initial || !IsLoaded)
            return;

        var work = SystemParameters.WorkArea;
        var left = oldRight - targetWidth;
        left = Math.Max(work.Left + 8, Math.Min(left, work.Right - targetWidth - 8));
        Left = left;
    }

    private void PositionTaskbar()
    {
        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        var taskbar = TaskbarLocator.GetTaskbar(_settings.TaskbarScreen);
        if (taskbar is null)
        {
            PositionTaskbarOffTaskbar(handle);
            return;
        }

        var scale = taskbar.Scale > 0 ? taskbar.Scale : 1.0;
        var barHeight = Math.Min(TaskbarBarHeight, taskbar.Height / scale - 8);
        var barWidth = Math.Min(TaskbarBarWidth, taskbar.Width / scale - 24);

        var widgetWidth = (ActualWidth > 1 ? ActualWidth : barWidth) * scale;
        var left = taskbar.Left + 12 * scale;

        // Windows 11 keeps the primary taskbar centered, so the left side is free.
        // Windows 10 and secondary taskbars use the space next to the tray.
        if (!taskbar.Primary || !TaskbarLocator.IsWindows11)
        {
            var trayLeft = TaskbarLocator.GetTrayLeft(taskbar.Handle);
            left = trayLeft is { } tray
                ? Math.Max(taskbar.Left + 12 * scale, tray - widgetWidth - 8 * scale)
                : taskbar.Left + taskbar.Width - widgetWidth - 220 * scale;
        }

        var minLeft = taskbar.Left + 8 * scale;
        var maxLeft = Math.Max(minLeft, taskbar.Left + taskbar.Width - widgetWidth - 8 * scale);
        left = Math.Clamp(left, minLeft, maxLeft);

        var top = taskbar.Top + (taskbar.Height - barHeight * scale) / 2;

        var ownScale = TaskbarLocator.GetScale(handle);
        SetTaskbarBounds(left / ownScale, top / ownScale, barHeight, barWidth);
        TaskbarLocator.MoveWindow(handle, (int)Math.Round(left), (int)Math.Round(top));

        if (taskbar.Native)
        {
            if (_taskbarOwner != taskbar.Handle)
            {
                TaskbarLocator.SetOwner(handle, taskbar.Handle);
                _taskbarOwner = taskbar.Handle;
                TaskbarLocator.KeepOnTop(handle);
            }
        }
        else if (_taskbarOwner != IntPtr.Zero)
        {
            // Third-party taskbars (DisplayFusion) may restart and take their
            // owned windows with them, so stay independent but topmost.
            TaskbarLocator.SetOwner(handle, IntPtr.Zero);
            _taskbarOwner = IntPtr.Zero;
            TaskbarLocator.KeepOnTop(handle);
        }
    }

    private void PositionTaskbarOffTaskbar(IntPtr handle)
    {
        var monitor = TaskbarLocator.GetMonitor(_settings.TaskbarScreen);
        var ownScale = TaskbarLocator.GetScale(handle);

        if (monitor is null)
        {
            var work = SystemParameters.WorkArea;
            SetTaskbarBounds(
                work.Right - TaskbarBarWidth - 12,
                work.Bottom - TaskbarBarHeight - 12,
                TaskbarBarHeight,
                TaskbarBarWidth);
        }
        else
        {
            var scale = monitor.Scale > 0 ? monitor.Scale : ownScale;
            var widgetWidth = (ActualWidth > 1 ? ActualWidth : TaskbarBarWidth) * scale;
            var left = monitor.Left + monitor.Width - widgetWidth - 12 * scale;
            var top = monitor.Top + monitor.Height - (TaskbarBarHeight + 12) * scale;

            SetTaskbarBounds(left / ownScale, top / ownScale, TaskbarBarHeight, TaskbarBarWidth);
            TaskbarLocator.MoveWindow(handle, (int)Math.Round(left), (int)Math.Round(top));
        }

        if (_taskbarOwner != IntPtr.Zero)
        {
            TaskbarLocator.SetOwner(handle, IntPtr.Zero);
            _taskbarOwner = IntPtr.Zero;
        }

        TaskbarLocator.KeepOnTop(handle);
    }

    private void OnForegroundChanged()
    {
        if (!_settings.TaskbarMode)
            return;

        Dispatcher.BeginInvoke(new Action(RaiseTaskbarBar), DispatcherPriority.Send);
    }

    private void RaiseTaskbarBar()
    {
        if (!_settings.TaskbarMode || _fullscreenActive)
            return;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (_settings.HideInFullscreen && IsFullscreenOnWidgetMonitor())
            return;

        var taskbar = TaskbarLocator.GetTaskbar(_settings.TaskbarScreen);
        if (taskbar is null)
            return;

        if (taskbar.Native)
        {
            if (_taskbarOwner != taskbar.Handle)
            {
                TaskbarLocator.SetOwner(handle, taskbar.Handle);
                _taskbarOwner = taskbar.Handle;
            }
        }
        else if (_taskbarOwner != IntPtr.Zero)
        {
            TaskbarLocator.SetOwner(handle, IntPtr.Zero);
            _taskbarOwner = IntPtr.Zero;
        }

        TaskbarLocator.KeepOnTop(handle);
    }

    private void EnsureTaskbarBarVisible()
    {
        if (!_settings.TaskbarMode || _fullscreenActive || _hiddenByUser)
            return;

        var handle = new WindowInteropHelper(this).Handle;
        if (handle == IntPtr.Zero)
            return;

        if (_settings.HideInFullscreen && IsFullscreenOnWidgetMonitor())
            return;

        if (!IsVisible)
        {
            Show();
            PositionTaskbar();
            TaskbarLocator.KeepOnTop(handle);
            return;
        }

        if (ActualWidth < 1 || ActualHeight < 1)
            return;

        var center = new Point(Left + ActualWidth / 2, Top + ActualHeight / 2);
        if (PresentationSource.FromVisual(this)?.CompositionTarget is { } target)
            center = target.TransformToDevice.Transform(center);

        var hit = TaskbarLocator.WindowFromPoint(new TaskbarLocator.POINT
        {
            X = (int)Math.Round(center.X),
            Y = (int)Math.Round(center.Y),
        });

        if (hit == IntPtr.Zero)
            return;

        if (TaskbarLocator.GetAncestor(hit, TaskbarLocator.GaRoot) != handle)
            TaskbarLocator.KeepOnTop(handle);
    }

    private void SetTaskbarBounds(double left, double top, double height, double maxWidth)
    {
        if (Math.Abs(Left - left) > 0.1)
            Left = left;

        if (Math.Abs(Top - top) > 0.1)
            Top = top;

        if (Math.Abs(Height - height) > 0.1)
            Height = height;

        if (Math.Abs(MaxWidth - maxWidth) > 0.1)
            MaxWidth = maxWidth;
    }

    private void ModeNormal_Click(object sender, RoutedEventArgs e)
    {
        SetMode(WidgetMode.Normal);
    }

    private void ModeCompact_Click(object sender, RoutedEventArgs e)
    {
        SetMode(WidgetMode.Compact);
    }

    private void ModeTaskbar_Click(object sender, RoutedEventArgs e)
    {
        SetMode(WidgetMode.Taskbar);
    }

    private void TaskbarCard_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
            return;

        if (e.ClickCount != 2)
            return;

        SetMode(WidgetMode.Normal);
        e.Handled = true;
    }

    private void CompactToggle_Click(object sender, RoutedEventArgs e)
    {
        ToggleCompactMode();
    }

    private void CompactError_Click(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton == MouseButton.Left)
            ErrorAction_Click(sender, e);
    }

    public void RequestExit()
    {
        _exiting = true;
        SaveWindowPosition();
        _refreshCts?.Cancel();
        _refreshTimer.Stop();
        _savePositionTimer.Stop();
        _fullscreenTimer.Stop();
        _taskbarTimer.Stop();
        _foregroundWatcher.Dispose();
        _limitToast?.Close();
        Close();
        Application.Current.Shutdown();
    }

    private void PositionWindow()
    {
        if (_settings.TaskbarMode)
            return;

        var work = SystemParameters.WorkArea;
        var width = Width > 0 ? Width : 412;

        var left = work.Right - width - 16;
        var top = work.Top + 24;

        if (_settings.WindowLeft is { } savedLeft && _settings.WindowTop is { } savedTop)
        {
            var virtualLeft = SystemParameters.VirtualScreenLeft;
            var virtualTop = SystemParameters.VirtualScreenTop;
            var virtualRight = virtualLeft + SystemParameters.VirtualScreenWidth;
            var virtualBottom = virtualTop + SystemParameters.VirtualScreenHeight;

            var visible =
                savedLeft >= virtualLeft - width + 100 &&
                savedLeft <= virtualRight - 100 &&
                savedTop >= virtualTop - 40 &&
                savedTop <= virtualBottom - 100;

            if (visible)
            {
                left = savedLeft;
                top = savedTop;
            }
        }

        Left = left;
        Top = top;
    }

    private void SaveWindowPosition()
    {
        if (_settings.TaskbarMode || !IsVisible || double.IsNaN(Left) || double.IsNaN(Top))
            return;

        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;

        try
        {
            _store.Save(_settings);
        }
        catch
        {
            // Position is not critical.
        }
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (_exiting)
        {
            SaveWindowPosition();
            return;
        }

        _autoHidden = false;
        _hiddenByUser = true;
        e.Cancel = true;
        SaveWindowPosition();
        Hide();
    }

    private void ContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu)
            return;

        BuildScreenMenu(menu);

        if (PresentationSource.FromVisual(menu) is HwndSource source)
        {
            TaskbarLocator.ClampToWorkArea(source.Handle);
            TaskbarLocator.KeepOnTop(source.Handle);
        }
    }

    private void BuildScreenMenu(ContextMenu menu)
    {
        foreach (var item in _screenItems)
            menu.Items.Remove(item);
        _screenItems.Clear();

        var monitors = TaskbarLocator.GetMonitors();
        ScreenSeparator.Visibility = monitors.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        if (monitors.Count <= 1)
            return;

        var selected = Math.Clamp(_settings.TaskbarScreen, 0, monitors.Count - 1);
        var insertAt = menu.Items.IndexOf(ScreenSeparator);

        for (var i = 0; i < monitors.Count; i++)
        {
            var screen = i;
            var label = monitors[i].Primary
                ? Loc.Format("MenuScreenPrimaryFormat", i + 1)
                : Loc.Format("MenuScreenFormat", i + 1);

            var item = new MenuItem
            {
                Header = (i == selected ? "✓ " : "    ") + label,
            };

            item.Click += (_, _) => SelectTaskbarScreen(screen);
            menu.Items.Insert(insertAt + i, item);
            _screenItems.Add(item);
        }
    }

    private void SelectTaskbarScreen(int index)
    {
        _settings.TaskbarScreen = Math.Max(0, index);

        if (!_settings.TaskbarMode)
            SetMode(WidgetMode.Taskbar);
        else
            PositionTaskbar();

        try
        {
            _store.Save(_settings);
        }
        catch
        {
            // The screen still applies for this session.
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left)
            return;

        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) is not null)
            return;

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // The mouse button was released before the drag started.
        }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e)
    {
        await RefreshAsync();
    }

    private void Settings_Click(object sender, RoutedEventArgs e)
    {
        OpenSettings();
    }

    private void Hide_Click(object sender, RoutedEventArgs e)
    {
        _autoHidden = false;
        _hiddenByUser = true;
        SaveWindowPosition();
        Hide();
    }

    private void Exit_Click(object sender, RoutedEventArgs e)
    {
        RequestExit();
    }

    private void ErrorAction_Click(object sender, RoutedEventArgs e)
    {
        switch (_errorAction)
        {
            case ErrorAction.Settings:
                OpenSettings();
                break;
            case ErrorAction.Console:
                OpenConsole();
                break;
            default:
                _policy.Reset();
                _ = RefreshAsync();
                break;
        }
    }

    private void ConsoleLink_Click(object sender, RoutedEventArgs e)
    {
        OpenConsole();
    }

    private void StatusChip_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenLoadWindow();
    }

    private void LoadGroup_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        OpenLoadWindow();
    }

    private void OpenLoadWindow()
    {
        if (_lastServiceStatus is null || _lastForecast is null)
        {
            OpenStatusPage();
            return;
        }

        if (_loadWindow is { IsVisible: true })
        {
            _loadWindow.Activate();
            return;
        }

        var modelName = string.IsNullOrWhiteSpace(_focusModel)
            ? null
            : FriendlyModel(_focusModel);

        _loadWindow = new LoadWindow(_lastServiceStatus, _lastForecast, _modelForecast, modelName)
        {
            Owner = this,
        };

        _loadWindow.Closed += (_, _) => _loadWindow = null;
        _loadWindow.Show();
    }

    private static void OpenStatusPage()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://status.opencode.ai")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // No browser available; ignore.
        }
    }

    private static void OpenConsole()
    {
        try
        {
            Process.Start(new ProcessStartInfo("https://opencode.ai/console")
            {
                UseShellExecute = true,
            });
        }
        catch
        {
            // No browser available; ignore.
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            SaveWindowPosition();
            Hide();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.R && Keyboard.Modifiers == ModifierKeys.Control)
        {
            _ = RefreshAsync();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.M && Keyboard.Modifiers == ModifierKeys.Control)
        {
            ToggleCompactMode();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.T && Keyboard.Modifiers == ModifierKeys.Control)
        {
            SetMode(_settings.TaskbarMode ? WidgetMode.Normal : WidgetMode.Taskbar);
            e.Handled = true;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? current) where T : DependencyObject
    {
        while (current is not null)
        {
            if (current is T match)
                return match;

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }

    private static string PlanName(string? product)
    {
        return product switch
        {
            "go" => "Go",
            "go-plus" => "Go Plus",
            "go-teams" => "Go Teams",
            null or "" => "Go",
            _ => product,
        };
    }

    private static string FormatCountdown(DateTimeOffset resetsAt)
    {
        var left = resetsAt - DateTimeOffset.Now;
        if (left <= TimeSpan.Zero)
            return Loc.Get("CountdownReset");

        if (left.TotalDays >= 1)
        {
            var days = (int)left.TotalDays;
            return left.Hours > 0
                ? Loc.Format("CountdownDaysHours", days, left.Hours)
                : Loc.Format("CountdownDays", days);
        }

        if (left.TotalHours >= 1)
            return Loc.Format("CountdownHoursMinutes", (int)left.TotalHours, left.Minutes);

        return Loc.Format("CountdownMinutes", Math.Max(1, left.Minutes));
    }

    private static string FormatUpdated(DateTimeOffset fetchedAt)
    {
        var local = fetchedAt.ToLocalTime();
        return local.Date == DateTime.Today
            ? local.ToString("HH:mm", Ru)
            : local.ToString("d MMM, HH:mm", Ru);
    }

    private static string FormatCompactCountdown(DateTimeOffset resetsAt)
    {
        var left = resetsAt - DateTimeOffset.Now;
        if (left <= TimeSpan.Zero)
            return Loc.Get("CountdownReset");

        if (left.TotalDays >= 10)
            return Loc.Format("CompactDays", (int)left.TotalDays);

        if (left.TotalDays >= 1)
        {
            var days = (int)left.TotalDays;
            return left.Hours > 0
                ? Loc.Format("CompactDaysHours", days, left.Hours)
                : Loc.Format("CompactDays", days);
        }

        if (left.TotalHours >= 1)
            return Loc.Format("CompactHoursMinutes", (int)left.TotalHours, left.Minutes);

        return Loc.Format("CompactMinutes", Math.Max(1, left.Minutes));
    }

    private static string FormatUsd(decimal value)
    {
        if (value >= 0.01m)
            return "$" + value.ToString("0.00", Ru);
        if (value > 0)
            return "$" + value.ToString("0.000", Ru);
        return "$" + 0m.ToString("0.00", Ru);
    }

    private static string FormatTokens(long tokens)
    {
        if (tokens >= 1_000_000)
            return Loc.Format("TokensMillion", (tokens / 1_000_000d).ToString("0.0", Ru));
        if (tokens >= 1_000)
            return Loc.Format("TokensThousand", (tokens / 1_000d).ToString("0.0", Ru));
        return tokens.ToString("N0", Ru);
    }

    private static string FormatInterval(int seconds)
    {
        if (seconds < 60)
            return Loc.Format("SecondsFormat", seconds);
        if (seconds < 3600)
            return Loc.Format("MinutesFormat", seconds / 60);
        return Loc.Format("HoursFormat", seconds / 3600);
    }

    internal static string FriendlyModel(string model)
    {
        if (string.IsNullOrWhiteSpace(model))
            return "";

        if (ModelNames.TryGetValue(model, out var known))
            return known;

        var text = model.Replace('-', ' ').Replace('_', ' ').Trim();
        return CultureInfo.InvariantCulture.TextInfo.ToTitleCase(text);
    }
}

