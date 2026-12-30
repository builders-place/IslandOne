using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace IslandOne;

public partial class MainWindow : Window
{
    private enum IslandState { Idle, Compact, Expanded, Drop }

    /// <summary>What the compact pill is currently showing (like iOS "live activities").</summary>
    private enum Activity { None, Music, Timer, Charging, Call }

    private enum IslandPage { Music, Timer, System, Call }

    private static SolidColorBrush Frozen(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    private static readonly Color DefaultAccent = Color.FromRgb(0x8E, 0x7C, 0xFF);
    private static readonly SolidColorBrush OrangeBrush = Frozen(Color.FromRgb(0xFF, 0x9F, 0x0A));
    private static readonly SolidColorBrush GreenBrush = Frozen(Color.FromRgb(0x30, 0xD1, 0x58));
    private static readonly SolidColorBrush RedBrush = Frozen(Color.FromRgb(0xFF, 0x45, 0x3A));
    private static readonly SolidColorBrush WhiteBrush = Frozen(Colors.White);
    private static readonly string[] ImageExtensions = { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".tif", ".tiff", ".webp" };
    private static readonly double RingUnits = Math.PI * (76 - 7) / 7; // ring circumference in stroke-widths

    private readonly MediaService _media = new();
    private readonly SystemMonitor _monitor = new();
    private readonly AudioLevelService _audio = new();
    private readonly ClockTimer _clock = new();
    private readonly CallDetector _calls = new();

    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _dragTimer = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private readonly DispatcherTimer _waveTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _powerTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _callTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _collapseTimer = new();

    private readonly List<ScaleTransform> _barScales = new();
    private readonly List<ScaleTransform> _miniScales = new();
    private readonly float[] _wave = new float[6];

    private IslandState _state = IslandState.Idle;
    private Activity _activity = Activity.None;
    private IslandPage _page = IslandPage.Music;      // page showing now
    private IslandPage _prefPage = IslandPage.Music;  // page the user last picked
    private double _compactWidth = 210;

    private bool _mouseOver;
    private BitmapSource? _accentSource;
    private Color _accentColor = DefaultAccent;
    private SettingsWindow? _settingsWindow;

    // meeting calls (Zoom, Teams, ...)
    private CallInfo? _call;
    private DateTime _lastCallSeen = DateTime.MinValue;
    private bool _micMuted;
    private bool _weMutedMic;   // true only if our own Mute button muted it, so we can undo it afterwards

    // system page
    private bool _sampling;
    private SensorStatus _sensorStatus = SensorStatus.Disabled;

    // charging card
    private PowerInfo _power;
    private bool _powerKnown;
    private bool _lowWarned;
    private string _transientLead = "";
    private DateTime _transientUntil = DateTime.MinValue;

    // drop zone
    private List<string> _held = new();
    private string? _heldText;
    private bool _wasDown;
    private Point _downPoint;
    private int _framesInZone;
    private DateTime _dropRevertAt = DateTime.MaxValue;

    // Corner radius is animated through a dependency property so the pill morphs smoothly.
    public static readonly DependencyProperty RadiusProperty = DependencyProperty.Register(
        nameof(Radius), typeof(double), typeof(MainWindow),
        new PropertyMetadata(16.0, (d, e) =>
        {
            var w = (MainWindow)d;
            w.Pill.CornerRadius = new CornerRadius(Math.Max(0, (double)e.NewValue));
        }));

    public double Radius
    {
        get => (double)GetValue(RadiusProperty);
        set => SetValue(RadiusProperty, value);
    }

    public MainWindow()
    {
        InitializeComponent();

        // top-centre of the primary screen
        Left = (SystemParameters.PrimaryScreenWidth - Width) / 2;
        Top = 0;

        foreach (UIElement bar in Bars.Children)
        {
            var scale = new ScaleTransform(1, 0.2);
            bar.RenderTransform = scale;
            _barScales.Add(scale);
        }

        foreach (UIElement bar in MiniBars.Children)
        {
            var scale = new ScaleTransform(1, 0.3);
            bar.RenderTransform = scale;
            _miniScales.Add(scale);
        }

        SourceInitialized += (_, _) => Native.MakeOverlayWindow(new WindowInteropHelper(this).Handle);

        Loaded += async (_, _) =>
        {
            _media.Changed += () => Dispatcher.BeginInvoke(new Action(OnMediaChanged));
            _media.TrackChanged += () => Dispatcher.BeginInvoke(new Action(OnTrackChanged));
            _ = Task.Run(() => _monitor.Sample()); // prime the counters off the UI thread
            await _media.InitAsync();
        };

        _tick.Tick += (_, _) => OnTick();
        _tick.Start();

        _dragTimer.Tick += (_, _) => PollDrag();
        _dragTimer.Start();

        _waveTimer.Tick += (_, _) => WaveTick();
        _waveTimer.Start();

        _statsTimer.Tick += async (_, _) => await UpdateStatsAsync();
        _statsTimer.Start();

        _powerTimer.Tick += (_, _) => PollPower();
        _powerTimer.Start();

        _callTimer.Tick += (_, _) => PollCall();
        _callTimer.Start();

        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!_mouseOver && _state == IslandState.Expanded)
                SetState(RestState());
        };

        _clock.Completed += OnTimerCompleted;
        App.Settings.Changed += ApplySettings;
        Closed += (_, _) =>
        {
            App.Settings.Changed -= ApplySettings;
            _monitor.Dispose();
            if (_weMutedMic) _audio.SetMicMuted(false); // never leave the microphone muted behind us
            _audio.Dispose();
        };

