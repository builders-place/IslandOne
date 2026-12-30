using System.IO;
using System.Windows.Media.Imaging;
using Windows.Media.Control;

namespace IslandOne;

/// <summary>
/// Reads "now playing" info and sends play/pause/next/previous to whatever app
/// Windows considers the current media session (Spotify, browsers, VLC, ...).
/// Events fire on background threads - marshal to the UI thread before touching controls.
/// </summary>
public sealed class MediaService
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _session;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private string _lastTrackKey = "";
    private DateTimeOffset _positionStamp = DateTimeOffset.UtcNow;
    private TimeSpan _position;

    public event Action? Changed;
    public event Action? TrackChanged;

    public bool HasMedia { get; private set; }
    public bool IsPlaying { get; private set; }
    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public BitmapImage? Art { get; private set; }
    public TimeSpan Duration { get; private set; }

    /// <summary>Estimated live position (the OS only reports it occasionally).</summary>
    public TimeSpan GetPosition()
    {
        var pos = _position;
        if (IsPlaying)
            pos += DateTimeOffset.UtcNow - _positionStamp;
        if (pos < TimeSpan.Zero) pos = TimeSpan.Zero;
        if (Duration > TimeSpan.Zero && pos > Duration) pos = Duration;
        return pos;
    }

    public async Task InitAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.CurrentSessionChanged += (_, _) => Attach();
            Attach();
        }
        catch
        {
            // Media APIs unavailable (very old Windows build) - island still works for files.
        }
    }

    private void Attach()
    {
        var next = _manager?.GetCurrentSession();
        if (ReferenceEquals(next, _session))
        {
            _ = RefreshAsync();
            return;
        }

        if (_session != null)
        {
            _session.MediaPropertiesChanged -= OnSessionChanged;
            _session.PlaybackInfoChanged -= OnSessionChanged;
            _session.TimelinePropertiesChanged -= OnSessionChanged;
        }

        _session = next;
        if (_session != null)
        {
            _session.MediaPropertiesChanged += OnSessionChanged;
            _session.PlaybackInfoChanged += OnSessionChanged;
            _session.TimelinePropertiesChanged += OnSessionChanged;
        }
        _ = RefreshAsync();
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        if (ReferenceEquals(sender, _session))
            _ = RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        await _gate.WaitAsync();
        try
        {
            var session = _session;
            if (session == null)
            {
                HasMedia = false;
                IsPlaying = false;
                Title = Artist = "";
                Art = null;
                _lastTrackKey = "";
                Changed?.Invoke();
                return;
            }

            var playback = session.GetPlaybackInfo();
            IsPlaying = playback.PlaybackStatus ==
                        GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            var timeline = session.GetTimelineProperties();
            Duration = timeline.EndTime - timeline.StartTime;
            _position = timeline.Position - timeline.StartTime;
            _positionStamp = timeline.LastUpdatedTime;

            var props = await session.TryGetMediaPropertiesAsync();
            Title = props.Title ?? "";
            Artist = props.Artist ?? "";
            HasMedia = !string.IsNullOrWhiteSpace(Title) || !string.IsNullOrWhiteSpace(Artist);

            string key = Title + "|" + Artist;
            bool trackChanged = key != _lastTrackKey;
            if (trackChanged || Art == null)
                Art = await LoadArtAsync(props);
            _lastTrackKey = key;

            Changed?.Invoke();
            if (trackChanged && HasMedia)
                TrackChanged?.Invoke();
        }
        catch
        {
            // A player can disappear mid-read; the next event will refresh us.
        }
        finally
        {
            _gate.Release();
        }
    }

    private static async Task<BitmapImage?> LoadArtAsync(GlobalSystemMediaTransportControlsSessionMediaProperties props)
    {
        try
        {
            if (props.Thumbnail == null) return null;

            using var randomAccess = await props.Thumbnail.OpenReadAsync();
            using var stream = randomAccess.AsStreamForRead();
            var memory = new MemoryStream();
            await stream.CopyToAsync(memory);
            memory.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = memory;
            bmp.EndInit();
            bmp.Freeze(); // frozen images can be used from the UI thread
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try { if (_session != null) await _session.TryTogglePlayPauseAsync(); } catch { }
    }

    public async Task NextAsync()
    {
        try { if (_session != null) await _session.TrySkipNextAsync(); } catch { }
    }

    public async Task PreviousAsync()
    {
        try { if (_session != null) await _session.TrySkipPreviousAsync(); } catch { }
    }
}
