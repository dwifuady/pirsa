using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Microsoft.UI.Xaml.Navigation;
using Pirsa.Helpers;
using Pirsa.Models;
using Pirsa.Playback;
using Pirsa.Services;
using Pirsa.Services.Sync;
using Pirsa.ViewModels;
using Windows.Foundation;
using Windows.System;
using Windows.Storage;
using Windows.UI.ViewManagement;

namespace Pirsa.Views;

/// <summary>
/// Native-feeling video player with WinUI chrome. Playback goes through
/// <see cref="IPlaybackEngine"/>; libVLC is the current backend and handles the
/// container/codec variety these addons throw at it (MKV, HEVC, HDR, HLS,
/// DASH).
/// </summary>
public sealed partial class PlayerPage : Page
{
    private static readonly HttpClient SubtitleHttp = CreateSubtitleHttpClient();

    /// <summary>Volume points changed per mouse-wheel detent.</summary>
    private const double WheelVolumeStep = 5;

    /// <summary>One tap of the timing control, fine enough to land on most offsets.</summary>
    private const long SubtitleDelayStepMs = 100;

    /// <summary>Beyond a minute the subtitle file belongs to a different release.</summary>
    private const long SubtitleDelayMaxMs = 60_000;

    /// <summary>Room kept between lifted subtitles and the control bar.</summary>
    private const double SubtitleLiftGapDip = 12;

    /// <summary>
    /// How long the transport waits for libvlc to confirm a play/pause press
    /// before it stops showing the requested state on faith.
    /// </summary>
    private static readonly TimeSpan PlayPauseConfirmTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// How long the playhead may stand still before the buffering overlay shows.
    /// Engines only emit time updates a few times a second, and a healthy seek
    /// pauses decoding for a fraction of that, so this clears normal seeks.
    /// </summary>
    private static readonly TimeSpan StallThreshold = TimeSpan.FromMilliseconds(1200);

    /// <summary>
    /// The last seconds of a title are not watched through a spinner. The engine
    /// stops advancing the clock while the final buffered frames drain, so the playhead
    /// looks frozen at ~99% even though the picture is fine.
    /// </summary>
    private const long EndOfTitleGraceMs = 4000;

    private readonly PlayerViewModel _viewModel = new(
        App.Addons,
        App.StreamDiscovery,
        App.WatchProgress);
    private readonly DispatcherTimer _chromeTimer;
    private readonly DispatcherTimer _stallTimer;
    private readonly DispatcherTimer _infoTimer;
    private readonly Stopwatch _seekWatch = new();
    private readonly Stopwatch _playPauseWatch = new();

    /// <summary>
    /// Runs from the moment a source is chosen to the moment frames arrive, so
    /// the log shows what a start actually costs end to end — including the
    /// localhost cache probe when one runs.
    /// </summary>
    private readonly Stopwatch _startWatch = new();
    private bool _bufferingLogged;
    private bool _stallOverlayVisible;
    private long _advancePositionMs = -1;
    private DateTime _advanceUtc = DateTime.UtcNow;
    private string _bufferText = "Buffering…";

    private readonly IPlaybackEngine _engine;
    private CancellationTokenSource? _sourceCts;
    private CancellationTokenSource? _subtitleCts;
    private PlaybackSource? _pendingSource;
    private PlaybackSource? _currentSource;
    private SubtitleVersionChoice? _selectedSubtitle;
    private SubtitleLanguageChoice? _versionsLanguage;
    private string? _selectedSubtitlePath;
    private string? _subtitleDirectory;
    private long _selectedEmbeddedTrackId = -1;
    private string? _selectedEmbeddedName;
    private string? _selectedEmbeddedCode;
    private long _subtitleDelayMs;
    private DispatcherTimer? _subtitleHudTimer;

    private bool _disposed;
    private Task? _leaveTask;
    private Task? _videoStopped;
    private bool _navigatingBack;

    /// <summary>libvlc's own answer, which trails every state command.</summary>
    private bool _playing;

    /// <summary>
    /// The play state the user last asked for, shown until libvlc reports one
    /// or the confirmation timeout gives up. Null means "follow libvlc".
    /// </summary>
    private bool? _playingIntent;

    private DispatcherTimer? _playingIntentTimer;

    /// <summary>
    /// Set while the session is muted on the app's behalf to cut the audio that
    /// libvlc has already handed the device when the user pauses. Never set
    /// when the user muted the player themselves.
    /// </summary>
    private bool _pauseMuted;

    /// <summary>True when that mute had to go through libvlc instead of the session.</summary>
    private bool _pauseMuteViaVlc;
    private bool _ended;
    private bool _stopReported;
    private bool _switching;
    private bool _errorVisible;
    private bool _sourcesFlyoutOpen;
    private bool _sourcesFlyoutPending;
    private bool _syncingSourceTabs;
    private bool _subtitlesFlyoutOpen;
    private bool _episodesFlyoutOpen;
    private bool _channelsFlyoutOpen;
    private readonly HashSet<string> _liveTriedUrls = new(StringComparer.OrdinalIgnoreCase);
    private DispatcherTimer? _liveSourceWatchdog;
    private DispatcherTimer? _channelHudTimer;
    private int _liveChannelSwitchVersion;
    private bool _liveEverPlayed;
    private static readonly TimeSpan LiveSourceTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ChannelHudLifetime = TimeSpan.FromSeconds(2.2);
    private bool _subtitleApplied;
    private bool _suppressSubtitleSelection;
    private bool _draggingSeek;
    private bool _suppressSeek;
    private bool _suppressVolume;
    private IReadOnlyList<PlaybackTrack> _audioTracks = [];
    private long _selectedAudioTrackId = -1;
    private bool _audioListDirty = true;
    private bool _audioPreferenceApplied;
    private bool _chromeHidden = true;
    private bool _infoPinned;
    private bool _infoSuppressed;
    private bool _clearedStalePauseMute;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _pauseMuteClearTimer;
    private int _appliedSubtitleLift = -1;
    private bool _keyboardActive;
    private bool _isFullScreen;
    private long _resumeMs;
    private long _resumeFromHistoryMs;
    private long _positionMs;
    private long _lengthMs;
    private DateTime _lastProgressSaveUtc;
    private DispatcherTimer? _resumeHintTimer;
    private DispatcherTimer? _autoAdvanceTimer;
    private int _autoAdvanceSecondsLeft;
    private DispatcherTimer? _cachedWatchdog;
    private PlaybackSource? _cachedAttempt;
    private StreamCacheSession? _streamCache;
    private readonly CancellationTokenSource _streamCacheCts = new();
    private int _playAttempt;
    private Task<bool>? _sourceDiscovery;
    private bool _forceAutoplay;
    private CancellationTokenSource? _nextEpisodeCts;
    private MetaItem? _seriesMeta;
    private MetaVideo? _nextEpisode;
    private bool _upNextDismissed;
    private bool _advancing;
    private int _lastVolume = 80;

    // ------------------------------------------------------- skip segments
    private CancellationTokenSource? _skipCts;
    private IReadOnlyList<SkipSegment> _apiSkipSegments = [];
    private IReadOnlyList<SkipSegment> _chapterSkipSegments = [];
    private IReadOnlyList<SkipSegment> _skipSegments = [];
    private readonly HashSet<SkipSegment> _autoSkippedSegments = [];
    private SkipSegment? _activeSkipSegment;
    private bool _skipSegmentDismissed;
    private bool _skipAutoHidden;
    private bool _chaptersRead;
    private int _chapterProbeAttempts;
    private DateTime _lastChapterProbeUtc;
    private DispatcherTimer? _skipHideTimer;
    private DispatcherTimer? _skipHudTimer;

    private static readonly TimeSpan SkipButtonLifetime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan SkipHudLifetime = TimeSpan.FromSeconds(1.4);

    private readonly UISettings _uiSettings = new();
    private readonly AccessibilitySettings _accessibility = new();
    private Storyboard? _loadingBreath;
    private Storyboard? _infoIn;

    public PlayerViewModel ViewModel => _viewModel;

    public PlayerPage()
    {
        InitializeComponent();

        // Settings are loaded at launch; if this page opens before that read
        // finishes, the default backend starts and the choice applies next time.
        _engine = PlaybackEngines.Create(App.Settings.PlaybackEngine);
        VideoHost.Children.Add(_engine.Surface);
        HookEngineEvents();

        ConfigureLoadingBreath();
        ConfigureInfoAnimation();

        _chromeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _chromeTimer.Tick += (_, _) =>
        {
            _chromeTimer.Stop();
            HideChrome();
        };

        _resumeHintTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _resumeHintTimer.Tick += (_, _) => HideResumeHint();

        _autoAdvanceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _autoAdvanceTimer.Tick += (_, _) => TickAutoAdvanceCountdown();

        // A pause should last before the details cover the picture: a quick
        // pause to read a subtitle or check the time shouldn't make them flash.
        _infoTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(550) };
        _infoTimer.Tick += (_, _) =>
        {
            _infoTimer.Stop();
            if (!_playing && !_switching && !_errorVisible)
            {
                ShowInfoCard();
            }
        };