        _monitor.SetSensorsEnabled(App.Settings.HardwareSensors);
        ShowPage(IslandPage.Music, remember: false);
        PollPower();
        PollCall();
        SetState(IslandState.Idle, force: true);
        OnTick();
    }

    // ------------------------------------------------------------------ state machine

    private IslandState RestState() =>
        _activity == Activity.None ? IslandState.Idle : IslandState.Compact;

    private void SetState(IslandState next, bool force = false)
    {
        if (!force && next == _state) return;
        _state = next;

        (double w, double h, double r) = next switch
        {
            IslandState.Idle => (200.0, 32.0, 16.0),
            IslandState.Compact => (_compactWidth, 36.0, 18.0),
            IslandState.Expanded => (430.0, 214.0, 34.0),
            _ => (460.0, 136.0, 32.0),
        };

        bool grow = w > Pill.ActualWidth || h > Pill.ActualHeight;
        IEasingFunction ease = grow
            ? new ElasticEase { Oscillations = 1, Springiness = 6, EasingMode = EasingMode.EaseOut }
            : new CubicEase { EasingMode = EasingMode.EaseInOut };
        var duration = TimeSpan.FromMilliseconds(grow ? 560 : 320);

        Pill.BeginAnimation(WidthProperty, new DoubleAnimation(w, duration) { EasingFunction = ease });
        Pill.BeginAnimation(HeightProperty, new DoubleAnimation(h, duration) { EasingFunction = ease });
        BeginAnimation(RadiusProperty, new DoubleAnimation(r, duration) { EasingFunction = ease });

        UIElement panel = next switch
        {
            IslandState.Idle => IdlePanel,
            IslandState.Compact => CompactPanel,
            IslandState.Expanded => ExpandedPanel,
            _ => DropPanel,
        };

        foreach (UIElement p in new UIElement[] { IdlePanel, CompactPanel, ExpandedPanel, DropPanel })
            p.Visibility = p == panel ? Visibility.Visible : Visibility.Collapsed;

        // content fades in just after the shape starts moving
        panel.BeginAnimation(OpacityProperty, null);
        panel.Opacity = 0;
        panel.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(220))
        {
            BeginTime = TimeSpan.FromMilliseconds(grow ? 140 : 60),
        });
    }

    private void ScheduleCollapse(int milliseconds)
    {
        _collapseTimer.Stop();
        _collapseTimer.Interval = TimeSpan.FromMilliseconds(milliseconds);
        _collapseTimer.Start();
    }

    // ------------------------------------------------------------------ live activities

    /// <summary>Highest priority wins: a charging card, then a running timer, then music.</summary>
    private Activity PickActivity()
    {
        if (_call != null) return Activity.Call;
        if (App.Settings.ChargingAlerts && DateTime.UtcNow < _transientUntil) return Activity.Charging;
        if (_clock.HasActivity) return Activity.Timer;
        if (_media.HasMedia && _media.IsPlaying) return Activity.Music;
        return Activity.None;
    }

    private void RefreshActivity(bool force = false)
    {
        var kind = PickActivity();
        if (kind == _activity && !force) return;

        _activity = kind;
        _compactWidth = kind switch
        {
            Activity.Charging => 250.0,
            Activity.None => 210.0,
            _ => 224.0,
        };
        ApplyActivityUi();

        // while the pill is small, morph it to match; an open island just remembers the change
        if (_state is IslandState.Idle or IslandState.Compact)
        {
            var target = kind == Activity.None ? IslandState.Idle : IslandState.Compact;
            SetState(target, force: target == IslandState.Compact);
        }
    }

    /// <summary>Shows the right leading / trailing pieces of the compact pill for the current activity.</summary>
    private void ApplyActivityUi()
    {
        bool music = _activity == Activity.Music;
        bool timer = _activity == Activity.Timer;
        bool charging = _activity == Activity.Charging;
        bool call = _activity == Activity.Call;

        LeadArt.Visibility = music ? Visibility.Visible : Visibility.Collapsed;
        Bars.Visibility = music || call ? Visibility.Visible : Visibility.Collapsed;
        LeadGlyph.Visibility = timer || call ? Visibility.Visible : Visibility.Collapsed;
        LeadText.Visibility = charging || call ? Visibility.Visible : Visibility.Collapsed;
        TrailText.Visibility = timer || charging ? Visibility.Visible : Visibility.Collapsed;
        BatteryIcon.Visibility = charging ? Visibility.Visible : Visibility.Collapsed;

        // the waveform is green during a call, and follows the album colour for music
        foreach (var child in Bars.Children)
        {
            if (child is not System.Windows.Shapes.Rectangle bar) continue;
            if (call) bar.Fill = GreenBrush;
            else bar.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "AccentBrush");
        }

        UpdateActivityText();
    }

    private void UpdateActivityText()
    {
        switch (_activity)
        {
            case Activity.Timer:
            {
                LeadGlyph.Text = _clock.IsFinished ? "\uE121" : _clock.Running ? "\uE916" : "\uE769";
                LeadGlyph.Foreground = _clock.IsFinished ? RedBrush : OrangeBrush;
                TrailText.Text = FormatClock(_clock.Display);
                TrailText.Foreground = _clock.IsFinished ? RedBrush : OrangeBrush;
                break;
            }
            case Activity.Charging:
            {
                SolidColorBrush color = _power.PluggedIn ? GreenBrush
                                      : _power.Percent <= 20 ? RedBrush
                                      : WhiteBrush;
                LeadText.Text = _transientLead;
                LeadText.Foreground = WhiteBrush;
                TrailText.Text = _power.HasBattery ? $"{_power.Percent}%" : "";
                TrailText.Foreground = color;
                BatteryShell.BorderBrush = color;
                BatteryFill.Background = color;
                BatteryFill.Width = Math.Max(1, 18.0 * Math.Clamp(_power.Percent, 0, 100) / 100.0);
                break;
            }
            case Activity.Call:
            {
                var brush = _micMuted ? RedBrush : GreenBrush;
                LeadGlyph.Text = "\uE717";
                LeadGlyph.Foreground = brush;
                LeadText.Text = _call is CallInfo call ? FormatTime(CallElapsed(call)) : "";
                LeadText.Foreground = brush;
                break;
            }
        }
    }

    private void ShowTransient(string lead, int milliseconds)
    {
        _transientLead = lead;
        _transientUntil = DateTime.UtcNow.AddMilliseconds(milliseconds);
        RefreshActivity(force: true);
    }

    private void PollPower()
    {
        var now = SystemMonitor.ReadPower();
        var before = _power;
        bool first = !_powerKnown;
        _power = now;
        _powerKnown = true;

        if (first || !now.HasBattery || !App.Settings.ChargingAlerts) return;

        if (now.PluggedIn != before.PluggedIn)
            ShowTransient(now.PluggedIn ? "Charging" : "On battery", 4000);
        else if (now.PluggedIn && now.Percent >= 100 && before.Percent < 100)
            ShowTransient("Fully charged", 4000);
        else if (!now.PluggedIn && now.Percent <= 15 && !_lowWarned)
        {
            _lowWarned = true;
            ShowTransient("Low battery", 6000);
        }

        if (now.PluggedIn || now.Percent > 20) _lowWarned = false;
        if (_activity == Activity.Charging) UpdateActivityText();
    }

    /// <summary>
    /// Scrolls a short history of the real audio level across the waveform bars: speaker level for music,
    /// microphone level during a call. Also drives the small corner bars on the music card and the call meter.
    /// </summary>
    private void WaveTick()
    {
        bool compactWave = _state == IslandState.Compact && (_activity == Activity.Music || _activity == Activity.Call);
        bool miniWave = _state == IslandState.Expanded && _page == IslandPage.Music && _media.IsPlaying;
        bool callMeter = _state == IslandState.Expanded && _page == IslandPage.Call;
        if (!compactWave && !miniWave && !callMeter) return;

        bool fromMic = callMeter || (compactWave && _activity == Activity.Call);

        float peak;
        if (fromMic)
        {
            peak = _micMuted ? 0f : _audio.ReadMicPeak();
            if (peak < 0) peak = 0f;
        }
        else
        {
            peak = _media.IsPlaying ? _audio.ReadOutputPeak() : 0f;
            if (peak < 0) peak = (float)(0.25 + Random.Shared.NextDouble() * 0.6); // meter unavailable: gentle fake motion
        }

        Array.Copy(_wave, 1, _wave, 0, _wave.Length - 1);
        _wave[^1] = peak;

        double Level(float v) => Math.Min(1.0, Math.Pow(v, 0.55) * 1.15);

        if (compactWave)
        {
            for (int i = 0; i < _barScales.Count; i++)
                _barScales[i].ScaleY = 0.15 + 0.85 * Level(_wave[i]);
        }

        if (miniWave)
        {
            for (int i = 0; i < _miniScales.Count; i++)
                _miniScales[i].ScaleY = 0.2 + 0.8 * Level(_wave[_wave.Length - _miniScales.Count + i]);
        }

        if (callMeter)
            CallMeterFill.Width = CallMeterTrack.ActualWidth * Level(peak);
    }

    private void OnTimerCompleted()
    {
        System.Media.SystemSounds.Exclamation.Play();

        // pop open on the Timer page and flash the glow orange
        ShowPage(IslandPage.Timer, remember: false);
        RefreshActivity(force: true);
        SetState(IslandState.Expanded);
        ScheduleCollapse(5000);

        Glow.BeginAnimation(DropShadowEffect.ColorProperty,
            new ColorAnimation(Color.FromRgb(0xFF, 0x9F, 0x0A), TimeSpan.FromMilliseconds(150)));
        var pulse = new DoubleAnimation(0.15, 0.95, TimeSpan.FromMilliseconds(450))
        {
            AutoReverse = true,
            RepeatBehavior = new RepeatBehavior(6),
            FillBehavior = FillBehavior.Stop,
        };
        pulse.Completed += (_, _) =>
        {
            ApplyAccent(_accentColor);
            UpdateGlow();
        };
        Glow.BeginAnimation(DropShadowEffect.OpacityProperty, pulse);
    }

    private void ApplySettings()
    {
        _monitor.SetSensorsEnabled(App.Settings.HardwareSensors);
        if (!App.Settings.CallDetection && _call != null) EndCall();
        RefreshActivity(force: true);
    }

    // ------------------------------------------------------------------ media

    private void OnMediaChanged()
    {
        UpdateMediaUi();
        RefreshActivity();
    }

    private void OnTrackChanged()
    {
        // peek: pop open for a moment when the song changes
        if (_state == IslandState.Drop || !_media.IsPlaying || _call != null) return;
        if (_state != IslandState.Expanded) ShowPage(IslandPage.Music, remember: false);
        SetState(IslandState.Expanded);
        ScheduleCollapse(3500);
    }

    private void UpdateMediaUi()
    {
        bool has = _media.HasMedia;
        TitleText.Text = has
            ? (string.IsNullOrWhiteSpace(_media.Title) ? "Unknown title" : _media.Title)
            : "Nothing playing";
        ArtistText.Text = has ? _media.Artist : "Drag a file to the top to hold it";

        CompactArt.ImageSource = _media.Art;
        ExpArt.ImageSource = _media.Art;
        PlayPauseBtn.Content = _media.IsPlaying ? "\uE769" : "\uE768";

        if (!ReferenceEquals(_accentSource, _media.Art))
        {
            _accentSource = _media.Art;
            ApplyAccent(_media.Art != null ? AverageColor(_media.Art) : DefaultAccent);
        }

        UpdateGlow();
    }

    private void UpdateGlow()
    {
        Glow.BeginAnimation(DropShadowEffect.OpacityProperty,
            new DoubleAnimation(_media.IsPlaying ? 0.6 : 0.0, TimeSpan.FromMilliseconds(400)));
    }

    private void ApplyAccent(Color c)
    {
        _accentColor = c;
        Resources["AccentBrush"] = new SolidColorBrush(c);
        Pill.BorderBrush = new SolidColorBrush(Color.FromArgb(0x55, c.R, c.G, c.B));
        Glow.BeginAnimation(DropShadowEffect.ColorProperty,
            new ColorAnimation(c, TimeSpan.FromMilliseconds(400)));
    }

    /// <summary>Saturation-weighted average of the album art, brightened so it glows on black.</summary>
    private static Color AverageColor(BitmapSource source)
    {
        try
        {
            var scaled = new TransformedBitmap(source,
                new ScaleTransform(16.0 / source.PixelWidth, 16.0 / source.PixelHeight));
            var converted = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
            int stride = converted.PixelWidth * 4;
            var pixels = new byte[converted.PixelHeight * stride];
            converted.CopyPixels(pixels, stride, 0);

            double r = 0, g = 0, b = 0, total = 0;
            for (int i = 0; i + 3 < pixels.Length; i += 4)
            {
                byte pb = pixels[i], pg = pixels[i + 1], pr = pixels[i + 2];
                int max = Math.Max(pr, Math.Max(pg, pb));
                int min = Math.Min(pr, Math.Min(pg, pb));
                if (max < 40) continue;            // ignore near-black
                double weight = 1 + (max - min);   // favour colourful pixels
                r += pr * weight; g += pg * weight; b += pb * weight; total += weight;
            }

            if (total <= 0) return DefaultAccent;
            r /= total; g /= total; b /= total;

            double peak = Math.Max(r, Math.Max(g, b));
            if (peak < 200 && peak > 0)
            {
                double k = 200.0 / peak;
                r = Math.Min(255, r * k); g = Math.Min(255, g * k); b = Math.Min(255, b * k);
            }
            return Color.FromRgb((byte)r, (byte)g, (byte)b);
        }
        catch
        {
            return DefaultAccent;
        }
    }

    // ------------------------------------------------------------------ main tick

    private void OnTick()
    {
        _clock.Update();
        RefreshActivity();

        if (_state == IslandState.Idle)
            IdlePanel.Text = DateTime.Now.ToString("h:mm  ·  ddd, d MMM").ToUpperInvariant();

        if (_activity is Activity.Timer or Activity.Charging or Activity.Call)
            UpdateActivityText();

        if (_state == IslandState.Expanded)
        {
            if (_page == IslandPage.Music) UpdateProgress();
            else if (_page == IslandPage.Timer) UpdateTimerPage();
            else if (_page == IslandPage.Call) UpdateCallPage();
        }
    }

    private void UpdateProgress()
    {
        var duration = _media.Duration;
        if (_media.HasMedia && duration.TotalSeconds > 1)
        {
            var pos = _media.GetPosition();
            double ratio = Math.Clamp(pos.TotalSeconds / duration.TotalSeconds, 0, 1);
            ProgressFill.Width = ProgressTrack.ActualWidth * ratio;
            ElapsedText.Text = FormatTime(pos);
            TotalText.Text = "-" + FormatTime(duration > pos ? duration - pos : TimeSpan.Zero);
        }
        else
        {
            ProgressFill.Width = 0;
            ElapsedText.Text = "";
            TotalText.Text = "";
        }
    }

    private static string FormatTime(TimeSpan t) => $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    private static string FormatClock(TimeSpan t) =>
        t.TotalHours >= 1
            ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}"
            : $"{t.Minutes:00}:{t.Seconds:00}";

    // ------------------------------------------------------------------ pill interaction

    private void Pill_MouseEnter(object sender, MouseEventArgs e)
    {
        _mouseOver = true;
        _collapseTimer.Stop();
    }

    private void Pill_MouseLeave(object sender, MouseEventArgs e)
    {
        _mouseOver = false;
        if (_state == IslandState.Expanded) ScheduleCollapse(1200);
    }

    private void Pill_Click(object sender, MouseButtonEventArgs e)
    {
        switch (_state)
        {
            case IslandState.Idle:
            case IslandState.Compact:
                ShowPage(PageToOpen(), remember: false);
                SetState(IslandState.Expanded);
                break;
            case IslandState.Expanded:
                // only the strip along the top collapses it, so taps on the timer or stats do not
                if (e.GetPosition(Pill).Y < 40) SetState(RestState());
                break;
        }
    }

    private IslandPage PageToOpen()
    {
        if (_call != null) return IslandPage.Call;
        if (_activity == Activity.Timer) return IslandPage.Timer;
        if (_activity == Activity.Charging) return IslandPage.System;
        if (_prefPage == IslandPage.Music && !_media.HasMedia) return IslandPage.System;
        return _prefPage;
    }

    private void Quit_Click(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    private void Settings_Click(object sender, RoutedEventArgs e) => OpenSettings();

    private void OpenSettings()
    {
        if (_settingsWindow is { IsLoaded: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void PlayPause_Click(object sender, RoutedEventArgs e) => _ = _media.TogglePlayPauseAsync();
    private void Next_Click(object sender, RoutedEventArgs e) => _ = _media.NextAsync();
    private void Prev_Click(object sender, RoutedEventArgs e) => _ = _media.PreviousAsync();

    // ------------------------------------------------------------------ pages

    private void MusicTab_Click(object sender, RoutedEventArgs e) => ShowPage(IslandPage.Music, remember: true);
    private void TimerTab_Click(object sender, RoutedEventArgs e) => ShowPage(IslandPage.Timer, remember: true);
    private void SystemTab_Click(object sender, RoutedEventArgs e) => ShowPage(IslandPage.System, remember: true);

    private void CallTab_Click(object sender, RoutedEventArgs e) => ShowPage(IslandPage.Call, remember: false);

    private void ShowPage(IslandPage page, bool remember)
    {
        if (page == IslandPage.Call && _call == null) page = IslandPage.Music;
        if (remember && page != IslandPage.Call) _prefPage = page;
        bool changed = page != _page;
        _page = page;

        MusicPage.Visibility = page == IslandPage.Music ? Visibility.Visible : Visibility.Collapsed;
        CallPage.Visibility = page == IslandPage.Call ? Visibility.Visible : Visibility.Collapsed;
        TimerPage.Visibility = page == IslandPage.Timer ? Visibility.Visible : Visibility.Collapsed;
        SystemPage.Visibility = page == IslandPage.System ? Visibility.Visible : Visibility.Collapsed;
        MusicTab.Tag = page == IslandPage.Music ? "on" : null;
        CallTab.Tag = page == IslandPage.Call ? "on" : null;
        TimerTab.Tag = page == IslandPage.Timer ? "on" : null;
        SystemTab.Tag = page == IslandPage.System ? "on" : null;

        if (changed)
        {
            UIElement el = page switch
            {
                IslandPage.Music => MusicPage,
                IslandPage.Call => CallPage,
                IslandPage.Timer => TimerPage,
                _ => SystemPage,
            };
            el.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
        }

        if (page == IslandPage.System) _ = UpdateStatsAsync();
        if (page == IslandPage.Timer) UpdateTimerPage();
        if (page == IslandPage.Call) UpdateCallPage();
    }

    // ------------------------------------------------------------------ meeting calls

    private static TimeSpan CallElapsed(CallInfo call)
    {
        var t = DateTime.Now - call.StartedLocal;
        return t < TimeSpan.Zero ? TimeSpan.Zero : t;
    }

    /// <summary>
    /// Every two seconds: is a meeting app using the microphone? Some apps let go of the mic for a moment
    /// when you mute, so a call only ends after it has been gone for ten seconds.
    /// </summary>
    private void PollCall()
    {
        if (!App.Settings.CallDetection)
        {
            if (_call != null) EndCall();
            return;
        }

        if (_calls.Detect() is CallInfo info)
        {
            _lastCallSeen = DateTime.UtcNow;

            if (_call is CallInfo current && current.AppName == info.AppName)
            {
                _call = info with { StartedLocal = current.StartedLocal }; // keep the original start time
            }
            else
            {
                _call = info;
                CallTab.Visibility = Visibility.Visible;
                RefreshActivity(force: true);
            }

            _micMuted = _audio.IsMicMuted() ?? _micMuted; // stay in sync if you muted with a keyboard key
        }
        else if (_call != null && DateTime.UtcNow - _lastCallSeen > TimeSpan.FromSeconds(10))
        {
            EndCall();
        }
    }

    private void EndCall()
    {
        _call = null;
        CallTab.Visibility = Visibility.Collapsed;

        if (_weMutedMic)
        {
            _audio.SetMicMuted(false); // we muted it, so we give it back
            _weMutedMic = false;
        }
        _micMuted = false;

        if (_page == IslandPage.Call) ShowPage(_prefPage, remember: false);
        RefreshActivity(force: true);
    }

    private void UpdateCallPage()
    {
        if (_call is not CallInfo call) return;

        CallAppText.Text = call.AppName;
        CallSubText.Text = (call.IsBrowser ? "Microphone in use" : "In a call")
                           + " · " + FormatTime(CallElapsed(call))
                           + (_micMuted ? " · muted" : "");
        CallSubText.Foreground = _micMuted ? RedBrush : GreenBrush;
        MuteBtn.Content = _micMuted ? "Unmute mic" : "Mute mic";
        OpenAppBtn.Content = "Open " + call.AppName;
    }

    private void MuteMic_Click(object sender, RoutedEventArgs e)
    {
        bool target = !_micMuted;
        if (!_audio.SetMicMuted(target)) return;

        _micMuted = target;
        _weMutedMic = target;
        UpdateCallPage();
        UpdateActivityText();
    }

    private void OpenCallApp_Click(object sender, RoutedEventArgs e)
    {
        if (_call is not CallInfo call) return;

        foreach (var name in call.Processes)
        {
            foreach (var process in System.Diagnostics.Process.GetProcessesByName(name))
            {
                try
                {
                    // an app that is only in the tray has no window to show
                    if (process.MainWindowHandle != IntPtr.Zero && Native.BringToFront(process.MainWindowHandle))
                        return;
                }
                catch
                {
                    // the process ended while we looked at it
                }
                finally
                {
                    process.Dispose();
                }
            }
        }
    }

    // ------------------------------------------------------------------ timer page

    private void ModeTimer_Click(object sender, RoutedEventArgs e)
    {
        _clock.SetMode(ClockMode.Countdown);
        AfterTimerChange();
    }

    private void ModeStopwatch_Click(object sender, RoutedEventArgs e)
    {
        _clock.SetMode(ClockMode.Stopwatch);
        AfterTimerChange();
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out int minutes))
        {
            _clock.SetMode(ClockMode.Countdown);
            _clock.SetLength(TimeSpan.FromMinutes(minutes));
            _clock.Start();
            AfterTimerChange();
        }
    }

    private void TimerStart_Click(object sender, RoutedEventArgs e)
    {
        _clock.StartPause();
        AfterTimerChange();
    }

    private void TimerReset_Click(object sender, RoutedEventArgs e)
    {
        _clock.Reset();
        AfterTimerChange();
    }

    private void AfterTimerChange()
    {
        UpdateTimerPage();
        RefreshActivity();
        UpdateActivityText();
    }

    private void UpdateTimerPage()
    {
        bool stopwatch = _clock.Mode == ClockMode.Stopwatch;
        TimerDisplay.Text = FormatClock(_clock.Display);
        TimerDisplay.Foreground = _clock.IsFinished ? RedBrush : OrangeBrush;
        TimerStartBtn.Content = _clock.Running ? "\uE769" : "\uE768";
        ModeTimerBtn.Tag = stopwatch ? null : "on";
        ModeStopwatchBtn.Tag = stopwatch ? "on" : null;
        PresetPanel.Visibility = stopwatch ? Visibility.Collapsed : Visibility.Visible;
    }

    // ------------------------------------------------------------------ system page

    /// <summary>Samples on a background thread, only while the System page is actually visible.</summary>
    private async Task UpdateStatsAsync()
    {
        if (_sampling || _state != IslandState.Expanded || _page != IslandPage.System) return;
        _sampling = true;
        try
        {
            var snap = await Task.Run(() => _monitor.Sample());
            ApplySnapshot(snap);
        }
        catch
        {
            // a counter hiccup should never crash the island
        }
        finally
        {
            _sampling = false;
        }
    }

    private void ApplySnapshot(SystemSnapshot s)
    {
        CpuPct.Text = $"{s.CpuPercent:0}%";
        SetRing(CpuRing, s.CpuPercent);

        var cpuParts = new List<string>();
        if (s.CpuGhz > 0) cpuParts.Add($"{s.CpuGhz:0.00} GHz");
        if (s.CpuTempC is double cpuTemp) cpuParts.Add($"{cpuTemp:0}°C");
        CpuFreq.Text = string.Join(" · ", cpuParts);

        if (s.HasGpu)
        {
            GpuPct.Text = $"{s.GpuPercent:0}%";
            SetRing(GpuRing, s.GpuPercent);
            GpuCaption.Text = s.GpuTempC is double gpuTemp ? $"{gpuTemp:0}°C · 3D load" : "3D load";
        }
        else
        {
            GpuPct.Text = "--";
            SetRing(GpuRing, 0);
            GpuCaption.Text = "not available";
        }

        FanText.Text = s.FanRpm is int rpm ? $"{rpm} RPM" : "--";
        FanLabel.Text = s.FanRpm != null ? "Fan" : "Fan · not detected";

        // the optional add-on: a hint that explains how to turn it on
        _sensorStatus = s.Sensors;
        switch (s.Sensors)
        {
            case SensorStatus.Disabled:
                TempHint.Text = "Temperature and fan: turn on in Settings";
                TempHint.Visibility = Visibility.Visible;
                break;
            case SensorStatus.NeedsAdmin:
                TempHint.Text = "Sensors need permission: click to restart as administrator";
                TempHint.Visibility = Visibility.Visible;
                break;
            default:
                TempHint.Visibility = Visibility.Collapsed;
                break;
        }

        RamText.Text = $"{s.MemoryUsedGb:0.0} / {s.MemoryTotalGb:0} GB";
        BatteryText.Text = s.HasBattery
            ? $"{s.BatteryPercent}%" + (s.Charging ? " · charging" : "")
            : "Plugged in";
        UptimeText.Text = FormatUptime(s.Uptime);
    }

    private void TempHint_Click(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // do not let the click collapse the island
        if (_sensorStatus == SensorStatus.NeedsAdmin) AppLauncher.TryRestartElevated();
        else if (_sensorStatus == SensorStatus.Disabled) OpenSettings();
    }

    private static void SetRing(System.Windows.Shapes.Ellipse ring, double percent)
    {
        double length = Math.Clamp(percent, 0, 100) / 100.0 * RingUnits;
        ring.Opacity = percent < 1 ? 0 : 1; // hide the round cap dot at 0%
        // round caps add half a stroke-width at each end, so shorten the dash by one unit
        ring.StrokeDashArray = new DoubleCollection { Math.Max(0.01, length - 1), RingUnits };
    }

    private static string FormatUptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{(int)t.TotalHours}h {t.Minutes:00}m";

    // ------------------------------------------------------------------ drop zone

    /// <summary>
    /// Windows has no global "a file is being dragged" event, so we watch the left mouse button:
    /// if it is held down, has travelled some distance, and the cursor lingers near the top-centre
    /// of the screen, we open the drop zone. It can be switched off in Settings.
    /// </summary>
    private void PollDrag()
    {
        if (!App.Settings.DropZone) return;

        bool down = (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0;
        Native.GetCursorPos(out var p);
        var dpi = VisualTreeHelper.GetDpi(this);
        var cursor = new Point(p.X / dpi.DpiScaleX, p.Y / dpi.DpiScaleY);

        if (down && !_wasDown) _downPoint = cursor;

        if (!down)
        {
            _framesInZone = 0;
            // button released with nothing dropped: close the empty drop zone shortly after
            if (_wasDown && _state == IslandState.Drop && !HasHeldItem)
                _dropRevertAt = DateTime.UtcNow.AddMilliseconds(700);
        }
        else if (_state is IslandState.Idle or IslandState.Compact)
        {
            double centre = SystemParameters.PrimaryScreenWidth / 2;
            bool inZone = cursor.Y < 70 && Math.Abs(cursor.X - centre) < 260;
            bool travelled = (cursor - _downPoint).Length > 24;

            if (inZone && travelled)
            {
                if (++_framesInZone > 5) EnterDropWaiting();
            }
            else
            {
                _framesInZone = 0;
            }
        }

        _wasDown = down;

        if (_state == IslandState.Drop && !HasHeldItem && DateTime.UtcNow >= _dropRevertAt)
        {
            _dropRevertAt = DateTime.MaxValue;
            SetState(RestState());
        }
    }

    private bool HasHeldItem => _held.Count > 0 || _heldText != null;

    private static bool HasSupportedDrop(IDataObject data) =>
        data.GetDataPresent(DataFormats.FileDrop) ||
        data.GetDataPresent(DataFormats.Bitmap) ||
        data.GetDataPresent(DataFormats.UnicodeText) ||
        data.GetDataPresent(DataFormats.Text);

    private void EnterDropWaiting()
    {
        _dropRevertAt = DateTime.MaxValue;
        if (_state == IslandState.Drop && HasHeldItem) return; // already holding something
        DropWaiting.Visibility = Visibility.Visible;
        DropHolding.Visibility = Visibility.Collapsed;
        SetState(IslandState.Drop);
    }

    private void Pill_DragEnter(object sender, DragEventArgs e)
    {
        if (App.Settings.DropZone && HasSupportedDrop(e.Data))
        {
            e.Effects = DragDropEffects.Copy;
            EnterDropWaiting();
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void Pill_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = App.Settings.DropZone && HasSupportedDrop(e.Data)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        _dropRevertAt = DateTime.MaxValue;
        e.Handled = true;
    }

    private void Pill_DragLeave(object sender, DragEventArgs e)
    {
        if (_state == IslandState.Drop && !HasHeldItem)
            _dropRevertAt = DateTime.UtcNow.AddMilliseconds(500);
    }

    private void Pill_Drop(object sender, DragEventArgs e)
    {
        e.Handled = true;
        if (e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            _held = files.ToList();
            _heldText = null;
            ShowFileDrop();
        }
        else if (TrySaveDroppedBitmap(e.Data) is string tempImage)
        {
            _held = new List<string> { tempImage };
            _heldText = null;
            ShowFileDrop();
        }
        else if ((e.Data.GetData(DataFormats.UnicodeText) ?? e.Data.GetData(DataFormats.Text)) is string text
                 && !string.IsNullOrWhiteSpace(text))
        {
            _held.Clear();
            _heldText = text;
            ShowTextDrop(text);
        }
        else
        {
            return;
        }

        StatusText.Text = "";
        DropWaiting.Visibility = Visibility.Collapsed;
        DropHolding.Visibility = Visibility.Visible;
        SetState(IslandState.Drop);
    }

    private void ShowFileDrop()
    {
        FileText.Text = _held.Count == 1 ? Path.GetFileName(_held[0]) : $"{_held.Count} files";

        if (_held.Count == 1 && IsImage(_held[0]))
        {
            SetDropButtons(
                ("Photos", "\uEB9F", "#0A84FF", "#FFFFFF", AppIcon(Native.GetAssociatedExecutable(".jpg") ?? _held[0]), OpenFirstFile_Click),
                ("Paint", "\uE790", "#FF6B35", "#FFFFFF", AppIcon(Path.Combine(Environment.SystemDirectory, "mspaint.exe")), OpenInPaint_Click),
                ("Convert", "\uE8AB", "#BF5AF2", "#FFFFFF", null, Convert_Click),
                ("Desktop", "\uE8F4", "#3A3A3C", "#FFFFFF", null, ToDesktop_Click),
                ("Copy", "\uE8C8", "#3A3A3C", "#FFFFFF", null, CopyImage_Click),
                ("Clear", "\uE711", "#2C2C2E", "#CCFFFFFF", null, Clear_Click));
        }
        else if (_held.Count == 1 && File.Exists(_held[0]))
        {
            SetDropButtons(
                ("Open", "\uE8E5", "#0A84FF", "#FFFFFF", AppIcon(Native.GetAssociatedExecutable(Path.GetExtension(_held[0])) ?? _held[0]), OpenFirstFile_Click),
                ("Apps", "\uE8AC", "#5E5CE6", "#FFFFFF", null, OpenWith_Click),
                ("Desktop", "\uE8F4", "#3A3A3C", "#FFFFFF", null, ToDesktop_Click),
                ("Copy path", "\uE8C8", "#3A3A3C", "#FFFFFF", null, CopyPath_Click),
                ("Clear", "\uE711", "#2C2C2E", "#CCFFFFFF", null, Clear_Click));
        }
        else
        {
            var buttons = new List<(string Label, string Glyph, string BgHex, string FgHex, BitmapSource? Icon, RoutedEventHandler Handler)>
            {
                ("Desktop", "\uE8F4", "#0A84FF", "#FFFFFF", null, ToDesktop_Click),
            };
            if (_held.Any(IsImage)) buttons.Add(("Convert", "\uE8AB", "#BF5AF2", "#FFFFFF", null, Convert_Click));
            buttons.Add(("Copy path", "\uE8C8", "#3A3A3C", "#FFFFFF", null, CopyPath_Click));
            buttons.Add(("Clear", "\uE711", "#2C2C2E", "#CCFFFFFF", null, Clear_Click));
            SetDropButtons(buttons.ToArray());
        }
    }

    private void ShowTextDrop(string text)
    {
        string trimmed = text.Trim();
        bool isUrl = Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)
                     && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

        string preview = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (preview.Length > 42) preview = preview[..42] + "…";
        FileText.Text = isUrl ? preview : $"\"{preview}\"";

        var notepadIcon = AppIcon(Path.Combine(Environment.SystemDirectory, "notepad.exe"));
        var whatsappIcon = AppIcon(Native.GetAssociatedExecutable("whatsapp"));

        if (isUrl)
        {
            var browserIcon = AppIcon(Native.GetAssociatedExecutable("https"));
            SetDropButtons(
                ("Open", "\uE774", "#0A84FF", "#FFFFFF", browserIcon, OpenUrl_Click),
                ("WhatsApp", "\uE8BD", "#25D366", "#FFFFFF", whatsappIcon, TextWhatsApp_Click),
                ("Notepad", "\uE70B", "#FFD60A", "#1C1C1E", notepadIcon, TextNotepad_Click),
                ("Copy", "\uE8C8", "#3A3A3C", "#FFFFFF", null, TextCopy_Click),
                ("Clear", "\uE711", "#2C2C2E", "#CCFFFFFF", null, Clear_Click));
        }
        else
        {
            SetDropButtons(
                ("Notepad", "\uE70B", "#FFD60A", "#1C1C1E", notepadIcon, TextNotepad_Click),
                ("WhatsApp", "\uE8BD", "#25D366", "#FFFFFF", whatsappIcon, TextWhatsApp_Click),
                ("Save .txt", "\uE74E", "#0A84FF", "#FFFFFF", null, TextSave_Click),
                ("Copy", "\uE8C8", "#3A3A3C", "#FFFFFF", null, TextCopy_Click),
                ("Clear", "\uE711", "#2C2C2E", "#CCFFFFFF", null, Clear_Click));
        }
    }

    private static BitmapSource? AppIcon(string? path) =>
        string.IsNullOrWhiteSpace(path) ? null : Native.GetFileIcon(path);

    private void SetDropButtons(params (string Label, string Glyph, string BgHex, string FgHex, BitmapSource? Icon, RoutedEventHandler Handler)[] items)
    {
        DropActions.Children.Clear();
        var iconFont = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets");
        var textFont = new FontFamily("Segoe UI");

        foreach (var (label, glyph, bgHex, fgHex, icon, handler) in items)
        {
            var bg = Frozen((Color)ColorConverter.ConvertFromString(bgHex));
            var fg = Frozen((Color)ColorConverter.ConvertFromString(fgHex));

            var stack = new StackPanel
            {
                Width = 64,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            stack.Children.Add(new TextBlock
            {
                Text = label,
                Foreground = Frozen(Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF)),
                FontFamily = textFont,
                FontSize = 10.5,
                HorizontalAlignment = HorizontalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 0, 4),
            });

            UIElement tileContent = icon != null
                ? new Image
                {
                    Source = icon,
                    Width = 32,
                    Height = 32,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                }
                : new TextBlock
                {
                    Text = glyph,
                    FontFamily = iconFont,
                    FontSize = 20,
                    Foreground = fg,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };

            stack.Children.Add(new Border
            {
                Width = 44,
                Height = 44,
                CornerRadius = new CornerRadius(12),
                Background = icon != null ? Frozen(Color.FromRgb(0x26, 0x26, 0x28)) : bg,
                Child = tileContent,
            });

            var btn = new Button
            {
                Content = stack,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(2),
                Margin = new Thickness(2, 0, 2, 0),
                Cursor = Cursors.Hand,
                Focusable = false,
                Template = CreateTileTemplate(),
            };
            btn.Click += handler;
            DropActions.Children.Add(btn);
        }
    }

    private static ControlTemplate CreateTileTemplate()
    {
        var template = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border));
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        bd.SetValue(Border.PaddingProperty, new Thickness(2));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        template.VisualTree = bd;

        var hover = new Trigger { Property = IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(OpacityProperty, 0.82));
        template.Triggers.Add(hover);

        var pressed = new Trigger { Property = System.Windows.Controls.Primitives.ButtonBase.IsPressedProperty, Value = true };
        pressed.Setters.Add(new Setter(OpacityProperty, 0.65));
        template.Triggers.Add(pressed);

        return template;
    }

    private static string? TrySaveDroppedBitmap(IDataObject data)
    {
        if (!data.GetDataPresent(DataFormats.Bitmap)) return null;
        try
        {
            if (data.GetData(DataFormats.Bitmap) is not BitmapSource bmp) return null;
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bmp));
            string dest = UniquePath(Path.GetTempPath(), "IslandOne-image.png");
            using var fs = File.Create(dest);
            encoder.Save(fs);
            return dest;
        }
        catch
        {
            return null;
        }
    }

    private void OpenFirstFile_Click(object sender, RoutedEventArgs e)
    {
        if (_held.Count == 0 || !File.Exists(_held[0])) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(_held[0])
            {
                UseShellExecute = true,
            });
            StatusText.Text = "Opened";
        }
        catch
        {
            StatusText.Text = "No default app found";
        }
    }

    private void OpenWith_Click(object sender, RoutedEventArgs e)
    {
        if (_held.Count == 0 || !File.Exists(_held[0]) || _held[0].Contains('"')) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                "rundll32.exe", $"shell32.dll,OpenAs_RunDLL \"{_held[0]}\"")
            {
                UseShellExecute = true,
            });
            StatusText.Text = "Choose an app";
        }
        catch
        {
            StatusText.Text = "Could not open app picker";
        }
    }

    private void OpenInPaint_Click(object sender, RoutedEventArgs e)
    {
        if (_held.Count == 0 || !File.Exists(_held[0]) || _held[0].Contains('"')) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("mspaint.exe", $"\"{_held[0]}\"")
            {
                UseShellExecute = true,
            });
            StatusText.Text = "Opened in Paint";
        }
        catch
        {
            StatusText.Text = "Could not open Paint";
        }
    }

    private void CopyImage_Click(object sender, RoutedEventArgs e)
    {
        if (_held.Count == 0 || !File.Exists(_held[0])) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(_held[0]);
            bmp.EndInit();
            bmp.Freeze();
            Clipboard.SetImage(bmp);
            StatusText.Text = "Image copied";
        }
        catch
        {
            StatusText.Text = "Could not copy image";
        }
    }

    private void OpenUrl_Click(object sender, RoutedEventArgs e)
    {
        if (_heldText == null) return;
        string trimmed = _heldText.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            StatusText.Text = "Unsupported link";
            return;
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri)
            {
                UseShellExecute = true,
            });
            StatusText.Text = "Opened in browser";
        }
        catch
        {
            StatusText.Text = "Could not open link";
        }
    }

    private static bool IsImage(string path) =>
        ImageExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private void ClearHeld()
    {
        _held.Clear();
        _heldText = null;
        _dropRevertAt = DateTime.MaxValue;
        SetState(RestState());
    }

    private void Clear_Click(object sender, RoutedEventArgs e) => ClearHeld();

    private void TextNotepad_Click(object sender, RoutedEventArgs e)
    {
        if (_heldText == null) return;
        try
        {
            string tempFile = UniquePath(Path.GetTempPath(), "IslandOne-note.txt");
            File.WriteAllText(tempFile, _heldText);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("notepad.exe", $"\"{tempFile}\"")
            {
                UseShellExecute = true,
            });
            StatusText.Text = "Opened in Notepad";
        }
        catch
        {
            StatusText.Text = "Could not open Notepad";
        }
    }

    private void TextWhatsApp_Click(object sender, RoutedEventArgs e)
    {
        if (_heldText == null) return;
        try
        {
            string snippet = _heldText.Length > 1500 ? _heldText[..1500] : _heldText;
            string url = "https://wa.me/?text=" + Uri.EscapeDataString(snippet);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true });
            StatusText.Text = "Opening WhatsApp";
        }
        catch
        {
            StatusText.Text = "Could not open WhatsApp";
        }
    }

    private void TextSave_Click(object sender, RoutedEventArgs e)
    {
        if (_heldText == null) return;
        try
        {
            string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            string dest = UniquePath(desktop, "Note.txt");
            File.WriteAllText(dest, _heldText);
            StatusText.Text = $"Saved {Path.GetFileName(dest)}";
        }
        catch
        {
            StatusText.Text = "Could not save file";
        }
    }

    private void TextCopy_Click(object sender, RoutedEventArgs e)
    {
        if (_heldText == null) return;
        try
        {
            Clipboard.SetText(_heldText);
            StatusText.Text = "Text copied";
        }
        catch
        {
            StatusText.Text = "Clipboard is busy, try again";
        }
    }

    private void CopyPath_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(string.Join(Environment.NewLine, _held));
            StatusText.Text = _held.Count == 1 ? "Path copied" : "Paths copied";
        }
        catch
        {
            StatusText.Text = "Clipboard is busy, try again";
        }
    }

    private void ToDesktop_Click(object sender, RoutedEventArgs e)
    {
        string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        int copied = 0, skipped = 0;
        foreach (var file in _held)
        {
            try
            {
                if (!File.Exists(file)) { skipped++; continue; } // folders are not supported yet
                File.Copy(file, UniquePath(desktop, Path.GetFileName(file)));
                copied++;
            }
            catch { skipped++; }
        }
        StatusText.Text = skipped == 0 ? $"Copied {copied} to Desktop" : $"Copied {copied}, skipped {skipped}";
    }

    private void Convert_Click(object sender, RoutedEventArgs e)
    {
        int ok = 0, failed = 0;
        string last = "";
        foreach (var file in _held.Where(IsImage))
        {
            try { last = ConvertImage(file); ok++; }
            catch { failed++; }
        }
        StatusText.Text = failed == 0
            ? (ok == 1 ? $"Saved {Path.GetFileName(last)}" : $"Converted {ok} images")
            : $"Converted {ok}, failed {failed}";
    }

    /// <summary>PNG becomes JPG; every other image becomes PNG. Saved next to the original.</summary>
    private static string ConvertImage(string path)
    {
        bool toJpeg = Path.GetExtension(path).Equals(".png", StringComparison.OrdinalIgnoreCase);

        BitmapFrame frame;
        using (var input = File.OpenRead(path))
        {
            frame = BitmapDecoder.Create(input, BitmapCreateOptions.PreservePixelFormat,
                BitmapCacheOption.OnLoad).Frames[0];
        }

        BitmapEncoder encoder = toJpeg ? new JpegBitmapEncoder { QualityLevel = 92 } : new PngBitmapEncoder();
        encoder.Frames.Add(frame);

        string name = Path.GetFileNameWithoutExtension(path) + (toJpeg ? ".jpg" : ".png");
        string dest = UniquePath(Path.GetDirectoryName(path)!, name);
        using var output = File.Create(dest);
        encoder.Save(output);
        return dest;
    }

    private static string UniquePath(string folder, string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        string candidate = Path.Combine(folder, fileName);
        for (int i = 1; File.Exists(candidate); i++)
            candidate = Path.Combine(folder, $"{stem} ({i}){ext}");
        return candidate;
    }
}