        _subtitleHudTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.4) };
        _subtitleHudTimer.Tick += (_, _) =>
        {
            _subtitleHudTimer?.Stop();
            SubtitleHudPanel.Visibility = Visibility.Collapsed;
        };

        // The skip button belongs to a moment, not to the chrome. It stays up
        // for ten seconds, then disappears until the controls are shown again.
        _skipHideTimer = new DispatcherTimer { Interval = SkipButtonLifetime };
        _skipHideTimer.Tick += (_, _) =>
        {
            _skipHideTimer?.Stop();
            _skipAutoHidden = true;
            RefreshSkipVisibility();
        };

        _skipHudTimer = new DispatcherTimer { Interval = SkipHudLifetime };
        _skipHudTimer.Tick += (_, _) =>
        {
            _skipHudTimer?.Stop();
            SkipHudPanel.Visibility = Visibility.Collapsed;
        };

        // A press libvlc never answers would otherwise leave the button showing
        // the wrong glyph forever. Drop the request back to libvlc's state, and
        // leave the fact that it went unanswered in the log.
        _playingIntentTimer = new DispatcherTimer { Interval = PlayPauseConfirmTimeout };
        _playingIntentTimer.Tick += (_, _) =>
        {
            _playingIntentTimer?.Stop();
            if (_playingIntent is not bool intent)
            {
                return;
            }

            PlayerLog.Write(
                $"no {(intent ? "playing" : "paused")} event " +
                $"{PlayPauseConfirmTimeout.TotalSeconds:0}s after the request, back to VLC state");

            // A pause that never landed must not leave the session muted, and a
            // play that never landed must not keep the mute lift waiting.
            RestorePausedOutput();
            _playingIntent = null;
            _playPauseWatch.Reset();
            UpdatePlayPauseUi();
        };

        // A remembered source that never reaches "playing" is treated as dead.
        _cachedWatchdog = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _cachedWatchdog.Tick += (_, _) =>
        {
            _cachedWatchdog?.Stop();
            if (!_playing)
            {
                _ = HandleCachedSourceFailureAsync();
            }
        };

        // Live TV addon sources that stall before producing frames move on to
        // the next available source automatically.
        _liveSourceWatchdog = new DispatcherTimer { Interval = LiveSourceTimeout };
        _liveSourceWatchdog.Tick += (_, _) =>
        {
            _liveSourceWatchdog?.Stop();
            if (!_playing && IsLiveAddon(ViewModel.Request))
            {
                PlayerLog.Write($"live source timed out after {LiveSourceTimeout.TotalSeconds:0}s, trying next");
                _ = TryNextLiveSourceAsync();
            }
        };

        _channelHudTimer = new DispatcherTimer { Interval = ChannelHudLifetime };
        _channelHudTimer.Tick += (_, _) =>
        {
            _channelHudTimer?.Stop();
            ChannelHudPanel.Visibility = Visibility.Collapsed;
        };

        // The engine's buffering percentage is useless as a UI signal: libVLC
        // reports "Playing" with a frozen picture while it climbs from 0 to 100
        // over several seconds, and keeps reporting low percentages after a
        // seek that cost nothing. So the overlay follows the playhead instead:
        // no movement means the user is actually watching a frozen frame.
        _stallTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _stallTimer.Tick += (_, _) => CheckStall();

        SeekSlider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(SeekSlider_PointerPressed), true);
        SeekSlider.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler(SeekSlider_PointerReleased), true);
        SeekSlider.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler(SeekSlider_PointerCaptureLost), true);
        Root.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(Root_PointerMoved), true);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(Root_PointerPressed), true);
        Root.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler(Root_PointerWheelChanged), true);
        Root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler(Root_KeyDown), true);
        Root.AddHandler(UIElement.PreviewKeyDownEvent, new KeyEventHandler(Root_PreviewKeyDown), true);
        Root.SizeChanged += Root_SizeChanged;

        Loaded += (_, _) =>
        {
            _engine.FocusSurface();
            SyncLoadingBreath();

            // Discovery is fast when the details page prefetched it, which can
            // beat the page's own load; the picker waits for its anchor.
            if (_sourcesFlyoutPending)
            {
                _sourcesFlyoutPending = false;
                OpenSources();
            }
        };

        _viewModel.PropertyChanged += ViewModel_PropertyChanged;

        VolumeSlider.Value = 80;
    }

    /// <summary>
    /// Breathes the title artwork on the startup overlay. The storyboard targets
    /// are bound here rather than by TargetName because a storyboard that lives
    /// in Page.Resources cannot see the page's namescope.
    /// </summary>
    private void ConfigureLoadingBreath()
    {
        _loadingBreath = Resources["LoadingBreathStoryboard"] as Storyboard;
        if (_loadingBreath is null)
        {
            return;
        }

        foreach (var animation in _loadingBreath.Children)
        {
            Storyboard.SetTarget(animation, LoadingBrand);
        }

        LoadingOverlay.RegisterPropertyChangedCallback(
            VisibilityProperty,
            (_, _) => SyncLoadingBreath());
    }

    /// <summary>
    /// Runs the pulse only while the overlay is actually on screen, and leaves
    /// it off under reduce motion or a High Contrast theme where fading the
    /// title would hurt legibility.
    /// </summary>
    private void SyncLoadingBreath()
    {
        if (_loadingBreath is null)
        {
            return;
        }

        var shouldRun = LoadingOverlay.IsLoaded &&
                        LoadingOverlay.Visibility == Visibility.Visible &&
                        _uiSettings.AnimationsEnabled &&
                        !_accessibility.HighContrast;

        if (shouldRun)
        {
            if (_loadingBreath.GetCurrentState() != ClockState.Active)
            {
                _loadingBreath.Begin();
            }

            return;
        }

        _loadingBreath.Stop();
        LoadingBrand.Opacity = 1;
    }

    /// <summary>
    /// Fade-and-rise for the pause details. Built here rather than in
    /// Page.Resources because the storyboard targets the panel's own
    /// CompositeTransform, which a resource dictionary cannot resolve.
    /// </summary>
    private void ConfigureInfoAnimation()
    {
        if (InfoPanel.RenderTransform is not CompositeTransform transform)
        {
            return;
        }

        var storyboard = new Storyboard();

        var fade = new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = new Duration(TimeSpan.FromMilliseconds(200)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(fade, InfoPanel);
        Storyboard.SetTargetProperty(fade, "Opacity");
        storyboard.Children.Add(fade);

        var rise = new DoubleAnimation
        {
            From = 12,
            To = 0,
            Duration = new Duration(TimeSpan.FromMilliseconds(260)),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        Storyboard.SetTarget(rise, transform);
        Storyboard.SetTargetProperty(rise, "TranslateY");
        storyboard.Children.Add(rise);

        _infoIn = storyboard;
    }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);

        if (e.Parameter is not PlaybackRequest request)
        {
            _ = DispatcherQueue.TryEnqueue(() =>
            {
                HideLoadingOverlay();
                ShowPlaybackError("This title is missing playback information.", canSwitch: false);
            });
            return;
        }

        ViewModel.Request = request;
        PlayerLog.Write(
            $"open {request.Type} id={request.VideoId} S{request.Season:00}E{request.Episode:00} " +
            $"title={request.Title}");

        // Sweep leftovers from an interrupted session for either backend: mpv no
        // longer goes through the proxy that used to do this on creation.
        StreamCacheSession.PruneStaleFiles();

        _selectedSubtitle = null;
        _resumeFromHistoryMs = 0;
        _positionMs = 0;
        _lengthMs = 0;
        _ended = false;
        _subtitleDelayMs = 0;
        ResetSkipState();
        _selectedEmbeddedTrackId = -1;
        _selectedEmbeddedName = null;
        _selectedEmbeddedCode = null;
        ViewModel.SetEmbeddedSubtitles([]);
        UpdateSubtitleTimingUi();
        ResumePanel.Visibility = Visibility.Collapsed;
        HideUpNext();
        StopAutoAdvanceCountdown();
        ResetInfoCard();
        _upNextDismissed = false;
        _liveTriedUrls.Clear();
        _liveEverPlayed = false;
        _liveSourceWatchdog?.Stop();
        _channelHudTimer?.Stop();
        ChannelHudPanel.Visibility = Visibility.Collapsed;
        ViewModel.NextEpisode = null;
        ViewModel.ClearSeries();

        if (request.LiveChannels is { Count: > 0 })
        {
            ViewModel.SetLiveChannels(
                request.LiveChannels,
                request.LiveChannelIndex,
                request.LiveListTitle);
        }
        else
        {
            ViewModel.ClearLiveChannels();
        }

        _ = LoadSourcesAsync(request);
        _ = LoadSubtitlesAsync(request);
        _ = LoadNextEpisodeAsync(request);
        _ = LoadSkipSegmentsAsync(request);
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        base.OnNavigatedFrom(e);
        _viewModel.PropertyChanged -= ViewModel_PropertyChanged;
        DisposePlayback();
        if (App.Window is MainWindow shell)
        {
            shell.SetPlayerFullscreen(false);
        }
    }

    // -------------------------------------------------------------- engine events

    /// <summary>
    /// Keeps the display and the machine awake while a picture is playing and
    /// releases them otherwise. Without this, Windows' own display timeout
    /// turns the screen off mid-episode; on battery that timeout is minutes.
    /// </summary>
    private void SyncWakeLock() => ScreenWakeLock.SetHeld(_playing && !_disposed);

    private void HookEngineEvents()
    {
        _engine.Ready += Engine_Ready;
        _engine.Playing += (_, _) => Dispatch(HandlePlaying);
        _engine.Paused += (_, _) => Dispatch(HandlePaused);
        _engine.Stopped += (_, _) => Dispatch(HandleStopped);
        _engine.EndReached += (_, _) => Dispatch(HandleEndReached);
        _engine.Failed += (_, e) => Dispatch(() => HandleEngineFailed(e));
        _engine.PositionChanged += (_, e) =>
            Dispatch(() => HandleTimeChanged(e.PositionMs));
        _engine.DurationChanged += (_, e) =>
            Dispatch(() => HandleLengthChanged(e.DurationMs));
        _engine.BufferingChanged += (_, e) =>
            Dispatch(() => HandleBuffering(e.CachePercent));
        _engine.TracksChanged += (_, e) => HandleEsChanged(e.Kind);

        // A warm engine can finish before the page subscribes; don't miss that.
        if (_engine.IsReady)
        {
            Engine_Ready(_engine, EventArgs.Empty);
        }
    }

    private void Engine_Ready(object? sender, EventArgs e)
    {
        _engine.FocusSurface();
        TryStartPlayback();
    }

    private void HandleEngineFailed(PlaybackErrorEventArgs e)
    {
        AbortLyricSync();
        PlayerLog.Write($"engine error, state {_engine.State}, url {_currentSource?.Url}");

        // A remembered source that fails before playing is replaced silently;
        // a backend that cannot start at all has nothing to fall back to.
        if (!e.IsFatal && _cachedAttempt is not null)
        {
            _ = HandleCachedSourceFailureAsync();
            return;
        }

        // Live TV addon channels automatically try the next source instead of
        // stopping on the first dead stream.
        if (!e.IsFatal && IsLiveAddon(ViewModel.Request))
        {
            _ = TryNextLiveSourceAsync();
            return;
        }

        ShowPlaybackError(e.Message, e.IsFatal ? false : ViewModel.HasSources);
    }

    private async Task LoadSubtitlesAsync(PlaybackRequest request)
    {
        _subtitleCts?.Cancel();
        _subtitleCts?.Dispose();
        _subtitleCts = new CancellationTokenSource();

        if (IsLive(request))
        {
            ViewModel.SubtitleStatus = "";
            return;
        }

        try
        {
            var token = _subtitleCts.Token;
            await App.Settings.EnsureLoadedAsync(token);

            // A language picked for this title wins over the app preference, so
            // watching one film with French subtitles does not change the
            // default for every other title.
            var titleKey = SubtitleOffsetKey(request);
            var remembered = await App.SubtitleChoices.GetLanguageAsync(titleKey, token);

            await ViewModel.LoadSubtitlesAsync(
                request,
                token,
                App.Settings.PreferredSubtitleLanguage);

            var automaticLanguage = string.IsNullOrWhiteSpace(remembered)
                ? App.Settings.PreferredSubtitleLanguage
                : remembered;

            // Subtitles for the chosen language turn on without opening the
            // picker, unless something was already selected for this title.
            if (!_disposed &&
                !token.IsCancellationRequested &&
                !HasActiveSubtitle &&
                ViewModel.FindSubtitleForLanguage(automaticLanguage) is { } preferred)
            {
                // Playback may not have started yet; the track is attached when it does.
                if (!await ApplySelectedSubtitleAsync(preferred, applyNow: false, remember: false))
                {
                    // Fall back to Off rather than showing a track that never loaded.
                    RestoreSubtitleSelection(null);
                }
            }

            if (SubtitlesFlyout.IsOpen)
            {
                RefreshSubtitleFlyout();
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RefreshSubtitleFlyout()
    {
        if (SubtitleLanguageList.ItemsSource is null)
        {
            SubtitleLanguageList.ItemsSource = ViewModel.SubtitleMenu;
        }

        if (_versionsLanguage is not null)
        {
            SubtitleVersionList.ItemsSource ??= _versionsLanguage.Versions;
        }

        var status = ViewModel.SubtitleStatus;
        SubtitleStatusText.Text = status;
        SubtitleStatusPanel.Visibility = string.IsNullOrWhiteSpace(status)
            ? Visibility.Collapsed
            : Visibility.Visible;
        SubtitleLoadingRing.IsActive = ViewModel.IsLoadingSubtitles;
        SubtitleLoadingRing.Visibility = ViewModel.IsLoadingSubtitles
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateSubtitleCurrent();
        UpdateSubtitleTimingUi();
    }

    private void UpdateSubtitleCurrent()
    {
        var current = _selectedSubtitle is { } version
            ? $"{version.LanguageName} · {version.Label}"
            : _selectedEmbeddedName is { Length: > 0 } embedded
                ? $"{embedded} · Embedded"
                : null;

        if (current is null)
        {
            SubtitleCurrentText.Text = "";
            SubtitleCurrentText.Visibility = Visibility.Collapsed;
        }
        else
        {
            SubtitleCurrentText.Text = $"Current: {current}";
            SubtitleCurrentText.Visibility = Visibility.Visible;
        }

        if (SubtitleVersionView.Visibility == Visibility.Visible && _versionsLanguage is not null)
        {
            SubtitleVersionHint.Text = _selectedSubtitle is not null &&
                                       _selectedSubtitle.LanguageCode == _versionsLanguage.LanguageCode
                ? $"Current: {_selectedSubtitle.Label}"
                : "Choose the version that matches your release.";
        }
    }

    // ------------------------------------------------------------- source loading

    private async Task LoadSourcesAsync(PlaybackRequest request, bool autoStart = false)
    {
        _sourceCts?.Cancel();
        _sourceCts?.Dispose();
        _sourceCts = new CancellationTokenSource();

        // Continue watching (request.AutoPlay), episode chaining, and Live TV
        // addon channels are always play intents, so they skip the source picker
        // even when the VOD autoplay preference is off.
        var isLive = IsLive(request);
        _forceAutoplay = autoStart || request.AutoPlay || isLive;

        if (ViewModel.Request != request)
        {
            ViewModel.Request = request;
        }

        await App.Settings.EnsureLoadedAsync();
        _engine.SetSubtitleStyle(CurrentSubtitleStyle());

        // M3U channels carry their direct stream URL and play immediately.
        if (request.DirectStream is { } direct)
        {
            _liveTriedUrls.Clear();
            _liveEverPlayed = false;
            _liveSourceWatchdog?.Stop();
            var directSource = ViewModel.SetDirectSource(request, direct);
            SourcesButton.IsEnabled = false;
            _pendingSource = directSource;
            TryStartPlayback();
            return;
        }

        if (!isLive)
        {
            await RestoreProgressAsync(request);
            await RestoreSubtitleDelayAsync(request);

            // Fast path: start the last source that actually played, while the
            // normal source search runs in parallel. A dead URL therefore costs
            // at most the watchdog window, never the full discovery wait.
            var savedSource = await FindRememberedSourceAsync(request);
            if (savedSource is not null && (App.Settings.Autoplay || _forceAutoplay))
            {
                _sourceDiscovery = ViewModel.LoadAsync(request, _sourceCts.Token);
                _ = CompleteSourceDiscoveryAsync(_sourceDiscovery);

                _cachedAttempt = savedSource;
                _pendingSource = savedSource;
                ViewModel.StatusText = "Starting your last source…";
                TryStartPlayback();
                return;
            }
        }
        else
        {
            _liveTriedUrls.Clear();
            _liveEverPlayed = false;
            _liveSourceWatchdog?.Stop();
        }

        _sourceDiscovery = ViewModel.LoadAsync(request, _sourceCts.Token);
        var loaded = await _sourceDiscovery;
        if (_disposed || _sourceCts.IsCancellationRequested)
        {
            return;
        }

        if (!loaded)
        {
            HideLoadingOverlay();
            SourcesButton.IsEnabled = false;
            ShowPlaybackError(ViewModel.ErrorMessage, canSwitch: false);
            return;
        }

        SourcesButton.IsEnabled = true;
        ShowChrome();

        var autoplay = isLive
            ? SelectLiveAutoplaySource()
            : SelectAutoplaySource(force: _forceAutoplay);
        if (autoplay is not null)
        {
            _pendingSource = autoplay;
            TryStartPlayback();
            return;
        }

        // Nothing to auto-play yet: keep the artwork up so the picker sits on
        // the poster instead of the bare video surface, and let the user choose.
        ShowPickerBackdrop();
        OpenSources();
    }

    /// <summary>
    /// The last source that reached "playing" for this exact movie or episode,
    /// when it is still fresh and still belongs to a configured addon.
    /// </summary>
    private async Task<PlaybackSource?> FindRememberedSourceAsync(PlaybackRequest request)
    {
        try
        {
            await App.Addons.EnsureLoadedAsync();

            var entry = App.WatchProgress.Find(request.VideoId);
            if (entry is not { IsSourceFresh: true, SourceUrl: { Length: > 0 } url })
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(entry.SourceAddonUrl) &&
                App.Addons.GetEnabledEntry(entry.SourceAddonUrl) is null)
            {
                _ = App.WatchProgress.ForgetSourceAsync(request.VideoId);
                return null;
            }

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                return null;
            }

            return new PlaybackSource
            {
                Url = url,
                AddonName = string.IsNullOrWhiteSpace(entry.SourceAddon) ? "Saved source" : entry.SourceAddon,
                AddonUrl = entry.SourceAddonUrl,
                QualityLabel = string.IsNullOrWhiteSpace(entry.SourceQuality) ? "Auto" : entry.SourceQuality,
                ProviderLine = "Last used",
                Headers = entry.SourceHeaders,
            };
        }
        catch
        {
            return null;
        }
    }

    private async Task CompleteSourceDiscoveryAsync(Task<bool> discovery)
    {
        try
        {
            var loaded = await discovery;
            if (!_disposed)
            {
                SourcesButton.IsEnabled = loaded;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            // The cached source is playing; discovery failures are invisible.
        }
    }

    /// <summary>
    /// A remembered source didn't play. Drop it and fall back to the source
    /// list that was fetched in the background, without showing an error.
    /// </summary>
    private async Task HandleCachedSourceFailureAsync()
    {
        if (_cachedAttempt is null || _disposed)
        {
            return;
        }

        var failed = _cachedAttempt;
        _cachedAttempt = null;
        _cachedWatchdog?.Stop();

        // Stop the dead attempt now so a late "playing" event can't take over
        // the player while the fallback is being prepared.
        _switching = true;
        _engine.Stop();
        _currentSource = null;
        ClearPlayingIntent();
        _playing = false;
        SyncWakeLock();

        var request = ViewModel.Request;
        if (request is not null)
        {
            await App.WatchProgress.ForgetSourceAsync(request.VideoId);
        }

        if (_disposed)
        {
            return;
        }

        _errorVisible = false;
        ErrorPanel.Visibility = Visibility.Collapsed;
        ShowLoadingOverlay("That saved source didn't work. Finding another…");

        var discovery = _sourceDiscovery;
        if (discovery is null)
        {
            if (request is null)
            {
                ShowPlaybackError("Couldn't find a source.", canSwitch: false);
                return;
            }

            discovery = ViewModel.LoadAsync(request, _sourceCts?.Token ?? CancellationToken.None);
        }

        bool loaded;
        try
        {
            loaded = await discovery;
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (_disposed)
        {
            return;
        }

        _sourceDiscovery = null;
        SourcesButton.IsEnabled = loaded;

        if (!loaded)
        {
            ShowPlaybackError(ViewModel.ErrorMessage, canSwitch: false);
            return;
        }

        ShowChrome();

        var next = SelectAutoplaySource(failed.Url, force: _forceAutoplay);

        // Sources may still be arriving; give the remaining addons a chance
        // before showing the picker with a single failed entry.
        if (next is null && ViewModel.IsDiscovering)
        {
            try
            {
                await ViewModel.WaitForSourcesAsync(_sourceCts?.Token ?? CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            next = SelectAutoplaySource(failed.Url, force: _forceAutoplay);
        }

        if (next is not null)
        {
            _pendingSource = next;
            TryStartPlayback();
            return;
        }

        ShowPickerBackdrop();
        OpenSources();
    }

    /// <summary>
    /// Picks up the locally saved position for this movie or episode. The
    /// position is applied to the first source played; switching sources keeps
    /// the live playback position instead.
    /// </summary>
    private async Task RestoreProgressAsync(PlaybackRequest request)
    {
        try
        {
            await App.WatchProgress.EnsureLoadedAsync();
            if (!App.Settings.ResumePlayback)
            {
                return;
            }

            var saved = App.WatchProgress.Find(request.VideoId);

            if (saved is { Completed: false, PositionMs: > 0 })
            {
                _resumeFromHistoryMs = saved.PositionMs;
                ResumeText.Text = $"Resuming from {FormatTime(saved.PositionMs)}";
                ResumePanel.Visibility = Visibility.Visible;
            }
        }
        catch
        {
            // Watch history is optional; playback starts from the beginning.
        }
    }

    private void HideResumeHint()
    {
        _resumeHintTimer?.Stop();
        ResumePanel.Visibility = Visibility.Collapsed;
    }

    private static SubtitleStyle CurrentSubtitleStyle() => new(
        Math.Clamp(App.Settings.SubtitleTextScale, 0.5, 2.0),
        App.Settings.SubtitleBackground switch
        {
            "None" => SubtitleBackground.None,
            "Solid" => SubtitleBackground.Solid,
            _ => SubtitleBackground.Dim,
        });

    private void StartOver_Click(object sender, RoutedEventArgs e)
    {
        _resumeFromHistoryMs = 0;

        if (_engine.IsSeekable && _currentSource is not null)
        {
            _engine.PositionMs = 0;
            _positionMs = 0;
        }

        HideResumeHint();
        ShowChrome();
        StartChromeTimer();
    }

    private PlaybackSource? SelectAutoplaySource(string? avoidUrl = null, bool force = false)
    {
        if (!force && !App.Settings.Autoplay)
        {
            return null;
        }

        IEnumerable<PlaybackSource> candidates = ViewModel.Sources;
        if (!string.IsNullOrWhiteSpace(avoidUrl))
        {
            candidates = candidates.Where(
                source => !source.Url.Equals(avoidUrl, StringComparison.OrdinalIgnoreCase));
        }

        var preferred = App.Settings.PreferredQuality;
        if (string.IsNullOrWhiteSpace(preferred))
        {
            return candidates.FirstOrDefault();
        }

        return candidates.FirstOrDefault(
                   source => source.QualityLabel.Equals(preferred, StringComparison.OrdinalIgnoreCase))
               ?? candidates.FirstOrDefault();
    }

    // ------------------------------------------------------------ next episode

    /// <summary>True when the request is one episode of a series.</summary>
    private static bool IsEpisodic(PlaybackRequest request) =>
        request.Episode > 0 &&
        (request.Type.Equals("series", StringComparison.OrdinalIgnoreCase) ||
         request.Type.Equals("tv", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Resolves the episode after the current one. Requests coming from the
    /// details page already carry the full episode list; a Continue watching
    /// entry does not, so the series metadata is fetched in the background.
    /// </summary>
    private async Task LoadNextEpisodeAsync(PlaybackRequest request)
    {
        _nextEpisodeCts?.Cancel();
        _nextEpisodeCts?.Dispose();
        _nextEpisodeCts = new CancellationTokenSource();
        var cancellationToken = _nextEpisodeCts.Token;

        _nextEpisode = null;
        ViewModel.NextEpisode = null;
        HideUpNext();

        if (!IsEpisodic(request))
        {
            ViewModel.ClearSeries();
            _ = EnrichDisplayMetaAsync(request, cancellationToken);
            return;
        }

        try
        {
            var meta = request.Meta;
            if (meta.Videos is not { Count: > 1 })
            {
                meta = await FetchMetaAsync(request.Type, meta, needsEpisodes: true, cancellationToken) ?? meta;
            }

            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                return;
            }

            _seriesMeta = meta;
            ViewModel.SetDisplayMeta(meta);
            await ViewModel.SetSeriesAsync(meta, request, cancellationToken);
            if (cancellationToken.IsCancellationRequested || _disposed)
            {
                return;
            }

            _nextEpisode = FindNextEpisode(meta, request.Season, request.Episode);
            ViewModel.NextEpisode = _nextEpisode;
            UpdateUpNextVisibility();
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            _nextEpisode = null;
            ViewModel.NextEpisode = null;
        }
    }

    /// <summary>
    /// A movie or live channel opened from Continue watching or a catalog
    /// carries only the stub meta (name, poster, type). Resolve the plot,
    /// genres and year in the background so the pause details have something to
    /// say; the details page path already comes in complete.
    /// </summary>
    private async Task EnrichDisplayMetaAsync(
        PlaybackRequest request,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(request.Meta.Description))
        {
            return;
        }

        var full = await FetchMetaAsync(
            request.Type,
            request.Meta,
            needsEpisodes: false,
            cancellationToken);
        if (full is null || _disposed || cancellationToken.IsCancellationRequested)
        {
            return;
        }

        ViewModel.SetDisplayMeta(full);
    }

    private async Task<MetaItem?> FetchMetaAsync(
        string type,
        MetaItem meta,
        bool needsEpisodes,
        CancellationToken cancellationToken)
    {
        var id = meta.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        try
        {
            await App.Addons.EnsureLoadedAsync(cancellationToken);
            await App.Addons.LoadManifestsAsync(cancellationToken);

            // Same priority order as the details page. The source addon is
            // part of the list; custom ids only match the addon that declared
            // their prefix.
            var clients = App.Addons.MetaCandidates(type, id, meta.SourceAddonUrl)
                .Select(entry => entry.Client)
                .ToList();

            if (clients.Count == 0 && App.Addons.GetEnabledEntry(meta.SourceAddonUrl)?.Client is { } preferred)
            {
                clients.Add(preferred);
            }

            var needsVideos = needsEpisodes;

            foreach (var client in clients)
            {
                try
                {
                    var full = await client.GetMetaAsync(type, id, cancellationToken);
                    if (needsVideos && full.Videos is not { Count: > 0 })
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(full.SourceAddonUrl))
                    {
                        full.SourceAddonUrl = meta.SourceAddonUrl;
                    }

                    return full;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch
                {
                    // Try the next metadata addon.
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch
        {
            // Without metadata the details simply fall back to the stub.
        }

        return null;
    }

    private static MetaVideo? FindNextEpisode(MetaItem meta, int season, int episode)
    {
        var ordered = meta.Videos?
            .Where(video => video.EpisodeNumber > 0)
            .OrderBy(video => video.Season == 0 ? int.MaxValue : video.Season)
            .ThenBy(video => video.EpisodeNumber)
            .ToList();

        if (ordered is not { Count: > 0 })
        {
            return null;
        }

        var index = ordered.FindIndex(video =>
            video.Season == season && video.EpisodeNumber == episode);

        return index >= 0 && index + 1 < ordered.Count ? ordered[index + 1] : null;
    }

    /// <summary>
    /// The card appears a little before the end (5%, clamped to 15–90 seconds)
    /// so the credits can be skipped, and again when playback finishes.
    /// </summary>
    private void UpdateUpNextVisibility()
    {
        if (_disposed)
        {
            return;
        }

        if (_nextEpisode is null || _upNextDismissed)
        {
            HideUpNext();
            return;
        }

        if (!_ended)
        {
            if (_lengthMs <= 0)
            {
                return;
            }

            var lead = Math.Clamp((long)(_lengthMs * 0.05), 15_000, 90_000);
            var showAtMs = _lengthMs - lead;

            // When the credits start is known, the card follows them instead of
            // an arbitrary percentage.
            var outro = _skipSegments
                .Where(segment => segment.Kind is SkipSegmentKind.Outro or SkipSegmentKind.MovieCredits)
                .OrderByDescending(segment => segment.EndMs)
                .FirstOrDefault();

            if (outro is not null)
            {
                showAtMs = Math.Min(showAtMs, outro.StartMs);
            }

            if (_positionMs < showAtMs)
            {
                HideUpNext();
                return;
            }
        }

        ShowUpNext();
    }

    private void ShowUpNext()
    {
        if (_nextEpisode is null || _upNextDismissed)
        {
            return;
        }

        if (UpNextPanel.Visibility != Visibility.Visible)
        {
            UpNextPanel.Visibility = Visibility.Visible;
        }
    }

    private void HideUpNext()
    {
        if (UpNextPanel.Visibility != Visibility.Collapsed)
        {
            UpNextPanel.Visibility = Visibility.Collapsed;
        }
    }

    private void PlayNext_Click(object sender, RoutedEventArgs e)
    {
        StopAutoAdvanceCountdown();
        _ = PlayNextEpisodeAsync();
    }

    private void DismissUpNext_Click(object sender, RoutedEventArgs e)
    {
        // Also cancels the automatic switch for this episode.
        StopAutoAdvanceCountdown();
        _upNextDismissed = true;
        HideUpNext();
        if (_ended)
        {
            EndedText.Visibility = Visibility.Visible;
        }
    }

    /// <summary>
    /// Starts the delay configured in Settings. Zero keeps the original
    /// behavior and switches episodes immediately.
    /// </summary>
    private void StartAutoAdvanceCountdown()
    {
        StopAutoAdvanceCountdown();

        var seconds = Math.Max(0, App.Settings.AutoAdvanceDelaySeconds);
        if (seconds == 0)
        {
            _ = PlayNextEpisodeAsync();
            return;
        }

        _autoAdvanceSecondsLeft = seconds;
        UpdateAutoAdvanceCountdownText();
        UpNextCountdownText.Visibility = Visibility.Visible;
        _autoAdvanceTimer?.Start();
    }

    private void TickAutoAdvanceCountdown()
    {
        if (_disposed || _autoAdvanceTimer is null)
        {
            return;
        }

        _autoAdvanceSecondsLeft--;
        if (_autoAdvanceSecondsLeft <= 0)
        {
            StopAutoAdvanceCountdown();
            _ = PlayNextEpisodeAsync();
            return;
        }

        UpdateAutoAdvanceCountdownText();
    }

    private void UpdateAutoAdvanceCountdownText()
    {
        UpNextCountdownText.Text = _autoAdvanceSecondsLeft == 1
            ? "Playing next in 1 second"
            : $"Playing next in {_autoAdvanceSecondsLeft} seconds";
    }

    private void StopAutoAdvanceCountdown()
    {
        _autoAdvanceTimer?.Stop();
        UpNextCountdownText.Visibility = Visibility.Collapsed;
        UpNextCountdownText.Text = "";
    }

    /// <summary>
    /// Switches the same player to the next episode, keeping the current
    /// window, chrome and subtitles logic. The next episode's remembered
    /// source is used when available; otherwise the best source is chosen.
    /// </summary>
    private Task PlayNextEpisodeAsync() =>
        _nextEpisode is { } next ? PlayEpisodeAsync(next) : Task.CompletedTask;

    /// <summary>
    /// Switches the same player to any episode of the series: saves the
    /// current position, resets per-episode state, and starts the new episode
    /// with its remembered source or the best available one.
    /// </summary>
    private async Task PlayEpisodeAsync(MetaVideo episode)
    {
        if (_advancing || _disposed || _seriesMeta is not { } series)
        {
            return;
        }

        if (ViewModel.Request is { } current &&
            current.Season == episode.Season &&
            current.Episode == episode.EpisodeNumber &&
            !_errorVisible)
        {
            return;
        }

        _advancing = true;
        try
        {
            // Save the finished (or skipped) episode before the request changes.
            PersistProgress(_positionMs, _lengthMs);

            var request = PlaybackRequest.ForEpisode(series, episode);

            _nextEpisode = null;
            _upNextDismissed = false;
            ViewModel.NextEpisode = null;
            HideUpNext();
            StopAutoAdvanceCountdown();

            PrepareNextEpisode();

            ViewModel.Request = request;
            ViewModel.MarkCurrentEpisode(episode.Season, episode.EpisodeNumber);
            _ = LoadSubtitlesAsync(request);
            _ = LoadNextEpisodeAsync(request);
            _ = LoadSkipSegmentsAsync(request);
            await LoadSourcesAsync(request, autoStart: true);
        }
        finally
        {
            _advancing = false;
        }
    }

    /// <summary>Resets per-episode state before the next episode is loaded.</summary>
    private void PrepareNextEpisode()
    {
        ResetSkipState();
        _cachedAttempt = null;
        _cachedWatchdog?.Stop();
        _sourceDiscovery = null;
        _nextEpisodeCts?.Cancel();
        _switching = true;
        _engine.Stop();
        _currentSource = null;

        var staleCache = _streamCache;
        _streamCache = null;
        if (staleCache is not null)
        {
            _ = staleCache.DisposeAsync().AsTask();
        }

        ClearPlayingIntent();
        _playing = false;
        SyncWakeLock();
        _ended = false;
        _errorVisible = false;
        _positionMs = 0;
        _lengthMs = 0;
        _resumeMs = 0;
        _resumeFromHistoryMs = 0;
        _upNextDismissed = false;

        _subtitleApplied = false;
        _selectedSubtitle = null;
        _selectedSubtitlePath = null;
        _versionsLanguage = null;
        _selectedEmbeddedTrackId = -1;
        _selectedEmbeddedName = null;
        _selectedEmbeddedCode = null;
        ViewModel.SetEmbeddedSubtitles([]);
        UpdateSubtitleTimingUi();
        UpdateSubtitleIndicator();
        ViewModel.SelectSubtitle(null);
        ViewModel.SubtitleStatus = "";

        if (SubtitlesFlyout.IsOpen)
        {
            SubtitlesFlyout.Hide();
        }

        if (EpisodesFlyout.IsOpen)
        {
            EpisodesFlyout.Hide();
        }

        if (_sourcesFlyoutOpen)
        {
            CloseSources();
        }

        _resumeHintTimer?.Stop();
        ResumePanel.Visibility = Visibility.Collapsed;
        EndedText.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        HideBuffer();
        HideUpNext();
        ShowLoadingOverlay();
        UpdatePlayPauseUi();
        ShowChrome();
    }

    private void TryStartPlayback()
    {
        if (_disposed || !_engine.IsReady || _pendingSource is null)
        {
            return;
        }

        var source = _pendingSource;
        _pendingSource = null;
        PlaySource(source);
    }

    private void PlaySource(PlaybackSource source) => _ = PlaySourceAsync(source);

    /// <summary>
    /// Resolves where the source should actually play from, then hands it to
    /// the engine. A backend without a seek cache of its own (libVLC) plays
    /// on-demand files through the localhost read-ahead proxy so a seek is a
    /// disk read instead of another trip to the provider; mpv seeks from its own
    /// demuxer cache, so it takes the addon URL directly and starts sooner.
    /// Anything the proxy can't help with (live TV, HLS, servers without range
    /// support) plays straight from the addon on either backend.
    /// </summary>
    private async Task PlaySourceAsync(PlaybackSource source)
    {
        // Keep the title artwork up for the whole start-up window: source
        // discovery, cache setup, and the engine opening the stream.
        // HandlePlaying takes it down once there are actual frames.
        ShowLoadingOverlay("Starting stream…");

        if (!_engine.IsReady)
        {
            _pendingSource = source;
            return;
        }

        var attempt = ++_playAttempt;
        var url = source.Url;
        StreamCacheSession? cache = null;
        _startWatch.Restart();

        if (ShouldCacheSource(source))
        {
            try
            {
                cache = await StreamCacheSession.TryCreateAsync(
                    new Uri(source.Url), source.Headers, _streamCacheCts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception)
            {
                // A broken cache must never stop a source from playing.
                PlayerLog.Write($"cache setup failed, playing direct: {exception.Message}");
            }

            if (_disposed || attempt != _playAttempt)
            {
                if (cache is not null)
                {
                    await cache.DisposeAsync();
                }

                return;
            }

            if (cache is not null)
            {
                url = cache.Url;
            }
        }
        else if (_engine.ManagesSeekCache)
        {
            PlayerLog.Write($"playing direct: {_engine.Id} seeks from its own cache");
        }

        PlaySourceCore(source, url, cache);
    }

    /// <summary>
    /// Only plain on-demand HTTP files can be helped by the local proxy, and only
    /// on a backend that needs it: mpv's demuxer cache is seekable on its own, so
    /// putting the proxy in front of it would add a probe round-trip and a second
    /// upstream connection to every start and buy nothing.
    /// </summary>
    private bool ShouldCacheSource(PlaybackSource source)
    {
        if (_engine.ManagesSeekCache ||
            ViewModel.Request is null ||
            IsLive(ViewModel.Request) ||
            source.IsHls)
        {
            return false;
        }

        if (!Uri.TryCreate(source.Url, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return false;
        }

        var path = uri.AbsolutePath;
        return !path.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) &&
               !path.EndsWith(".m3u", StringComparison.OrdinalIgnoreCase) &&
               !path.EndsWith(".mpd", StringComparison.OrdinalIgnoreCase);
    }

    private void PlaySourceCore(PlaybackSource source, string url, StreamCacheSession? cache)
    {
        if (!_engine.IsReady)
        {
            return;
        }

        try
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            _errorVisible = false;
            AbortLyricSync();

            var resume = !_ended &&
                         _engine.State is PlaybackState.Playing
                             or PlaybackState.Paused
                             or PlaybackState.Buffering
                ? Math.Max(0, _engine.PositionMs)
                : 0;

            if (resume > 0 && _lengthMs > 0)
            {
                PersistProgress(resume, _lengthMs);
            }

            // The first source of this title continues from the local history.
            if (resume == 0 && _resumeFromHistoryMs > 0)
            {
                resume = _resumeFromHistoryMs;
                _lastProgressSaveUtc = DateTime.UtcNow;
            }

            _ended = false;
            _resumeMs = resume;
            _positionMs = resume;
            _lengthMs = 0;
            _switching = true;
            _currentSource = null;
            _engine.Stop();

            var previousCache = _streamCache;
            _streamCache = cache;
            if (previousCache is not null)
            {
                _ = previousCache.DisposeAsync().AsTask();
            }

            // The discarded source's tracks must not leak into the new menu.
            _audioTracks = [];
            _selectedAudioTrackId = -1;
            _audioListDirty = true;
            _audioPreferenceApplied = false;
            UpdateAudioIndicator();

            // Embedded subtitle ids belong to the previous stream. The chosen
            // language is kept so the same track can be re-selected when the
            // new stream exposes its own tracks.
            _selectedEmbeddedTrackId = -1;
            _selectedEmbeddedName = null;
            ViewModel.SetEmbeddedSubtitles([]);
            UpdateSubtitleCurrent();
            UpdateSubtitleTimingUi();

            var media = new PlaybackMedia(
                url,
                StartPositionMs: resume,
                IsLive: IsLive(ViewModel.Request),
                IsHls: source.IsHls,
                // The proxy already attaches the provider headers upstream,
                // and sending them to 127.0.0.1 would only confuse the engine.
                Headers: cache is null ? source.Headers : null);

            PlayerLog.Write(
                $"play quality={source.QualityLabel} format={source.FormatLabel} " +
                $"hls={source.IsHls} live={IsLive(ViewModel.Request)} " +
                $"resume={resume}ms local={cache is not null} " +
                $"headers=[{string.Join(',', source.Headers?.Keys ?? [])}] url={url}");
            _seekWatch.Restart();

            _currentSource = source;
            _subtitleApplied = false;

            if (ReferenceEquals(source, _cachedAttempt))
            {
                _cachedWatchdog?.Stop();
                _cachedWatchdog?.Start();
            }

            if (IsLiveAddon(ViewModel.Request))
            {
                _liveTriedUrls.Add(source.Url);
                _liveSourceWatchdog?.Stop();
                _liveSourceWatchdog?.Start();
            }

            foreach (var candidate in ViewModel.Sources)
            {
                candidate.IsCurrent = ReferenceEquals(candidate, source) ||
                                      candidate.Url.Equals(source.Url, StringComparison.OrdinalIgnoreCase);
            }

            ViewModel.SelectedSource = source;
            CloseSources();
            ShowBuffer("Starting stream…");
            if (!_engine.TryPlay(media))
            {
                throw new InvalidOperationException("The video engine couldn't start this source.");
            }

            ShowChrome();
            StartChromeTimer();
        }
        catch (Exception exception)
        {
            _switching = false;

            if (_cachedAttempt is not null)
            {
                _ = HandleCachedSourceFailureAsync();
                return;
            }

            if (IsLiveAddon(ViewModel.Request))
            {
                _ = TryNextLiveSourceAsync();
                return;
            }

            ShowPlaybackError($"Couldn't start this source. {exception.Message}", ViewModel.HasSources);
        }
    }

    /// <summary>Live TV channel: explicit live flag or "tv"/"channel" type with no episode attached.</summary>
    private static bool IsLive(PlaybackRequest? request) =>
        request is not null &&
        (request.IsLiveChannel ||
         (request.Episode == 0 &&
          (request.Type.Equals("tv", StringComparison.OrdinalIgnoreCase) ||
           request.Type.Equals("channel", StringComparison.OrdinalIgnoreCase))));

    /// <summary>Live TV channel backed by Stremio stream addons (autoplays and auto-tries next source).</summary>
    private static bool IsLiveAddon(PlaybackRequest? request) =>
        IsLive(request) && request?.DirectStream is null;

    // ------------------------------------------------------------ audio tracks

    private void HandleEsChanged(PlaybackTrackKind kind)
    {
        if (_switching)
        {
            return;
        }

        if (kind is PlaybackTrackKind.Audio)
        {
            // Elementary-stream events arrive off the UI thread.
            _audioListDirty = true;
            Dispatch(() =>
            {
                if (_audioListDirty)
                {
                    RefreshAudioTracks();
                }

                if (AudioMenu.IsOpen)
                {
                    RebuildAudioMenu();
                }
            });
            return;
        }

        if (kind is PlaybackTrackKind.Subtitle)
        {
            Dispatch(() =>
            {
                RefreshEmbeddedSubtitles();
                if (SubtitlesFlyout.IsOpen)
                {
                    RefreshSubtitleFlyout();
                }
            });
        }
    }

    /// <summary>
    /// Streams are parsed as the media starts, so the track list is complete
    /// only once playback settles. Read it lazily and keep it fresh with the
    /// ES* events afterwards.
    /// </summary>
    private void RefreshAudioTracks()
    {
        try
        {
            _audioTracks = _engine.AudioTracks;
            _selectedAudioTrackId = _engine.CurrentAudioTrackId;
        }
        catch
        {
            _audioTracks = [];
            _selectedAudioTrackId = -1;
        }

        _audioListDirty = false;
        ApplyPreferredAudioTrack();
        UpdateAudioIndicator();
    }

    /// <summary>
    /// Applies the preferred audio language once per source, after the stream
    /// has exposed its tracks. A manual pick in the player wins for that source.
    /// </summary>
    private void ApplyPreferredAudioTrack()
    {
        if (_audioPreferenceApplied)
        {
            return;
        }

        var preferred = App.Settings.PreferredAudioLanguage;
        if (string.IsNullOrWhiteSpace(preferred))
        {
            _audioPreferenceApplied = true;
            return;
        }

        var match = _audioTracks.FirstOrDefault(track =>
            track.Id >= 0 &&
            !string.IsNullOrWhiteSpace(track.LanguageCode) &&
            SubtitleLanguages.SameLanguage(track.LanguageCode, preferred));

        if (match is null)
        {
            // Tracks can still be arriving; the next TracksChanged retries.
            return;
        }

        _audioPreferenceApplied = true;
        PlayerLog.Write(
            $"preferred audio {preferred} matched '{match.DisplayName}' " +
            $"({match.LanguageCode ?? "?"}) id={match.Id}");

        if (match.Id == _engine.CurrentAudioTrackId)
        {
            _selectedAudioTrackId = match.Id;
            return;
        }

        if (_engine.SelectAudioTrack(match.Id))
        {
            _selectedAudioTrackId = match.Id;
        }
    }

    private void AudioMenu_Opened(object? sender, object e)
    {
        if (_audioListDirty || _engine.State != PlaybackState.Playing || AudioMenu.Items.Count == 0)
        {
            RefreshAudioTracks();
        }

        RebuildAudioMenu();
    }

    private void RebuildAudioMenu()
    {
        AudioMenu.Items.Clear();

        if (!_engine.IsReady || _audioTracks.Count == 0)
        {
            AudioMenu.Items.Add(new MenuFlyoutItem { Text = "No audio tracks", IsEnabled = false });
            return;
        }

        foreach (var track in _audioTracks)
        {
            var item = new ToggleMenuFlyoutItem
            {
                Text = track.DisplayName,
                IsChecked = track.Id == _selectedAudioTrackId,
                Tag = track.Id,
            };
            item.Click += AudioTrack_Click;
            AudioMenu.Items.Add(item);
        }
    }

    private void AudioTrack_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: long id } || !_engine.IsReady)
        {
            return;
        }

        if (!_engine.SelectAudioTrack(id))
        {
            return;
        }

        _selectedAudioTrackId = id;
        _audioPreferenceApplied = true;
        foreach (var item in AudioMenu.Items.OfType<ToggleMenuFlyoutItem>())
        {
            item.IsChecked = item.Tag is long other && other == id;
        }
    }

    /// <summary>
    /// Subtitles have no chrome of their own, so the CC button carries the
    /// state: the icon turns brand-coloured while a track is showing.
    /// </summary>
    private void UpdateSubtitleIndicator() =>
        SubtitlesIcon.Style = HasActiveSubtitle
            ? Resources["PlayerIconActiveStyle"] as Style
            : null;

    /// <summary>
    /// A second audio track is a choice worth advertising; the glyph itself
    /// carries the state instead of a dot in the button's corner.
    /// </summary>
    private void UpdateAudioIndicator() =>
        AudioIcon.Style = _audioTracks.Count > 1
            ? Resources["PlayerIconActiveStyle"] as Style
            : null;

    private void Dispatch(Action action)
    {
        if (_disposed)
        {
            return;
        }

        if (DispatcherQueue.HasThreadAccess)
        {
            action();
        }
        else
        {
            DispatcherQueue.TryEnqueue(() =>
            {
                if (!_disposed)
                {
                    action();
                }
            });
        }
    }

    private void HandlePlaying()
    {
        // Only the first playing event after a source was chosen is a start; a
        // resume has nothing to time against and must not report the whole watch
        // session as start-up cost.
        var startCost = _startWatch.IsRunning
            ? $", {_startWatch.ElapsedMilliseconds}ms after the source was chosen"
            : "";
        _startWatch.Stop();
        PlayerLog.Write(
            $"playing at {_engine.PositionMs}ms {_seekWatch.ElapsedMilliseconds}ms after the last seek/start{startCost}");
        LogPlayPauseReached("playing");
        _playingIntent = null;
        RestorePausedOutput();
        _switching = false;
        _playing = true;
        _ended = false;
        _stopReported = false;
        ReportScrobble(PlaybackSignal.Started);
        _errorVisible = false;
        SyncWakeLock();

        ClearStalePauseMute();
        ResetInfoCard();
        ResetStallClock(_engine.PositionMs);
        _stallTimer.Start();

        HideLoadingOverlay();
        ErrorPanel.Visibility = Visibility.Collapsed;
        EndedText.Visibility = Visibility.Collapsed;
        HideBuffer();
        _engine.SetSubtitleStyle(CurrentSubtitleStyle());
        RefreshAudioTracks();
        UpdatePlayPauseUi();
        SeekSlider.IsEnabled = _engine.IsSeekable;
        ShowChrome();
        StartChromeTimer();

        if (ResumePanel.Visibility == Visibility.Visible)
        {
            _resumeHintTimer?.Stop();
            _resumeHintTimer?.Start();
        }

        if (_resumeMs > 0 && _engine.IsSeekable)
        {
            _engine.PositionMs = _resumeMs;
        }

        _resumeMs = 0;
        _resumeFromHistoryMs = 0;
        RefreshChapterSkipSegmentsIfNeeded();
        UpdateSkipSegmentUi();
        _cachedAttempt = null;
        _cachedWatchdog?.Stop();
        _liveEverPlayed = true;
        _liveSourceWatchdog?.Stop();

        // Attach the working source to the history entry as early as possible.
        PersistProgress(_positionMs, _lengthMs);

        if (!_subtitleApplied &&
            _selectedSubtitle is not null &&
            !string.IsNullOrWhiteSpace(_selectedSubtitlePath))
        {
            ApplyLocalSubtitle(_selectedSubtitlePath);
        }

        // The engine resets subtitle timing for every new media.
        ApplySubtitleDelay();
        UpdateSubtitleTimingUi();

        // Tracks that parsed while the new source was starting can be picked
        // up here; later ones arrive through the ES events.
        RefreshEmbeddedSubtitles();

        // A new picture means a new vout, and a new vout starts with no lift.
        _appliedSubtitleLift = -1;
        RefreshSubtitleLift();
    }

    private void HandlePaused()
    {
        LogPlayPauseReached("paused");
        _playingIntent = null;
        _playing = false;
        SyncWakeLock();
        _stallTimer.Stop();
        HideBuffer();
        PersistProgress(_positionMs, _lengthMs);
        ReportScrobble(PlaybackSignal.Paused);
        UpdatePlayPauseUi();
        ShowChrome();
        _chromeTimer.Stop();
        ScheduleInfoCard();
    }

    private void HandleStopped()
    {
        AbortLyricSync();
        if (_disposed)
        {
            return;
        }

        if (_cachedAttempt is not null)
        {
            _ = HandleCachedSourceFailureAsync();
            return;
        }

        if (_switching)
        {
            return;
        }

        if (IsLiveAddon(ViewModel.Request) && !_liveEverPlayed && _currentSource is not null)
        {
            _ = TryNextLiveSourceAsync();
            return;
        }

        PersistProgress(_positionMs, _lengthMs);
        ClearPlayingIntent();

        if (!_ended && !_stopReported)
        {
            ReportScrobble(PlaybackSignal.Stopped);
            _stopReported = true;
        }

        _playing = false;
        SyncWakeLock();
        _stallTimer.Stop();
        HideBuffer();
        HideInfoCard();
        UpdatePlayPauseUi();
        ShowChrome();
    }

    private void HandleEndReached()
    {
        AbortLyricSync();
        // A source that never reached "playing" is a failed attempt, not a
        // finished title. Marking it completed would hide it from Continue
        // watching and lose the resume position.
        if (_cachedAttempt is not null)
        {
            _ = HandleCachedSourceFailureAsync();
            return;
        }

        if (IsLiveAddon(ViewModel.Request) && !_liveEverPlayed && _currentSource is not null)
        {
            _ = TryNextLiveSourceAsync();
            return;
        }

        if (_switching)
        {
            return;
        }

        if (IsLive(ViewModel.Request))
        {
            _liveSourceWatchdog?.Stop();
            ClearPlayingIntent();
            _playing = false;
            _ended = true;
            SyncWakeLock();
            _stallTimer.Stop();
            HideBuffer();
            UpdatePlayPauseUi();
            ShowChrome();
            _chromeTimer.Stop();
            return;
        }

        ClearPlayingIntent();
        _playing = false;
        _ended = true;
        _skipSegmentDismissed = true;
        SyncWakeLock();
        RefreshSkipVisibility();
        _stallTimer.Stop();
        _positionMs = _lengthMs > 0 ? _lengthMs : _positionMs;
        PersistProgress(_positionMs, _lengthMs, completed: true);
        ReportScrobble(PlaybackSignal.Completed);
        _stopReported = true;

        var autoAdvance =
            _nextEpisode is not null &&
            !_upNextDismissed &&
            App.Settings.AutoAdvance;

        UpdateUpNextVisibility();
        HideResumeHint();
        HideBuffer();
        HideInfoCard();
        UpdatePlayPauseUi();
        ShowChrome();
        _chromeTimer.Stop();

        if (autoAdvance)
        {
            ShowUpNext();
            StartAutoAdvanceCountdown();
            return;
        }

        EndedText.Visibility = Visibility.Visible;
    }

    private void HandleTimeChanged(long time)
    {
        _positionMs = Math.Max(0, time);
        RefreshChapterSkipSegmentsIfNeeded();
        UpdateSkipSegmentUi();
        UpdateUpNextVisibility();
        UpdateLyricSyncPosition(_positionMs);

        if (_draggingSeek)
        {
            return;
        }

        TrackProgress();

        _suppressSeek = true;
        SeekSlider.Value = Math.Clamp(time, 0, (long)SeekSlider.Maximum);
        _suppressSeek = false;
        UpdateTimeText(time, _engine.DurationMs);
    }

    private void HandleLengthChanged(long length)
    {
        _lengthMs = Math.Max(0, length);
        RefreshChapterSkipSegmentsIfNeeded();
        UpdateSkipSegmentUi();
        UpdateUpNextVisibility();
        SeekSlider.Maximum = Math.Max(1, length);
        SeekSlider.IsEnabled = length > 0 && _engine.IsSeekable;
        UpdateTimeText(_engine.PositionMs, length);
    }

    // ------------------------------------------------------- skip segments

    /// <summary>
    /// Looks up IntroDB timestamps and reads the file's chapters. Any of the
    /// three can arrive first; merging waits for whichever is present.
    /// </summary>
    private async Task LoadSkipSegmentsAsync(PlaybackRequest request)
    {
        _skipCts?.Cancel();
        _skipCts?.Dispose();
        _skipCts = new CancellationTokenSource();
        var token = _skipCts.Token;

        try
        {
            await App.Settings.EnsureLoadedAsync(token);
            if (!App.Settings.SkipSegmentsEnabled || IsLive(request))
            {
                return;
            }

            var segments = await SkipSegmentsService.GetAsync(request, token);
            if (_disposed || token.IsCancellationRequested)
            {
                return;
            }

            _apiSkipSegments = segments;
            MergeSkipSegments();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch
        {
            // Skip data is an enhancement; playback never waits for it.
        }
    }

    /// <summary>
    /// Reads chapters once the engine has them. Titles named Opening, Ending or
    /// Recap are the most reliable segments for a specific release.
    /// </summary>
    private void RefreshChapterSkipSegmentsIfNeeded()
    {
        if (_chaptersRead || _disposed || !_engine.IsReady || _lengthMs <= 0)
        {
            return;
        }

        // Chapter lists appear a moment after playback starts, so probe rather
        // than giving up on the first empty answer.
        var now = DateTime.UtcNow;
        if ((now - _lastChapterProbeUtc).TotalMilliseconds < 1000)
        {
            return;
        }

        _lastChapterProbeUtc = now;
        if (++_chapterProbeAttempts > 8)
        {
            _chaptersRead = true;
            return;
        }

        var chapters = _engine.Chapters;
        if (chapters.Count < 2)
        {
            return;
        }

        _chaptersRead = true;
        _chapterSkipSegments = ChapterSkipSegments.FromChapters(chapters, _lengthMs);
        MergeSkipSegments();
    }

    private void MergeSkipSegments()
    {
        var isMovie = ViewModel.Request is { } request && SkipSegmentsService.IsMovie(request);
        _skipSegments = SkipSegmentRules.Merge(_apiSkipSegments, _chapterSkipSegments, isMovie);
        UpdateSkipSegmentUi();
    }

    /// <summary>
    /// Chooses the segment under the playhead, shows its button, and auto-skips
    /// when the user has asked for that kind of segment.
    /// </summary>
    private void UpdateSkipSegmentUi()
    {
        if (_disposed)
        {
            return;
        }

        if (_skipSegments.Count == 0 || !App.Settings.SkipSegmentsEnabled)
        {
            if (_activeSkipSegment is not null)
            {
                _activeSkipSegment = null;
                _skipSegmentDismissed = false;
            }

            RefreshSkipVisibility();
            return;
        }

        var current = _skipSegments.FirstOrDefault(segment =>
            segment.Contains(_positionMs) &&
            SkipSegmentRules.FindTarget(segment, _skipSegments, _lengthMs) is not null);

        if (!ReferenceEquals(current, _activeSkipSegment))
        {
            // Keep a dismissal while the same part of the title changes source,
            // e.g. an API outro replaced by a chapter outro.
            var keepDismissed = current is not null &&
                                _activeSkipSegment is not null &&
                                SkipSegmentRules.CategoryOf(current.Kind) ==
                                SkipSegmentRules.CategoryOf(_activeSkipSegment.Kind);

            _activeSkipSegment = current;
            if (!keepDismissed)
            {
                _skipSegmentDismissed = false;
            }

            if (current is not null)
            {
                _skipAutoHidden = false;
                RestartSkipHideTimer();
            }
        }

        ApplySkipButtonLabel();
        RefreshSkipVisibility();
        MaybeAutoSkip(current);
    }

    private void MaybeAutoSkip(SkipSegment? segment)
    {
        if (segment is null ||
            _disposed ||
            !_playing ||
            _draggingSeek ||
            _switching ||
            _skipSegmentDismissed ||
            !App.Settings.SkipSegmentsEnabled ||
            _autoSkippedSegments.Contains(segment) ||
            !IsAutoSkipEnabled(segment.Kind))
        {
            return;
        }

        if (SkipSegmentRules.FindTarget(segment, _skipSegments, _lengthMs) is not { } target)
        {
            return;
        }

        // The engine may still be opening the file, in which case there is no
        // transport to seek yet. Leave the button up for a later tick.
        _skipSegmentDismissed = true;
        if (!SkipTo(target.PositionMs))
        {
            _skipSegmentDismissed = false;
            RefreshSkipVisibility();
            return;
        }

        // Mark before the seek's position updates can arrive, so they cannot
        // start the same skip again.
        _autoSkippedSegments.Add(segment);
        ShowSkipHud(segment, target);
    }

    private static bool IsAutoSkipEnabled(SkipSegmentKind kind) => kind switch
    {
        SkipSegmentKind.Intro => App.Settings.AutoSkipIntro,
        SkipSegmentKind.Recap => App.Settings.AutoSkipRecap,
        SkipSegmentKind.Outro or SkipSegmentKind.MovieCredits => App.Settings.AutoSkipOutro,
        _ => false,
    };

    private void SkipSegment_Click(object sender, RoutedEventArgs e)
    {
        if (_activeSkipSegment is not { } segment ||
            SkipSegmentRules.FindTarget(segment, _skipSegments, _lengthMs) is not { } target)
        {
            return;
        }

        _skipSegmentDismissed = true;
        if (!SkipTo(target.PositionMs))
        {
            _skipSegmentDismissed = false;
            RefreshSkipVisibility();
            return;
        }

        _autoSkippedSegments.Add(segment);
        ShowSkipHud(segment, target);
    }

    /// <summary>
    /// Seeks to a segment's end. False when the engine cannot seek yet, so the
    /// caller does not count the segment as handled.
    /// </summary>
    private bool SkipTo(long targetMs)
    {
        if (!_engine.IsReady || !_engine.IsSeekable)
        {
            return false;
        }

        var duration = _lengthMs > 0 ? _lengthMs : _engine.DurationMs;
        var target = duration > 0
            ? Math.Clamp(targetMs, 0, Math.Max(0, duration - 1))
            : Math.Max(0, targetMs);

        LogSeek(_engine.PositionMs, target, "skip segment");
        _engine.PositionMs = target;
        _positionMs = target;
        RefreshSkipVisibility();
        ShowChrome();
        StartChromeTimer();
        return true;
    }

    /// <summary>
    /// Remembers that the viewer moved here on purpose, so auto-skip does not
    /// immediately undo a rewind into an intro they want to watch.
    /// </summary>
    private void MarkSkipSegmentsAtPosition(long positionMs)
    {
        foreach (var segment in _skipSegments)
        {
            if (segment.Contains(positionMs))
            {
                _autoSkippedSegments.Add(segment);
            }
        }
    }

    private void ApplySkipButtonLabel()
    {
        if (_activeSkipSegment is not { } segment)
        {
            return;
        }

        var goesToPostCredits = SkipSegmentRules
            .FindTarget(segment, _skipSegments, _lengthMs)?
            .GoesToPostCredits == true;

        var label = segment.Kind switch
        {
            SkipSegmentKind.Intro => "Skip intro",
            SkipSegmentKind.Recap => "Skip recap",
            SkipSegmentKind.MovieCredits => goesToPostCredits
                ? "Skip to post-credits"
                : "Skip credits",
            SkipSegmentKind.Outro => goesToPostCredits
                ? "Skip to post-credits"
                : "Skip outro",
            _ => "Skip",
        };

        SkipSegmentText.Text = label;
        AutomationProperties.SetName(SkipSegmentButton, label);
    }

    private void RefreshSkipVisibility()
    {
        var visible = _activeSkipSegment is not null &&
                      !_skipSegmentDismissed &&
                      (!_skipAutoHidden || !_chromeHidden);
        SkipSegmentPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RestartSkipHideTimer()
    {
        _skipHideTimer?.Stop();
        _skipHideTimer?.Start();
    }

    private void ShowSkipHud(SkipSegment segment, SkipTarget target)
    {
        SkipHudText.Text = target.GoesToPostCredits
            ? "Skipped to post-credits"
            : segment.Kind switch
            {
                SkipSegmentKind.Intro => "Skipped intro",
                SkipSegmentKind.Recap => "Skipped recap",
                SkipSegmentKind.MovieCredits => "Skipped credits",
                _ => "Skipped outro",
            };

        SkipHudPanel.Visibility = Visibility.Visible;
        _skipHudTimer?.Stop();
        _skipHudTimer?.Start();
    }

    private void ResetSkipState()
    {
        _skipCts?.Cancel();
        _skipCts?.Dispose();
        _skipCts = null;
        _apiSkipSegments = [];
        _chapterSkipSegments = [];
        _skipSegments = [];
        _autoSkippedSegments.Clear();
        _activeSkipSegment = null;
        _skipSegmentDismissed = false;
        _skipAutoHidden = false;
        _chaptersRead = false;
        _chapterProbeAttempts = 0;
        _lastChapterProbeUtc = default;
        _skipHideTimer?.Stop();
        _skipHudTimer?.Stop();
        SkipSegmentPanel.Visibility = Visibility.Collapsed;
        SkipHudPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>Writes the position at most every ten seconds while playing.</summary>
    private void TrackProgress()
    {
        if (_positionMs <= 0 || _lengthMs <= 0)
        {
            return;
        }

        if ((DateTime.UtcNow - _lastProgressSaveUtc).TotalSeconds < 10)
        {
            return;
        }

        PersistProgress(_positionMs, _lengthMs);
    }

    /// <summary>
    /// Saves to the local watch history. Nothing leaves the machine, and a
    /// failure here never interrupts playback.
    /// </summary>
    private async void PersistProgress(long positionMs, long durationMs, bool completed = false)
    {
        if (ViewModel.Request is not { } request || IsLive(request))
        {
            return;
        }

        if (!completed && (durationMs <= 0 || positionMs < WatchProgressEntry.MinimumPositionMs))
        {
            return;
        }

        _lastProgressSaveUtc = DateTime.UtcNow;
        var seriesMeta = _seriesMeta;

        try
        {
            await App.WatchProgress.SaveAsync(
                request,
                positionMs,
                durationMs,
                completed,
                ToSourceInfo(_currentSource));

            // A Continue watching card carries only a stub meta, so the
            // fetched series metadata is the only place the following episode
            // is known. Keep the rail on it as soon as this one finishes.
            var finished = completed ||
                           (durationMs > 0 &&
                            positionMs >= durationMs * WatchProgressEntry.CompletedFraction);
            if (finished && IsEpisodic(request) && seriesMeta is not null)
            {
                await App.WatchProgress.ReconcileNextUpAfterAsync(
                    seriesMeta,
                    request.Season,
                    request.Episode);
            }
        }
        catch
        {
            // History is best effort.
        }
    }

    /// <summary>
    /// Sends a real-time playback event to every connected scrobbler. The
    /// engine coalesces and rate-limits the calls; playback never waits.
    /// </summary>
    private void ReportScrobble(PlaybackSignal signal)
    {
        if (_disposed || ViewModel.Request is not { } request || IsLive(request))
        {
            return;
        }

        var imdbId = WatchProgressEntry.DeriveImdbId(request.Meta.Id)
            ?? SyncKey.ImdbFrom(request.VideoId);

        if (string.IsNullOrWhiteSpace(imdbId))
        {
            return;
        }

        var duration = _lengthMs > 0 ? _lengthMs : _engine.DurationMs;
        var position = _positionMs > 0 ? _positionMs : _engine.PositionMs;

        if (duration <= 0 &&
            signal is PlaybackSignal.Paused or PlaybackSignal.Stopped or PlaybackSignal.Completed)
        {
            return;
        }

        var progress = duration > 0
            ? Math.Clamp(position * 100.0 / duration, 0, 100)
            : 0;

        var isSeries = request.Season > 0 && request.Episode > 0;

        App.Sync.ReportPlayback(
            signal,
            new PlaybackSnapshot(
                imdbId,
                isSeries ? SyncMediaKind.Series : SyncMediaKind.Movie,
                isSeries ? request.Season : null,
                isSeries ? request.Episode : null,
                progress,
                request.Title,
                request.Meta.Poster,
                request.Type,
                request.EpisodeTitle));
    }

    private static PlaybackSourceInfo? ToSourceInfo(PlaybackSource? source) =>
        source is null
            ? null
            : new PlaybackSourceInfo(
                source.Url,
                source.AddonName,
                source.AddonUrl,
                source.QualityLabel,
                source.Headers);

    private void HandleBuffering(float cache)
    {
        if (_ended || _errorVisible)
        {
            return;
        }

        if (cache is > 0 and < 100 && _playing)
        {
            if (!_bufferingLogged)
            {
                _bufferingLogged = true;
                PlayerLog.Write($"buffering reported at {cache:0}%");
            }

            _bufferText = $"Buffering… {cache:0}%";
            if (BufferPanel.Visibility == Visibility.Visible)
            {
                BufferText.Text = _bufferText;
            }
        }
        else if (cache >= 100)
        {
            if (_bufferingLogged)
            {
                _bufferingLogged = false;
                PlayerLog.Write($"buffering reached 100% after {_seekWatch.ElapsedMilliseconds}ms");
            }
        }
    }

    /// <summary>
    /// Shows the buffering overlay only while the playhead is genuinely stuck,
    /// and takes it down the moment frames move again. This is the only honest
    /// stall signal the player has: engines report "Playing" over a frozen
    /// picture, and partial buffering over playback that is fine.
    /// </summary>
    private void CheckStall()
    {
        if (_disposed || !_playing || _ended || _errorVisible || _draggingSeek || !_engine.IsReady)
        {
            return;
        }

        var position = Math.Max(0, _engine.PositionMs);
        if (position != _advancePositionMs)
        {
            _advancePositionMs = position;
            _advanceUtc = DateTime.UtcNow;
        }

        // Draining the last frames is not a stall, whatever the clock says.
        var length = _engine.DurationMs;
        var draining = length > 0 && position >= length - EndOfTitleGraceMs;
        var stalled = !draining && DateTime.UtcNow - _advanceUtc > StallThreshold;

        if (stalled && !_stallOverlayVisible)
        {
            _stallOverlayVisible = true;
            PlayerLog.Write($"stall at {position}ms, overlay shown");
            ShowBuffer(_bufferText);
        }
        else if (!stalled && _stallOverlayVisible)
        {
            _stallOverlayVisible = false;
            PlayerLog.Write($"stall over at {position}ms after {_seekWatch.ElapsedMilliseconds}ms");
            HideBuffer();
            UpdatePlayPauseUi();
        }
    }

    /// <summary>Restarts stall detection, so a deliberate seek is not a stall.</summary>
    private void ResetStallClock(long position)
    {
        _advancePositionMs = position;
        _advanceUtc = DateTime.UtcNow;
        _stallOverlayVisible = false;
    }

    // ---------------------------------------------------------------- UI actions

    private void PlayPause_Click(object sender, RoutedEventArgs e) => TogglePlayPause();

    private void InputLayer_Tapped(object sender, TappedRoutedEventArgs e)
    {
        _engine.FocusSurface(FocusState.Pointer);

        if (_lyricSyncOpen)
        {
            // The lyric panel is the only thing taking input while it is open.
            return;
        }

        if (_sourcesFlyoutOpen)
        {
            CloseSources();
            return;
        }

        if (_chromeHidden)
        {
            ShowChrome();
            return;
        }

        TogglePlayPause();
    }

    private void TogglePlayPause()
    {
        if (!_engine.IsReady)
        {
            return;
        }

        // Nothing chosen and nothing starting: the play button is the way into
        // the picker, which is otherwise only reachable from the transport bar.
        if (_currentSource is null && _pendingSource is null && !_errorVisible &&
            ViewModel.Sources.Count > 0)
        {
            OpenSources();
            return;
        }

        if (_ended)
        {
            if (_currentSource is not null)
            {
                PlaySource(_currentSource);
            }

            return;
        }

        // Pause is an explicit request, not a toggle: the engine's IsPlaying
        // answer only catches up after the command has travelled to the input
        // thread, so choosing between Pause and Play from that answer can flip
        // the wrong way. The transport shows what was asked for until the
        // engine confirms it.
        var requestPause = ShownPlaying;

        _playingIntentTimer?.Stop();
        _playPauseWatch.Restart();

        if (requestPause)
        {
            // The pause command goes first: it is the one the user is waiting to
            // see, and the mute only has to beat the queue draining, which takes
            // hundreds of milliseconds.
            _engine.SetPaused(true);
            if (_engine.CutsAudioOnPause)
            {
                SilencePausedOutput();
            }
        }
        else
        {
            // Resume first, then flush: libvlc turns the audio it had queued when
            // the pause started into a debt and repays it as 0.2-0.8 s of silence
            // on resume, and the only public flush in libvlc 3 is a seek. The
            // seek has to come after Play — seeking while paused makes VLC's
            // input layer read while paused, which it reports as
            // "prefetch: reading while paused (buggy demux?)" and which froze
            // the playhead for 8 s in the log.
            var frozen = _engine.PositionMs;
            _engine.SetPaused(false);

            // Lift the session mute with the resume command instead of waiting
            // for the engine's Playing event; otherwise the picture moves while
            // the audio remains silent for that round-trip.
            RestorePausedOutput();
            ResyncAfterResume(frozen);
        }

        _playingIntent = !requestPause;
        _playingIntentTimer?.Start();
        PlayerLog.Write(
            $"{(requestPause ? "pause" : "play")} requested at {_positionMs}ms " +
            $"(state {_engine.State}, isPlaying {_engine.IsPlaying}, muted {_pauseMuted})");

        UpdatePlayPauseUi();
        ShowChrome();
        StartChromeTimer();
    }

    /// <summary>
    /// Flushes the audio right after a resume so the sound comes back with the
    /// picture instead of a second later.
    ///
    /// libvlc keeps the audio it had queued when the pause started as a debt: on
    /// resume the next block is scheduled that far in the future and
    /// <c>aout_DecSynchronize()</c> fills the hole with silence. The log measures
    /// the hole at 0.2-0.8 s, and it matches the queued depth exactly
    /// (`playback way too early (-NNNNNN): playing silence`). The only flush
    /// libvlc 3 exposes is a seek, and it has to run while playing: a seek issued
    /// while paused leaves the demuxer reading during the pause, which VLC calls
    /// "reading while paused (buggy demux?)" and which stalled the playhead for
    /// 8 s.
    ///
    /// Worth it only where the bytes are already on disk: the local read-ahead
    /// cache answers a seek in hundreds of milliseconds, while a direct HTTP or
    /// HLS source would fetch and stall for longer than the silence it saves. The
    /// seek is to the position captured before Play, so the picture picks up from
    /// the frozen frame.
    ///
    /// This is a libVLC fix, and the <c>_streamCache</c> test says so as well:
    /// the proxy is only attached to a backend that needs it, and mpv (which
    /// keeps its own audio in step and never sets that field) is unaffected.
    /// </summary>
    private void ResyncAfterResume(long frozen)
    {
        if (!_engine.IsSeekable || _streamCache is null)
        {
            return;
        }

        if (frozen <= 0)
        {
            return;
        }

        // A pending first-play resume seek flushes the output on its own, and two
        // seeks racing for the same playhead is how a stutter starts.
        if (_resumeMs > 0)
        {
            return;
        }

        // The last seconds of a title never advance the playhead by design; a
        // seek there lands in the drain rather than at a clean position.
        if (_lengthMs > 0 && frozen >= _lengthMs - EndOfTitleGraceMs)
        {
            return;
        }

        LogSeek(frozen, frozen, "resume");
        _engine.PositionMs = frozen;
    }

    private void Back10_Click(object sender, RoutedEventArgs e) => SeekRelative(-10_000);

    private void Forward10_Click(object sender, RoutedEventArgs e) => SeekRelative(10_000);

    private void SeekRelative(long deltaMs)
    {
        if (!_engine.IsReady || _engine.DurationMs <= 0 || !_engine.IsSeekable)
        {
            return;
        }

        var target = Math.Clamp(_engine.PositionMs + deltaMs, 0, _engine.DurationMs);
        MarkSkipSegmentsAtPosition(target);
        LogSeek(_engine.PositionMs, target, "skip");
        _engine.PositionMs = target;
        ShowChrome();
        StartChromeTimer();
    }

    /// <summary>
    /// Records a seek and restarts the clock the buffering log reports against,
    /// so the log says how long the engine actually stalled, not just that it
    /// did.
    /// </summary>
    private void LogSeek(long from, long to, string origin)
    {
        PlayerLog.Write(
            $"seek {origin} {from} -> {to} (len {_engine.DurationMs}, " +
            $"seekable {_engine.IsSeekable}, state {_engine.State})");
        _seekWatch.Restart();
        _bufferingLogged = false;
        ResetStallClock(to);
    }

    private void SeekSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressSeek)
        {
            return;
        }

        UpdateTimeText((long)e.NewValue, _engine.DurationMs);

        if (!_draggingSeek && _engine.IsSeekable)
        {
            MarkSkipSegmentsAtPosition((long)e.NewValue);
            _engine.PositionMs = (long)e.NewValue;
        }
    }

    private void SeekSlider_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _draggingSeek = true;
        ShowChrome();
        _chromeTimer.Stop();
    }

    private void SeekSlider_PointerReleased(object sender, PointerRoutedEventArgs e) => EndSeekDrag();

    private void SeekSlider_PointerCaptureLost(object sender, PointerRoutedEventArgs e) => EndSeekDrag();

    private void EndSeekDrag()
    {
        if (!_draggingSeek)
        {
            return;
        }

        _draggingSeek = false;
        if (_engine.IsSeekable)
        {
            MarkSkipSegmentsAtPosition((long)SeekSlider.Value);
            LogSeek(_engine.PositionMs, (long)SeekSlider.Value, "scrub");
            _engine.PositionMs = (long)SeekSlider.Value;
        }

        StartChromeTimer();
    }

    private void VolumeSlider_ValueChanged(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_suppressVolume || !_engine.IsReady)
        {
            return;
        }

        var volume = (int)Math.Round(e.NewValue);
        _engine.Volume = volume;

        if (volume > 0)
        {
            _lastVolume = volume;

            // A drag while paused must not undo the mute that is cutting the
            // audio libvlc already queued; the resume lifts it.
            if (_engine.IsMuted && !_pauseMuted)
            {
                _engine.SetMuted(false);
            }
        }

        UpdateVolumeUi();
    }

    private void Mute_Click(object sender, RoutedEventArgs e) => ToggleMute();

    private void ToggleMute()
    {
        if (!_engine.IsReady)
        {
            return;
        }

        // The user owns the mute state from here on. Anything this page muted
        // for a pause is lifted first, so the toggle acts on the state the user
        // can see.
        RestorePausedOutput();

        if (_engine.IsMuted || _engine.Volume == 0)
        {
            _engine.SetMuted(false);
            if (_engine.Volume == 0)
            {
                _engine.Volume = _lastVolume is > 0 and <= 100 ? _lastVolume : 80;
            }

            _suppressVolume = true;
            VolumeSlider.Value = _engine.Volume;
            _suppressVolume = false;
        }
        else
        {
            _lastVolume = _engine.Volume;
            _engine.SetMuted(true);
        }

        UpdateVolumeUi();
        ShowChrome();
        StartChromeTimer();
    }

    private void Speed_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuFlyoutItem { Tag: string tag } ||
            !float.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out var rate) ||
            !_engine.IsReady)
        {
            return;
        }

        _engine.SetRate(rate);
        SpeedButton.Content = $"{rate:0.##}×";
    }

    private void FullScreen_Click(object sender, RoutedEventArgs e) => ToggleFullscreen();

    private void Back_Click(object sender, RoutedEventArgs e) => _ = LeavePlayerAsync();

    /// <summary>
    /// The player can be reached without the details page (resume, up next,
    /// deep link), so a missing or broken addon still has a way forward.
    /// </summary>
    private async void ManageAddons_Click(object sender, RoutedEventArgs e)
    {
        await LeaveAsync();
        Frame.Navigate(typeof(SettingsPage));
    }

    private async Task LeavePlayerAsync()
    {
        if (!Frame.CanGoBack)
        {
            return;
        }

        await LeaveAsync();
        GoBack();
    }

    private void GoBack()
    {
        if (_navigatingBack || !Frame.CanGoBack)
        {
            return;
        }

        _navigatingBack = true;
        Frame.GoBack();
    }

    // --------------------------------------------------------------- chrome state

    /// <summary>
    /// The full start-up overlay: artwork, logo, spinner and status. Every path
    /// that starts work on a stream goes through here, because the picker leaves
    /// the same overlay up without its spinner.
    /// </summary>
    private void ShowLoadingOverlay(string? status = null)
    {
        if (status is not null)
        {
            ViewModel.StatusText = status;
        }

        LoadingRing.Visibility = Visibility.Visible;
        LoadingOverlay.Visibility = Visibility.Visible;
        PickerBackdrop.Visibility = Visibility.Collapsed;
    }

    /// <summary>Takes the start-up artwork down once frames are on screen.</summary>
    private void HideLoadingOverlay()
    {
        LoadingOverlay.Visibility = Visibility.Collapsed;
        PickerBackdrop.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// Artwork without the spinner, for the moment before a source is chosen:
    /// the picker then hangs over the poster rather than over a black surface,
    /// and nothing on screen claims that work is in flight.
    /// </summary>
    private void ShowPickerBackdrop()
    {
        LoadingOverlay.Visibility = Visibility.Collapsed;
        PickerBackdrop.Visibility = Visibility.Visible;
    }

    // ------------------------------------------------------------- pause details

    private void ScheduleInfoCard()
    {
        _infoTimer.Stop();

        if (_infoSuppressed || InfoPanel.Visibility == Visibility.Visible)
        {
            return;
        }

        _infoTimer.Start();
    }

    private void ShowInfoCard()
    {
        if (_disposed ||
            InfoPanel.Visibility == Visibility.Visible ||
            ViewModel.Request is null ||
            _errorVisible ||
            _ended ||
            LoadingOverlay.Visibility == Visibility.Visible ||
            PickerBackdrop.Visibility == Visibility.Visible)
        {
            return;
        }

        NowPlayingTitle.Visibility = Visibility.Collapsed;
        InfoPanel.Visibility = Visibility.Visible;

        if (_infoIn is null || !_uiSettings.AnimationsEnabled)
        {
            _infoIn?.Stop();
            InfoPanel.Opacity = 1;

            if (InfoPanel.RenderTransform is CompositeTransform still)
            {
                still.TranslateY = 0;
            }

            return;
        }

        _infoIn.Begin();
    }

    private void HideInfoCard()
    {
        _infoTimer.Stop();
        NowPlayingTitle.Visibility = Visibility.Visible;

        if (InfoPanel.Visibility != Visibility.Visible)
        {
            return;
        }

        _infoIn?.Stop();
        InfoPanel.Visibility = Visibility.Collapsed;
        InfoPanel.Opacity = 0;

        if (InfoPanel.RenderTransform is CompositeTransform transform)
        {
            transform.TranslateY = 12;
        }
    }

    private void ResetInfoCard()
    {
        _infoPinned = false;
        _infoSuppressed = false;
        HideInfoCard();
    }

    /// <summary>
    /// "I" toggles the details card independently of pausing, like a media
    /// info key. Dismissing it while paused keeps it down until the next pause.
    /// </summary>
    private void ToggleInfoCard()
    {
        if (InfoPanel.Visibility == Visibility.Visible)
        {
            _infoSuppressed = true;
            _infoPinned = false;
            HideInfoCard();

            if (_playing)
            {
                StartChromeTimer();
            }

            return;
        }

        _infoSuppressed = false;
        ShowInfoCard();

        if (_playing && InfoPanel.Visibility == Visibility.Visible)
        {
            // Auto-hide would take the details down with the chrome.
            _infoPinned = true;
            ShowChrome();
            _chromeTimer.Stop();
        }
    }

    private void InfoAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_sourcesFlyoutOpen || _subtitlesFlyoutOpen || _episodesFlyoutOpen)
        {
            return;
        }

        ToggleInfoCard();
        args.Handled = true;
    }

    private void Info_Click(object sender, RoutedEventArgs e) => ToggleInfoCard();

    private void ShowChrome()
    {
        if (_disposed || _lyricSyncOpen)
        {
            return;
        }

        var wasHidden = _chromeHidden;
        _chromeHidden = false;
        Chrome.Visibility = Visibility.Visible;
        Chrome.Opacity = 1;
        Chrome.IsHitTestVisible = true;

        if (wasHidden)
        {
            RefreshSubtitleLift();
        }

        RefreshSkipVisibility();
    }

    private void HideChrome()
    {
        if (!_playing || _sourcesFlyoutOpen || _subtitlesFlyoutOpen || _episodesFlyoutOpen ||
            _errorVisible || _ended || _draggingSeek || _infoPinned)
        {
            return;
        }

        if (_keyboardActive &&
            FocusManager.GetFocusedElement(XamlRoot) is DependencyObject focused &&
            IsDescendantOf(focused, Chrome))
        {
            StartChromeTimer();
            return;
        }

        _chromeHidden = true;
        Chrome.Opacity = 0;
        Chrome.IsHitTestVisible = false;
        RefreshSubtitleLift();
        RefreshSkipVisibility();
    }

    /// <summary>
    /// VLC draws subtitles itself, at the bottom of the picture. While the chrome
    /// is showing they move up by whatever the control bar covers, measured from
    /// the bottom of the video rather than the window, so a letterboxed film is
    /// not lifted twice.
    /// </summary>
    private void RefreshSubtitleLift()
    {
        if (_disposed || !_engine.IsReady)
        {
            return;
        }

        var margin = _chromeHidden ? 0 : SubtitleLiftPixels();
        if (margin == _appliedSubtitleLift)
        {
            return;
        }

        _appliedSubtitleLift = margin;
        _engine.SetSubtitleLift(margin);
    }

    private int SubtitleLiftPixels()
    {
        var scale = XamlRoot?.RasterizationScale ?? 1.0;
        var panelHeight = Root.ActualHeight;
        if (panelHeight <= 0)
        {
            return 0;
        }

        var covered = Math.Max(0, panelHeight - ControlBarTop()) * scale;

        // VLC draws subtitles at the bottom of the picture, so a letterboxed
        // film already keeps them clear of the bar. mpv measures its margin
        // from the bottom of the surface, so it needs the full bar height.
        var letterbox = _engine.SubtitlesArePictureRelative
            ? LetterboxHeight(panelHeight, scale)
            : 0;

        var intrusion = covered - letterbox;
        return intrusion <= 0
            ? 0
            : (int)Math.Round(intrusion + (SubtitleLiftGapDip * scale));
    }

    /// <summary>Top of the transport bar in the page's coordinate space.</summary>
    private double ControlBarTop()
    {
        try
        {
            return SeekSlider.TransformToVisual(Root).TransformPoint(new Point(0, 0)).Y;
        }
        catch
        {
            // The bar is not in the visual tree yet.
            return Root.ActualHeight;
        }
    }

    /// <summary>
    /// The dead space between the bottom of the window and the bottom of the
    /// picture. VLC fits the video inside the surface, so a wide film already
    /// leaves its subtitles above the bar; that gap needs no lift of its own.
    /// </summary>
    private double LetterboxHeight(double panelHeightDip, double scale)
    {
        if (!_engine.TryGetVideoSize(out var videoWidth, out var videoHeight) ||
            videoWidth == 0 ||
            videoHeight == 0)
        {
            return 0;
        }

        var panelWidth = Root.ActualWidth * scale;
        var panelHeight = panelHeightDip * scale;
        var fit = Math.Min(panelWidth / videoWidth, panelHeight / videoHeight);
        return Math.Max(0, (panelHeight - (videoHeight * fit)) / 2);
    }

    private void Root_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!_chromeHidden)
        {
            RefreshSubtitleLift();
        }
    }

    private void StartChromeTimer()
    {
        if (_chromeHidden || !_playing || _sourcesFlyoutOpen || _subtitlesFlyoutOpen ||
            _episodesFlyoutOpen || _errorVisible || _infoPinned)
        {
            return;
        }

        _chromeTimer.Stop();
        _chromeTimer.Start();
    }

    private void InputLayer_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _keyboardActive = false;
        if (_sourcesFlyoutOpen || _episodesFlyoutOpen || _errorVisible)
        {
            return;
        }

        ShowChrome();
        StartChromeTimer();
    }

    private void Root_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        _keyboardActive = false;
        if (_sourcesFlyoutOpen || _episodesFlyoutOpen || _errorVisible)
        {
            return;
        }

        ShowChrome();
        StartChromeTimer();
    }

    private void Root_PointerPressed(object sender, PointerRoutedEventArgs e)
    {
        _keyboardActive = false;
    }

    /// <summary>
    /// The mouse wheel over the video changes the volume, like most players.
    /// Panels that scroll keep the wheel for themselves.
    /// </summary>
    private void Root_PointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        if (_sourcesFlyoutOpen || _subtitlesFlyoutOpen || _episodesFlyoutOpen || _errorVisible)
        {
            return;
        }

        var properties = e.GetCurrentPoint(Root).Properties;
        if (properties.IsHorizontalMouseWheel || properties.MouseWheelDelta == 0)
        {
            return;
        }

        // One detent (120) is 5 points; touchpad wheels move in smaller steps.
        var step = WheelVolumeStep * (properties.MouseWheelDelta / 120.0);
        var target = Math.Clamp(
            VolumeSlider.Value + step,
            VolumeSlider.Minimum,
            VolumeSlider.Maximum);

        if (Math.Abs(target - VolumeSlider.Value) > 0.01)
        {
            VolumeSlider.Value = target;
            ShowChrome();
            StartChromeTimer();
        }

        e.Handled = true;
    }

    private void Root_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_lyricSyncOpen)
        {
            return;
        }

        _keyboardActive = true;
        ShowChrome();
        StartChromeTimer();
    }

    /// <summary>
    /// Player-wide media shortcuts. PreviewKeyDown runs before the focused
    /// control, so Space doesn't activate the focused button and arrows don't
    /// move focus. The volume slider keeps its normal arrow behaviour.
    /// </summary>
    private void Root_PreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (_lyricSyncOpen)
        {
            HandleLyricSyncKey(e);
            return;
        }

        if (_sourcesFlyoutOpen || _subtitlesFlyoutOpen || _episodesFlyoutOpen || _channelsFlyoutOpen)
        {
            return;
        }

        var focused = FocusManager.GetFocusedElement(XamlRoot);
        var volumeFocused = ReferenceEquals(focused, VolumeSlider);

        switch (e.Key)
        {
            case VirtualKey.Space:
                if (e.KeyStatus.WasKeyDown)
                {
                    e.Handled = true;
                    break;
                }

                TogglePlayPause();
                e.Handled = true;
                break;

            case VirtualKey.Up:
                if (ViewModel.CanBrowseChannels)
                {
                    StepLiveChannel(-1);
                    e.Handled = true;
                }

                break;

            case VirtualKey.Down:
                if (ViewModel.CanBrowseChannels)
                {
                    StepLiveChannel(1);
                    e.Handled = true;
                }

                break;

            case VirtualKey.Left:
                if (volumeFocused || IsLive(ViewModel.Request))
                {
                    return;
                }

                SeekRelative(-10_000);
                e.Handled = true;
                break;

            case VirtualKey.Right:
                if (volumeFocused || IsLive(ViewModel.Request))
                {
                    return;
                }

                SeekRelative(10_000);
                e.Handled = true;
                break;

            // OEM brackets: nudge subtitle timing while watching. Repeated key
            // events are welcome here, so they are not filtered like Space.
            case (VirtualKey)0xDB: // [
                if (HasActiveSubtitle)
                {
                    AdjustSubtitleDelay(-SubtitleDelayStepMs);
                    e.Handled = true;
                }

                break;

            case (VirtualKey)0xDD: // ]
                if (HasActiveSubtitle)
                {
                    AdjustSubtitleDelay(SubtitleDelayStepMs);
                    e.Handled = true;
                }

                break;
        }
    }

    private static bool IsDescendantOf(DependencyObject element, DependencyObject ancestor)
    {
        var current = element;
        while (current is not null)
        {
            if (ReferenceEquals(current, ancestor))
            {
                return true;
            }

            current = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(current);
        }

        return false;
    }

    // -------------------------------------------------------------- source picker

    private void ViewModel_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PlayerViewModel.SourceTabs) or nameof(PlayerViewModel.SelectedSourceTab))
        {
            SyncSourceTabs();
        }
    }

    /// <summary>
    /// SelectorBar has no ItemsSource, so its items follow the view model by
    /// hand. Rebuilding the bar on every notification also survives addon
    /// answers that arrive one by one while the flyout is open.
    /// </summary>
    private void SyncSourceTabs()
    {
        _syncingSourceTabs = true;
        try
        {
            SourceTabBar.Items.Clear();

            foreach (var tab in ViewModel.SourceTabs)
            {
                SourceTabBar.Items.Add(new SelectorBarItem
                {
                    Text = tab.Title,
                    Tag = tab,
                });
            }

            SourceTabBar.SelectedItem =
                SourceTabBar.Items.FirstOrDefault(item => ReferenceEquals(item.Tag, ViewModel.SelectedSourceTab))
                ?? SourceTabBar.Items.FirstOrDefault();
        }
        finally
        {
            _syncingSourceTabs = false;
        }
    }

    private void SourceTabBar_SelectionChanged(SelectorBar sender, SelectorBarSelectionChangedEventArgs args)
    {
        if (_syncingSourceTabs)
        {
            return;
        }

        if (sender.SelectedItem?.Tag is SourceTab tab)
        {
            ViewModel.SelectedSourceTab = tab;

            // A shorter list keeps the old offset otherwise, opening the new
            // tab halfway down.
            VisualTreeHelpers.FindDescendant<ScrollViewer>(SourceList)?.ChangeView(null, 0, null, true);
        }
    }

    /// <summary>
    /// Opens the native flyout anchored to the transport-bar source button. It
    /// light dismisses, closes on Escape and moves focus into the list by itself,
    /// and the video keeps playing behind it while the user compares streams.
    /// </summary>
    private void OpenSources()
    {
        if (ViewModel.Sources.Count == 0)
        {
            return;
        }

        if (SourcesFlyout.IsOpen)
        {
            return;
        }

        if (!IsLoaded)
        {
            _sourcesFlyoutPending = true;
            return;
        }

        // The flyout is anchored to the button, so the chrome must not fade out
        // from under its anchor while the picker is up.
        _chromeTimer.Stop();
        ShowChrome();
        SourcesFlyout.ShowAt(SourcesButton);
    }

    private void SourcesFlyout_Opened(object? sender, object e)
    {
        _sourcesFlyoutOpen = true;
        _chromeTimer.Stop();
        ShowChrome();

        // The tab bar is rebuilt by hand, and the previous session may have left
        // a scroll offset behind. Do both before the list is focused.
        SyncSourceTabs();
        VisualTreeHelpers.FindDescendant<ScrollViewer>(SourceList)?.ChangeView(null, 0, null, true);
    }

    private void SourcesFlyout_Closed(object? sender, object e)
    {
        _sourcesFlyoutOpen = false;
        ShowChrome();
        if (_playing)
        {
            StartChromeTimer();
        }
    }

    /// <summary>Closes the picker if the flyout didn't get the message itself.</summary>
    private void CloseSources()
    {
        if (SourcesFlyout.IsOpen)
        {
            SourcesFlyout.Hide();
        }
    }

    private void SourceList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PlaybackSource source)
        {
            return;
        }

        SourcesFlyout.Hide();

        if (_currentSource?.Url.Equals(source.Url, StringComparison.OrdinalIgnoreCase) == true &&
            !_errorVisible)
        {
            return;
        }

        PlaySource(source);
    }

    // ---------------------------------------------------------------- episodes

    private void OpenEpisodes_Click(object sender, RoutedEventArgs e) =>
        OpenEpisodes(sender as FrameworkElement);

    private void CloseEpisodes_Click(object sender, RoutedEventArgs e) => EpisodesFlyout.Hide();

    /// <summary>
    /// Opens the native flyout anchored to the Episodes button. It light
    /// dismisses, keeps focus inside the list and closes on Escape by itself;
    /// the chrome timer is paused so the controls don't disappear underneath it.
    /// </summary>
    private void OpenEpisodes(FrameworkElement? anchor = null)
    {
        if (!ViewModel.CanBrowseEpisodes || EpisodesFlyout.IsOpen)
        {
            return;
        }

        _chromeTimer.Stop();
        EpisodesFlyout.ShowAt(anchor ?? EpisodesButton);
    }

    private void EpisodesFlyout_Opened(object? sender, object e)
    {
        _episodesFlyoutOpen = true;
        _chromeTimer.Stop();
        ShowChrome();
        EpisodeList.Focus(FocusState.Programmatic);
    }

    private void EpisodesFlyout_Closed(object? sender, object e)
    {
        _episodesFlyoutOpen = false;
        ShowChrome();
        if (_playing)
        {
            StartChromeTimer();
        }
    }

    private void EpisodeList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not PlayerEpisode episode)
        {
            return;
        }

        EpisodesFlyout.Hide();

        if (ViewModel.Request is { } current &&
            current.Season == episode.Season &&
            current.Episode == episode.EpisodeNumber &&
            !_errorVisible)
        {
            return;
        }

        _ = PlayEpisodeAsync(episode.Video);
    }

    private void EpisodesAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.CanBrowseEpisodes ||
            _sourcesFlyoutOpen ||
            _subtitlesFlyoutOpen ||
            _channelsFlyoutOpen ||
            EpisodesFlyout.IsOpen)
        {
            return;
        }

        OpenEpisodes();
        args.Handled = true;
    }

    // ------------------------------------------------------------- live channels

    private PlaybackSource? SelectLiveAutoplaySource()
    {
        var untried = ViewModel.Sources
            .Where(source => !_liveTriedUrls.Contains(source.Url))
            .ToList();

        if (untried.Count == 0)
        {
            return null;
        }

        var preferred = App.Settings.PreferredQuality;
        if (!string.IsNullOrWhiteSpace(preferred))
        {
            var match = untried.FirstOrDefault(source =>
                source.QualityLabel.Equals(preferred, StringComparison.OrdinalIgnoreCase));
            if (match is not null)
            {
                return match;
            }
        }

        return untried[0];
    }

    /// <summary>
    /// Automatically tries the next untried source for a Live TV addon channel
    /// when the current source fails or times out, waiting briefly if slower
    /// addons are still returning sources.
    /// </summary>
    private async Task TryNextLiveSourceAsync()
    {
        if (_disposed || !IsLiveAddon(ViewModel.Request))
        {
            return;
        }

        var version = _liveChannelSwitchVersion;
        _liveSourceWatchdog?.Stop();

        if (_currentSource is not null)
        {
            _liveTriedUrls.Add(_currentSource.Url);
        }

        _switching = true;
        _engine.Stop();
        _currentSource = null;
        ClearPlayingIntent();
        _playing = false;
        SyncWakeLock();

        var next = SelectLiveAutoplaySource();

        if (next is null && ViewModel.IsDiscovering && _sourceCts is { IsCancellationRequested: false } cts)
        {
            ShowLoadingOverlay("Trying another source…");
            try
            {
                await ViewModel.WaitForSourcesAsync(cts.Token);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
            }

            if (_disposed || version != _liveChannelSwitchVersion)
            {
                return;
            }

            next = SelectLiveAutoplaySource();
        }

        if (_disposed || version != _liveChannelSwitchVersion)
        {
            return;
        }

        if (next is not null)
        {
            var attemptNumber = _liveTriedUrls.Count + 1;
            var total = Math.Max(attemptNumber, ViewModel.Sources.Count);
            ShowLoadingOverlay($"Trying source {attemptNumber} of {total}…");
            PlaySource(next);
            return;
        }

        ShowPlaybackError(
            "Couldn't play this channel from any available source.",
            canSwitch: ViewModel.Sources.Count > 1);
    }

    private void StepLiveChannel(int delta)
    {
        var count = ViewModel.AllLiveChannels.Count;
        if (count <= 1)
        {
            return;
        }

        var current = ViewModel.CurrentLiveChannelIndex;
        var next = current < 0
            ? 0
            : ((current + delta) % count + count) % count;

        _ = SwitchLiveChannelAsync(next);
    }

    private async Task SwitchLiveChannelAsync(int targetIndex)
    {
        if (_disposed ||
            targetIndex < 0 ||
            targetIndex >= ViewModel.AllLiveChannels.Count)
        {
            return;
        }

        if (targetIndex == ViewModel.CurrentLiveChannelIndex && !_errorVisible)
        {
            return;
        }

        var version = ++_liveChannelSwitchVersion;
        var channel = ViewModel.AllLiveChannels[targetIndex];
        var request = PlaybackRequest.ForLiveChannel(
            channel,
            ViewModel.AllLiveChannels,
            targetIndex,
            ViewModel.ChannelListTitle);

        _sourceCts?.Cancel();
        _liveSourceWatchdog?.Stop();
        _liveTriedUrls.Clear();
        _liveEverPlayed = false;

        PrepareChannelSwitch();

        ViewModel.Request = request;
        ViewModel.MarkCurrentChannel(targetIndex);
        ShowChannelHud(channel);

        await LoadSourcesAsync(request, autoStart: true);
        if (_disposed || version != _liveChannelSwitchVersion)
        {
            return;
        }
    }

    private void PrepareChannelSwitch()
    {
        _cachedAttempt = null;
        _cachedWatchdog?.Stop();
        _sourceDiscovery = null;
        _switching = true;
        _engine.Stop();
        _currentSource = null;

        var staleCache = _streamCache;
        _streamCache = null;
        if (staleCache is not null)
        {
            _ = staleCache.DisposeAsync().AsTask();
        }

        ClearPlayingIntent();
        _playing = false;
        SyncWakeLock();
        _ended = false;
        _errorVisible = false;
        _positionMs = 0;
        _lengthMs = 0;
        _resumeMs = 0;
        _resumeFromHistoryMs = 0;

        _selectedEmbeddedTrackId = -1;
        _selectedEmbeddedName = null;
        _selectedEmbeddedCode = null;
        ViewModel.SetEmbeddedSubtitles([]);

        if (ChannelsFlyout.IsOpen)
        {
            ChannelsFlyout.Hide();
        }

        if (_sourcesFlyoutOpen)
        {
            CloseSources();
        }

        if (SubtitlesFlyout.IsOpen)
        {
            SubtitlesFlyout.Hide();
        }

        EndedText.Visibility = Visibility.Collapsed;
        ErrorPanel.Visibility = Visibility.Collapsed;
        HideBuffer();
        ShowLoadingOverlay("Tuning channel…");
        UpdatePlayPauseUi();
        ShowChrome();
    }

    private void ShowChannelHud(LiveChannelItem channel)
    {
        ChannelHudNumber.Text = channel.HasChannelNumber
            ? channel.ChannelNumberText
            : "LIVE";
        ChannelHudTitle.Text = channel.Name;
        var subtitle = channel.PlayerSubtitle;
        ChannelHudSubtitle.Text = subtitle;
        ChannelHudSubtitle.Visibility = string.IsNullOrWhiteSpace(subtitle)
            ? Visibility.Collapsed
            : Visibility.Visible;

        ChannelHudPanel.Visibility = Visibility.Visible;
        _channelHudTimer?.Stop();
        _channelHudTimer?.Start();
    }

    private void PrevChannel_Click(object sender, RoutedEventArgs e) => StepLiveChannel(-1);

    private void NextChannel_Click(object sender, RoutedEventArgs e) => StepLiveChannel(1);

    private void OpenChannels_Click(object sender, RoutedEventArgs e) =>
        OpenChannels(sender as FrameworkElement);

    private void CloseChannels_Click(object sender, RoutedEventArgs e) => ChannelsFlyout.Hide();

    private void OpenChannels(FrameworkElement? anchor = null)
    {
        if (!ViewModel.CanBrowseChannels || ChannelsFlyout.IsOpen)
        {
            return;
        }

        _chromeTimer.Stop();
        ChannelsFlyout.ShowAt(anchor ?? ChannelsButton);
    }

    private void ChannelsFlyout_Opened(object? sender, object e)
    {
        _channelsFlyoutOpen = true;
        _chromeTimer.Stop();
        ShowChrome();

        if (ViewModel.CurrentLiveChannel is { } current &&
            ViewModel.VisibleChannels.Contains(current))
        {
            ChannelList.ScrollIntoView(current, ScrollIntoViewAlignment.Leading);
        }

        ChannelList.Focus(FocusState.Programmatic);
    }

    private void ChannelsFlyout_Closed(object? sender, object e)
    {
        _channelsFlyoutOpen = false;
        ShowChrome();
        if (_playing)
        {
            StartChromeTimer();
        }
    }

    private void ChannelList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not LiveChannelItem channel)
        {
            return;
        }

        ChannelsFlyout.Hide();
        var index = ViewModel.IndexOfLiveChannel(channel);
        if (index >= 0)
        {
            _ = SwitchLiveChannelAsync(index);
        }
    }

    private void ChannelsAccelerator_Invoked(
        KeyboardAccelerator sender,
        KeyboardAcceleratorInvokedEventArgs args)
    {
        if (!ViewModel.CanBrowseChannels ||
            _sourcesFlyoutOpen ||
            _subtitlesFlyoutOpen ||
            _episodesFlyoutOpen ||
            ChannelsFlyout.IsOpen)
        {
            return;
        }

        OpenChannels();
        args.Handled = true;
    }

    private void SubtitlesFlyout_Opened(object? sender, object e)
    {
        _subtitlesFlyoutOpen = true;
        _chromeTimer.Stop();
        ShowChrome();

        // Tracks parse while the panel is closed, so read them fresh each time.
        RefreshEmbeddedSubtitles();
        ShowSubtitleLanguages();
        RefreshSubtitleFlyout();
    }

    private void SubtitlesFlyout_Closed(object? sender, object e)
    {
        _subtitlesFlyoutOpen = false;
        ShowChrome();
        if (_playing)
        {
            StartChromeTimer();
        }
    }

    // ------------------------------------------------------- subtitle timing

    /// <summary>A subtitle is on screen, so timing is worth showing and adjusting.</summary>
    private bool HasActiveSubtitle =>
        _selectedSubtitle is not null || _selectedEmbeddedTrackId >= 0;

    /// <summary>
    /// Timing belongs to the title, not one episode or one source: a release
    /// pack shares its offset across episodes, and a source switch must not
    /// make the user find the same number again.
    /// </summary>
    private static string SubtitleOffsetKey(PlaybackRequest request) =>
        string.IsNullOrWhiteSpace(request.Meta.Id) ? request.VideoId : request.Meta.Id;

    private async Task RestoreSubtitleDelayAsync(PlaybackRequest request)
    {
        _subtitleDelayMs = await App.SubtitleOffsets.GetDelayAsync(SubtitleOffsetKey(request));
        ApplySubtitleDelay();
        UpdateSubtitleTimingUi();
    }

    private void AdjustSubtitleDelay(long deltaMs) =>
        SetSubtitleDelay(_subtitleDelayMs + deltaMs, announce: true);

    private void SetSubtitleDelay(long delayMs, bool announce)
    {
        _subtitleDelayMs = Math.Clamp(delayMs, -SubtitleDelayMaxMs, SubtitleDelayMaxMs);
        ApplySubtitleDelay();
        UpdateSubtitleTimingUi();

        if (announce)
        {
            ShowSubtitleTimingHud();
        }

        if (ViewModel.Request is { } request)
        {
            _ = App.SubtitleOffsets.SetDelayAsync(SubtitleOffsetKey(request), _subtitleDelayMs);
        }
    }

    /// <summary>
    /// The engine resets subtitle timing for every new media, so this is
    /// reapplied on each source start as well as each change.
    /// </summary>
    private void ApplySubtitleDelay()
    {
        try
        {
            _engine.SetSubtitleDelay(_subtitleDelayMs);
        }
        catch
        {
            // Timing is best effort; playback continues either way.
        }
    }

    private void UpdateSubtitleTimingUi()
    {
        SubtitleTimingPanel.Visibility = HasActiveSubtitle
            ? Visibility.Visible
            : Visibility.Collapsed;

        SubtitleTimingValue.Text = FormatSubtitleDelayValue(_subtitleDelayMs);
        SubtitleTimingHint.Text = _subtitleDelayMs switch
        {
            0 => "Subtitles are in sync",
            > 0 => $"Subtitles appear {FormatSubtitleDelaySeconds(_subtitleDelayMs)} later",
            _ => $"Subtitles appear {FormatSubtitleDelaySeconds(_subtitleDelayMs)} earlier",
        };
        SubtitleResetButton.Visibility = _subtitleDelayMs == 0
            ? Visibility.Collapsed
            : Visibility.Visible;

        // Lyric sync needs cue times from a text file, so embedded tracks keep
        // the Earlier/Later controls instead.
        LyricSyncButton.Visibility = HasActiveSubtitle &&
                                   !string.IsNullOrWhiteSpace(_selectedSubtitlePath)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private static string FormatSubtitleDelaySeconds(long delayMs) =>
        $"{Math.Abs(delayMs) / 1000.0:0.0#} s";

    private static string FormatSubtitleDelayValue(long delayMs) => delayMs switch
    {
        0 => "0.0 s",
        > 0 => $"+{FormatSubtitleDelaySeconds(delayMs)}",
        _ => $"\u2212{FormatSubtitleDelaySeconds(delayMs)}",
    };

    /// <summary>
    /// A short toast over the picture, so a keyboard adjustment is visible
    /// without opening the panel or waking the whole chrome.
    /// </summary>
    private void ShowSubtitleTimingHud()
    {
        SubtitleHudText.Text = _subtitleDelayMs == 0
            ? "Subtitle timing reset"
            : $"Subtitle timing · {FormatSubtitleDelaySeconds(_subtitleDelayMs)} {(_subtitleDelayMs > 0 ? "later" : "earlier")}";
        SubtitleHudPanel.Visibility = Visibility.Visible;
        _subtitleHudTimer?.Stop();
        _subtitleHudTimer?.Start();
    }

    private void SubtitleEarlier_Click(object sender, RoutedEventArgs e) =>
        AdjustSubtitleDelay(-SubtitleDelayStepMs);

    private void SubtitleLater_Click(object sender, RoutedEventArgs e) =>
        AdjustSubtitleDelay(SubtitleDelayStepMs);

    private void SubtitleReset_Click(object sender, RoutedEventArgs e) =>
        SetSubtitleDelay(0, announce: true);

    // ------------------------------------------------- embedded subtitle tracks

    private async void SubtitleLanguageList_ItemClick(object sender, ItemClickEventArgs e)
    {
        if (e.ClickedItem is not SubtitleLanguageChoice language)
        {
            return;
        }

        if (language.IsOff)
        {
            if (await ApplySelectedSubtitleAsync(null))
            {
                SubtitlesFlyout.Hide();
            }

            return;
        }

        if (language.IsEmbedded)
        {
            SelectEmbeddedSubtitle(language, closeFlyout: true);
            return;
        }

        if (language.Versions.Count == 1)
        {
            var previous = _selectedSubtitle;
            if (await ApplySelectedSubtitleAsync(language.Versions[0]))
            {
                SubtitlesFlyout.Hide();
            }
            else
            {
                RestoreSubtitleSelection(previous);
            }

            return;
        }

        ShowSubtitleVersions(language);
    }

    private void ShowSubtitleLanguages()
    {
        _versionsLanguage = null;
        _suppressSubtitleSelection = true;
        SubtitleVersionList.SelectedItem = null;
        SubtitleVersionList.ItemsSource = null;
        _suppressSubtitleSelection = false;
        SubtitleVersionView.Visibility = Visibility.Collapsed;
        SubtitleLanguageView.Visibility = Visibility.Visible;
    }

    /// <summary>
    /// Reads the subtitle tracks muxed into the current stream. They need no
    /// download and are usually timed for the picture, so they belong at the
    /// top of the list, right under Off.
    /// </summary>
    private void RefreshEmbeddedSubtitles()
    {
        var tracks = new List<SubtitleLanguageChoice>();

        try
        {
            foreach (var track in _engine.SubtitleTracks)
            {
                if (track.Id < 0 || string.IsNullOrWhiteSpace(track.DisplayName))
                {
                    continue;
                }

                tracks.Add(new SubtitleLanguageChoice(
                    track.DisplayName,
                    track.LanguageCode ?? "",
                    isOff: false,
                    [],
                    "Embedded in this video",
                    track.Id));
            }
        }
        catch
        {
            // A stream may disappear between reading the id and its tracks.
        }

        ViewModel.SetEmbeddedSubtitles(tracks);

        // A source switch re-enumerates tracks; keep the language the viewer
        // already picked instead of silently dropping to Off. Once the new
        // stream has exposed its tracks, stop waiting for a match.
        if (tracks.Count > 0 && _selectedEmbeddedTrackId < 0 && !string.IsNullOrEmpty(_selectedEmbeddedCode))
        {
            var match = tracks.FirstOrDefault(track =>
                SubtitleLanguages.SameLanguage(track.LanguageCode, _selectedEmbeddedCode));
            if (match is not null)
            {
                SelectEmbeddedSubtitle(match, closeFlyout: false);
            }
            else
            {
                _selectedEmbeddedCode = null;
            }
        }
    }

    private bool SelectEmbeddedSubtitle(SubtitleLanguageChoice track, bool closeFlyout)
    {
        if (!_engine.IsReady || track.EmbeddedTrackId < 0)
        {
            return false;
        }

        AbortLyricSync();

        if (!_engine.SelectSubtitleTrack(track.EmbeddedTrackId))
        {
            return false;
        }

        _selectedEmbeddedTrackId = track.EmbeddedTrackId;
        _selectedEmbeddedName = track.LanguageName;
        _selectedEmbeddedCode = track.LanguageCode;
        _selectedSubtitle = null;
        _selectedSubtitlePath = null;
        _subtitleApplied = true;
        ViewModel.SubtitleStatus = "";

        ViewModel.SelectSubtitle(null);
        UpdateSubtitleIndicator();
        ApplySubtitleDelay();
        _appliedSubtitleLift = -1;
        RefreshSubtitleLift();
        UpdateSubtitleCurrent();
        UpdateSubtitleTimingUi();

        if (closeFlyout)
        {
            SubtitlesFlyout.Hide();
        }

        return true;
    }

    private void ShowSubtitleVersions(SubtitleLanguageChoice language)
    {
        _versionsLanguage = language;

        SubtitleVersionTitle.Text = language.LanguageName;
        SubtitleVersionHint.Text = _selectedSubtitle is not null &&
                                   _selectedSubtitle.LanguageCode == language.LanguageCode
            ? $"Current: {_selectedSubtitle.Label}"
            : "Choose the version that matches your release.";
        SubtitleVersionList.ItemsSource = language.Versions;

        _suppressSubtitleSelection = true;
        SubtitleVersionList.SelectedItem = _selectedSubtitle is not null &&
                                           _selectedSubtitle.LanguageCode == language.LanguageCode
            ? _selectedSubtitle
            : null;
        _suppressSubtitleSelection = false;

        SubtitleLanguageView.Visibility = Visibility.Collapsed;
        SubtitleVersionView.Visibility = Visibility.Visible;
    }

    private void SubtitleVersionBack_Click(object sender, RoutedEventArgs e)
    {
        ShowSubtitleLanguages();
        RefreshSubtitleFlyout();
    }

    private async void SubtitleVersionList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSubtitleSelection ||
            SubtitleVersionList.SelectedItem is not SubtitleVersionChoice version)
        {
            return;
        }

        var previous = _selectedSubtitle;

        if (await ApplySelectedSubtitleAsync(version))
        {
            SubtitlesFlyout.Hide();
            return;
        }

        RestoreSubtitleSelection(previous);
        _suppressSubtitleSelection = true;
        SubtitleVersionList.SelectedItem = previous is not null &&
                                           previous.LanguageCode == version.LanguageCode
            ? previous
            : null;
        _suppressSubtitleSelection = false;
    }

    private void RestoreSubtitleSelection(SubtitleVersionChoice? version)
    {
        _selectedSubtitle = version;
        ViewModel.SelectSubtitle(version);
        UpdateSubtitleIndicator();
        UpdateSubtitleCurrent();
        UpdateSubtitleTimingUi();
        RefreshSubtitleFlyout();
    }

    /// <summary>
    /// Downloads and attaches a subtitle track. Auto-selection passes
    /// <paramref name="applyNow"/> false so a track chosen before playback
    /// starts is attached by the Playing handler instead of failing against an
    /// empty player, and <paramref name="remember"/> false so starting up does
    /// not rewrite the choice that was just read.
    /// </summary>
    private async Task<bool> ApplySelectedSubtitleAsync(
        SubtitleVersionChoice? version,
        bool applyNow = true,
        bool remember = true)
    {
        AbortLyricSync();
        _selectedSubtitle = version;
        ViewModel.SelectSubtitle(version);
        UpdateSubtitleIndicator();

        if (version is null)
        {
            _selectedSubtitlePath = null;
            _selectedEmbeddedTrackId = -1;
            _selectedEmbeddedName = null;
            _selectedEmbeddedCode = null;
            _engine.SelectSubtitleTrack(-1);
            _subtitleApplied = true;
            ViewModel.SubtitleStatus = "";
            UpdateSubtitleCurrent();
            UpdateSubtitleTimingUi();
            return true;
        }

        if (string.IsNullOrWhiteSpace(version.Url))
        {
            ViewModel.SubtitleStatus = "That subtitle has no download link.";
            return false;
        }

        ViewModel.SubtitleStatus = $"Loading {version.LanguageName} · {version.Label}…";
        UpdateSubtitleCurrent();
        RefreshSubtitleFlyout();

        var path = await DownloadSubtitleAsync(version.Url);
        if (_disposed)
        {
            return false;
        }

        if (path is null)
        {
            ViewModel.SubtitleStatus = "Couldn't download that subtitle.";
            return false;
        }

        _selectedSubtitlePath = path;
        // The addon file replaces any embedded track that was active.
        _selectedEmbeddedTrackId = -1;
        _selectedEmbeddedName = null;
        _selectedEmbeddedCode = null;
        ViewModel.SubtitleStatus = "";
        UpdateSubtitleCurrent();
        UpdateSubtitleTimingUi();

        if (remember)
        {
            RememberSubtitleLanguage(version);
        }

        if (!applyNow && _currentSource is null)
        {
            // The Playing handler attaches the downloaded track once a source starts.
            return true;
        }

        return ApplyLocalSubtitle(path);
    }

    /// <summary>
    /// Keeps the language the viewer picked for this movie or series, without
    /// touching the app-wide preferred language. A series shares its id with
    /// every episode, so the next episode keeps the same language. Picking the
    /// preference again clears the override, and choosing Off is deliberately
    /// not remembered.
    /// </summary>
    private void RememberSubtitleLanguage(SubtitleVersionChoice version)
    {
        if (ViewModel.Request is not { } request)
        {
            return;
        }

        var code = SubtitleLanguages.CanonicalCode(version.LanguageCode);
        if (string.IsNullOrWhiteSpace(code))
        {
            return;
        }

        var titleId = SubtitleOffsetKey(request);
        var preferred = SubtitleLanguages.CanonicalCode(App.Settings.PreferredSubtitleLanguage);

        if (code.Equals(preferred, StringComparison.OrdinalIgnoreCase))
        {
            _ = App.SubtitleChoices.ClearLanguageAsync(titleId);
        }
        else
        {
            _ = App.SubtitleChoices.SetLanguageAsync(titleId, code);
        }
    }

    private string EnsureSubtitleDirectory()
    {
        if (_subtitleDirectory is null)
        {
            string baseDirectory;

            try
            {
                baseDirectory = ApplicationData.Current.TemporaryFolder.Path;
            }
            catch
            {
                // Unpackaged builds have no package identity.
                baseDirectory = Path.GetTempPath();
            }

            _subtitleDirectory = Path.Combine(
                baseDirectory,
                "PirsaSubtitles",
                Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(_subtitleDirectory);
        }

        return _subtitleDirectory;
    }

    /// <summary>
    /// VLC 3.0.24's GnuTLS plugin can crash when remote subtitle downloads
    /// overlap with stream TLS sessions. Download the subtitle with .NET and
    /// hand VLC a local file instead.
    /// </summary>
    private async Task<string?> DownloadSubtitleAsync(string url)
    {
        try
        {
            using var response = await SubtitleHttp.GetAsync(url);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var bytes = await response.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0)
            {
                return null;
            }

            var directory = EnsureSubtitleDirectory();
            var extension = Path.GetExtension(new Uri(url).AbsolutePath).ToLowerInvariant();
            if (extension is not (".srt" or ".vtt" or ".ass" or ".ssa" or ".sub"))
            {
                extension = ".srt";
            }

            var path = Path.Combine(directory, $"{Guid.NewGuid():N}{extension}");
            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        catch
        {
            return null;
        }
    }

    private bool ApplyLocalSubtitle(string path)
    {
        if (!_engine.IsReady)
        {
            // The Playing handler attaches the downloaded track once a source starts.
            return true;
        }

        if (!_engine.AddSubtitleFile(path))
        {
            ViewModel.SubtitleStatus = "Couldn't load that subtitle.";
            return false;
        }

        _subtitleApplied = true;
        // Adding a subtitle track can reset the input's timing and margin;
        // put the saved offset and lift back.
        ApplySubtitleDelay();
        _appliedSubtitleLift = -1;
        RefreshSubtitleLift();
        return true;
    }

    private static HttpClient CreateSubtitleHttpClient()
    {
        var handler = new HttpClientHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
        };

        var client = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(20),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Pirsa/1.0");
        return client;
    }

    private void NextSource_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Sources.Count == 0)
        {
            return;
        }

        var index = 0;
        if (_currentSource is not null)
        {
            var current = ViewModel.Sources
                .Select((source, i) => (source, i))
                .FirstOrDefault(item => item.source.Url.Equals(_currentSource.Url, StringComparison.OrdinalIgnoreCase));
            index = current == default ? 0 : (current.i + 1) % ViewModel.Sources.Count;
        }

        PlaySource(ViewModel.Sources[index]);
    }

    private void Retry_Click(object sender, RoutedEventArgs e)
    {
        if (IsLive(ViewModel.Request))
        {
            _liveTriedUrls.Clear();
            _liveEverPlayed = false;
            _liveSourceWatchdog?.Stop();
        }

        if (_currentSource is not null)
        {
            PlaySource(_currentSource);
            return;
        }

        if (ViewModel.Request is { } request)
        {
            ErrorPanel.Visibility = Visibility.Collapsed;
            _errorVisible = false;
            ShowLoadingOverlay(IsLive(request) ? "Tuning channel…" : "Finding sources…");
            _ = LoadSourcesAsync(request);
        }
    }

    // ------------------------------------------------------------------- fullscreen

    private void ToggleFullscreen() => SetFullscreen(!_isFullScreen);

    private void SetFullscreen(bool fullscreen)
    {
        _isFullScreen = fullscreen;

        if (App.Window is MainWindow shell)
        {
            shell.SetPlayerFullscreen(fullscreen);
        }

        OverlayBackButton.Visibility = fullscreen ? Visibility.Visible : Visibility.Collapsed;
        FullScreenIcon.Glyph = fullscreen ? "\uE73F" : "\uE740";
        AutomationProperties.SetName(FullScreenButton, fullscreen ? "Exit full screen" : "Full screen");
        ToolTipService.SetToolTip(FullScreenButton, fullscreen ? "Exit full screen (F)" : "Full screen (F)");
        ShowChrome();
        StartChromeTimer();
    }

    private void FullscreenAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleFullscreen();
        args.Handled = true;
    }

    private void MuteAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        ToggleMute();
        args.Handled = true;
    }

    private void EscapeAccelerator_Invoked(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        if (_lyricSyncOpen)
        {
            CloseLyricSync();
            args.Handled = true;
        }
        else if (_isFullScreen)
        {
            SetFullscreen(false);
            args.Handled = true;
        }
        else if (_sourcesFlyoutOpen)
        {
            CloseSources();
            args.Handled = true;
        }
        else if (_subtitlesFlyoutOpen)
        {
            SubtitlesFlyout.Hide();
            args.Handled = true;
        }
        else if (_episodesFlyoutOpen)
        {
            EpisodesFlyout.Hide();
            args.Handled = true;
        }
    }

    // ---------------------------------------------------------------- small helpers

    private void ShowBuffer(string text)
    {
        _bufferText = text;
        BufferText.Text = text;
        BufferRing.IsActive = true;
        BufferPanel.Visibility = Visibility.Visible;
        CenterPlayButton.Visibility = Visibility.Collapsed;
        EndedText.Visibility = Visibility.Collapsed;
    }

    private void HideBuffer()
    {
        BufferRing.IsActive = false;
        BufferPanel.Visibility = Visibility.Collapsed;
    }

    /// <summary>
    /// What the transport should show: the state the user asked for while
    /// libvlc is still catching up, otherwise libvlc's own answer.
    /// </summary>
    private bool ShownPlaying => _playingIntent ?? _playing;

    /// <summary>
    /// Closes the press-to-event measurement. Two numbers answer "why did that
    /// pause feel late": whether libvlc ever reported the change, and how long
    /// it took; a press that never lands shows up as the timeout line instead.
    /// </summary>
    private void LogPlayPauseReached(string what)
    {
        _playingIntentTimer?.Stop();
        if (!_playPauseWatch.IsRunning)
        {
            return;
        }

        PlayerLog.Write($"{what} {_playPauseWatch.ElapsedMilliseconds}ms after the play/pause request");
        _playPauseWatch.Reset();
    }

    /// <summary>
    /// Drops a pending play/pause request so the transport follows libvlc again
    /// after a stop, an error or a source change.
    /// </summary>
    private void ClearPlayingIntent()
    {
        _playingIntentTimer?.Stop();
        _playingIntent = null;
        _playPauseWatch.Reset();
        RestorePausedOutput();
    }

    /// <summary>
    /// Windows remembers a per-app session mute across launches. The first
    /// Playing event can arrive before mpv/libvlc creates the WASAPI session,
    /// so retry briefly instead of checking once and giving up.
    /// </summary>
    private void ClearStalePauseMute()
    {
        if (_clearedStalePauseMute)
        {
            return;
        }

        _clearedStalePauseMute = true;
        var attempts = 0;

        _pauseMuteClearTimer?.Stop();
        _pauseMuteClearTimer = DispatcherQueue.CreateTimer();
        _pauseMuteClearTimer.Interval = TimeSpan.FromMilliseconds(300);
        _pauseMuteClearTimer.IsRepeating = true;
        _pauseMuteClearTimer.Tick += (_, _) =>
        {
            attempts++;

            if (AudioSessionMute.SetMute(false))
            {
                _pauseMuteClearTimer?.Stop();
                PlayerLog.Write("audio session checked and unmuted");
                return;
            }

            if (attempts >= 8)
            {
                _pauseMuteClearTimer?.Stop();
            }
        };
        _pauseMuteClearTimer.Start();
    }

    /// <summary>
    /// Mutes the audio session when the user pauses.
    ///
    /// A pause stops the picture at once, but not the sound: libvlc hands the
    /// device a buffer of decoded audio ahead of the clock (the log measures
    /// 0.2-0.8 s from the pause to the WASAPI session going inactive, and the
    /// device ring here is 96000 frames, two seconds at 48 kHz). libvlc's own
    /// mute cannot cut that, because the thread that applies it is the thread
    /// playing the audio: it lands 315-618 ms late. So the mute goes at the
    /// session directly, where the mixer applies it to what is already queued.
    /// </summary>
    private void SilencePausedOutput()
    {
        if (_pauseMuted)
        {
            return;
        }

        var watch = Stopwatch.StartNew();
        switch (AudioSessionMute.MuteUnlessAlreadyMuted())
        {
            case AudioSessionMute.Result.Applied:
                _pauseMuted = true;
                PlayerLog.Write(
                    $"session muted directly in {watch.Elapsed.TotalMilliseconds:0.0}ms to cut the audio libvlc already queued");
                return;

            case AudioSessionMute.Result.AlreadyMuted:
                // The session is already muted, most likely by an earlier pause
                // that never got to lift it. Take ownership so resume restores
                // the sound; an in-app mute is still controlled separately.
                _pauseMuted = true;
                _pauseMuteViaVlc = false;
                PlayerLog.Write("pause found the session already muted; will lift it on resume");
                return;
        }

        // No session yet, or it refused. libvlc's mute is late, but it is what is
        // left, and it is still better than the whole queue playing out.
        if (!_engine.IsMuted)
        {
            _engine.SetMuted(true);
            _pauseMuted = true;
            _pauseMuteViaVlc = true;
            PlayerLog.Write(
                $"session mute unavailable after {watch.Elapsed.TotalMilliseconds:0.0}ms, muted libvlc instead (which applies late)");
        }
    }

    /// <summary>Lifts a mute this page put on, and only that one.</summary>
    private void RestorePausedOutput()
    {
        if (!_pauseMuted)
        {
            return;
        }

        _pauseMuted = false;
        if (_pauseMuteViaVlc)
        {
            _pauseMuteViaVlc = false;
            if (_engine.IsMuted)
            {
                _engine.SetMuted(false);
            }

            return;
        }

        if (!AudioSessionMute.SetMute(false))
        {
            // Usually the session is already gone (teardown, device switch).
            // Worth a line: a mute left behind here is silence nobody expects.
            PlayerLog.Write("could not lift the pause mute: no matching audio session");
        }
    }

    private void UpdatePlayPauseUi()
    {
        var playing = ShownPlaying;
        var glyph = playing ? "\uE769" : _ended ? "\uE72C" : "\uE768";
        PlayPauseIcon.Glyph = glyph;
        CenterPlayIcon.Glyph = glyph;
        CenterPlayIcon.FontSize = _ended ? 26 : 34;

        var name = playing ? "Pause" : _ended ? "Replay" : "Play";
        AutomationProperties.SetName(PlayPauseButton, name);
        AutomationProperties.SetName(CenterPlayButton, name);

        CenterPlayButton.Visibility = playing || _errorVisible || _sourcesFlyoutOpen || _disposed
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void UpdateVolumeUi()
    {
        if (!_engine.IsReady)
        {
            return;
        }

        // The pause mute is the page's, not a mute the user asked for, so it
        // leaves the volume icon alone.
        var muted = (!_pauseMuted && _engine.IsMuted) || _engine.Volume == 0;
        VolumeIcon.Glyph = muted ? "\uE74F" : "\uE767";
        AutomationProperties.SetName(VolumeButton, muted ? "Unmute" : "Mute");
        ToolTipService.SetToolTip(VolumeButton, muted ? "Unmute (M)" : "Mute (M)");
    }

    private void UpdateTimeText(long time, long length)
    {
        TimeText.Text = $"{FormatTime(time)} / {FormatTime(length)}";
    }

    private static string FormatTime(long milliseconds)
    {
        if (milliseconds <= 0)
        {
            return "0:00";
        }

        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    private void ShowPlaybackError(string message, bool canSwitch)
    {
        _infoTimer.Stop();
        HideInfoCard();
        _errorVisible = true;
        ClearPlayingIntent();
        _playing = false;
        SyncWakeLock();
        _switching = false;
        _stallTimer.Stop();
        HideBuffer();
        HideLoadingOverlay();
        ErrorText.Text = message;
        ErrorPanel.Visibility = Visibility.Visible;
        RetryButton.IsEnabled = true;
        NextSourceButton.IsEnabled = canSwitch && ViewModel.Sources.Count > 1;
        CenterPlayButton.Visibility = Visibility.Collapsed;
        EndedText.Visibility = Visibility.Collapsed;
        ShowChrome();
        _chromeTimer.Stop();
    }

    /// <summary>
    /// Releases everything the player owns. With <paramref name="stopOnWorker"/>
    /// the native stop runs on a worker thread and <see cref="_videoStopped"/>
    /// completes once libvlc has let go of the video surface; the caller then
    /// navigates, so the swap chain is only torn down after VLC stopped drawing
    /// into it.
    /// </summary>
    private void DisposePlayback(bool stopOnWorker = false)
    {
        if (_disposed)
        {
            return;
        }

        if (!_ended)
        {
            PersistProgress(_positionMs, _lengthMs);

            if (!_stopReported)
            {
                ReportScrobble(PlaybackSignal.Stopped);
                _stopReported = true;
            }
        }

        _disposed = true;
        SyncWakeLock();
        _chromeTimer.Stop();
        _infoTimer.Stop();
        _pauseMuteClearTimer?.Stop();
        _resumeHintTimer?.Stop();
        _autoAdvanceTimer?.Stop();
        _subtitleHudTimer?.Stop();
        _skipHideTimer?.Stop();
        _skipHudTimer?.Stop();
        _cachedWatchdog?.Stop();
        _liveSourceWatchdog?.Stop();
        _channelHudTimer?.Stop();
        _lyricSyncOpen = false;
        _lyricSyncToastTimer?.Stop();
        ClearPlayingIntent();
        _stallTimer.Stop();
        _streamCacheCts.Cancel();
        var cacheSession = _streamCache;
        _streamCache = null;
        if (cacheSession is not null)
        {
            // VLC reads through this server, and its input thread is parked in
            // a socket read. End those connections first, so the stop below
            // does not have to wait one out.
            cacheSession.StopServing();
            _ = cacheSession.DisposeAsync().AsTask();
        }

        _nextEpisodeCts?.Cancel();
        _nextEpisodeCts?.Dispose();
        _nextEpisodeCts = null;
        _skipCts?.Cancel();
        _skipCts?.Dispose();
        _skipCts = null;
        _sourceCts?.Cancel();
        _sourceCts?.Dispose();
        _sourceCts = null;
        ViewModel.Detach();
        _subtitleCts?.Cancel();
        _subtitleCts?.Dispose();
        _subtitleCts = null;

        // A timing change made just before leaving must reach the next session.
        _ = App.SubtitleOffsets.FlushAsync();

        var subtitleDirectory = _subtitleDirectory;
        _subtitleDirectory = null;
        if (subtitleDirectory is not null)
        {
            // File deletion is not worth a frame of the back transition.
            _ = Task.Run(() => DeleteDirectory(subtitleDirectory));
        }

        if (stopOnWorker)
        {
            _videoStopped = _engine.ShutdownAsync();
        }
        else
        {
            _engine.Dispose();
        }

        // ShutdownAsync detaches the player synchronously before its worker
        // stop, so the surface is safe to remove even while the stop runs.
        VideoHost.Children.Remove(_engine.Surface);
    }

    /// <summary>
    /// Stops playback, then waits (bounded) until VLC has released the surface.
    /// The native stop joins VLC's input and output threads, and a stalled
    /// source can hold that up for a second or more — on the UI thread that is
    /// exactly the freeze the back button used to show. The frame stays alive
    /// until the stop finishes, because navigation destroys the swap chain on
    /// unload and libvlc must not still be drawing into it.
    /// </summary>
    internal Task LeaveAsync() => _leaveTask ??= LeaveCoreAsync();

    private async Task LeaveCoreAsync()
    {
        DisposePlayback(stopOnWorker: true);

        if (_videoStopped is not { } stopped || stopped.IsCompleted)
        {
            return;
        }

        // A wedged engine must not trap the user in the player.
        var finished = await Task.WhenAny(stopped, Task.Delay(TimeSpan.FromSeconds(2)));
        if (!ReferenceEquals(finished, stopped))
        {
            PlayerLog.Write("video engine did not stop within 2 s; leaving anyway");
        }
    }

    private static void DeleteDirectory(string path)
    {
        try
        {
            Directory.Delete(path, recursive: true);
        }
        catch
        {
        }
    }
}
