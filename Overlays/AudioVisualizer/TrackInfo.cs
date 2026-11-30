using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AudioVisualizer;

public sealed class TrackInfo : IDisposable
{
    private const long  HideAfterPausedMs = 5000;
    private const float MediaFadeMs       = 300f;

    private const int SourceIconSize = 16;

    private static readonly Image? SpotifyIcon = LoadIcon("Spotify.png");

    private static Image? LoadIcon(string file)
    {
        using var stream = typeof(TrackInfo).Assembly.GetManifestResourceStream($"AudioVisualizer.icons.{file}");
        if (stream is null) return null;

        using var source = Image.FromStream(stream);
        var icon = new Bitmap(SourceIconSize, SourceIconSize);
        using var g = Graphics.FromImage(icon);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode   = PixelOffsetMode.HighQuality;
        g.DrawImage(source, 0, 0, SourceIconSize, SourceIconSize);
        return icon;
    }

    private const float MarqueeSpeedPxPerFrame = 0.5f;
    private const float MarqueeInitialWait     = 90f;
    private const float MarqueeLoopGap         = 60f;

    private float  _marqueeOffset;
    private float  _marqueeWait;
    private string _lastMarqueeText = "";
    private bool   _marqueeActive;
    private float  _marqueeFullWidth;

    private TimeSpan _positionAnchor  = TimeSpan.Zero;
    private TimeSpan _mediaDuration   = TimeSpan.Zero;
    private DateTime _anchorSetAt     = DateTime.MinValue;
    private const double SeekThresholdSeconds = 2.5;

    private readonly Action                     _redraw;
    private readonly System.Windows.Forms.Timer _mediaTimer;
    private VisualizerSettings                  _settings;

    private GlobalSystemMediaTransportControlsSessionManager? _mediaManager;
    private bool    _isRefreshingMedia;
    private string? _coverTrack;
    private bool    _coverFailed;
    private bool _isPlaying;
    private long _lastPlayingTick;

    private float _mediaFade;
    private long  _mediaFadeTick;

    private readonly Font _mediaFont = new("Segoe UI", 10, FontStyle.Bold);

    private MediaSnapshot  _media = MediaSnapshot.Empty;
    private MediaSnapshot? _previousMedia;
    private float          _previousMarqueeOffset;
    private float          _switchFade = 1f;
    private bool           _isDisposed;

    // checks what's playing every second
    public TrackInfo(VisualizerSettings settings, Action redraw)
    {
        _settings = settings;
        _redraw   = redraw;

        _mediaTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _mediaTimer.Tick += async (_, _) => await RefreshMediaAsync();
        _mediaTimer.Start();
    }

    public bool NeedsFrames => IsMediaShown && _marqueeActive || IsMediaFading;

    public void ApplySettings(VisualizerSettings settings)
    {
        _settings = settings;

        _marqueeActive   = false;
        _marqueeOffset   = 0f;
        _marqueeWait     = 0f;
        _lastMarqueeText = "";

        if (!settings.Mediainfo) SetMedia(MediaSnapshot.Empty);
    }

    // old and new track fade
    public void Draw(Graphics g, int width, int height)
    {
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;

        UpdateMediaFade(_settings.Mediainfo && IsMediaShown);
        if (_mediaFade <= 0f) return;

        if (_previousMedia is not null)
            DrawMediaLayer(g, width, height, _previousMedia, _mediaFade * (1f - _switchFade), current: false);
        DrawMediaLayer(g, width, height, _media, _mediaFade * _switchFade, current: true);
    }

    public void UpdateMarquee(float frameStep)
    {
        if (!_marqueeActive) return;

        if (_marqueeWait < MarqueeInitialWait) { _marqueeWait += frameStep; return; }

        _marqueeOffset += MarqueeSpeedPxPerFrame * frameStep;

        if (_marqueeOffset >= _marqueeFullWidth + MarqueeLoopGap)
        {
            _marqueeOffset = 0f;
            _marqueeWait   = 0f;
        }
    }

    private void DrawMediaLayer(Graphics g, int width, int height, MediaSnapshot media, float opacity, bool current)
    {
        if (opacity <= 0f) return;

        using var text = new SolidBrush(Color.FromArgb((int)(opacity * 255), Color.White));
        using var fade = opacity < 1f ? new ImageAttributes() : null;
        fade?.SetColorMatrix(new ColorMatrix { Matrix33 = opacity });

        DrawMediaInfo(g, width, height, media, text, fade, current);
        if (current) DrawProgressBar(g, width, height, text);
    }

    // fade
    private void UpdateMediaFade(bool shown)
    {
        long  now  = Environment.TickCount64;
        float step = Math.Min(now - _mediaFadeTick, 50) / MediaFadeMs;
        _mediaFadeTick = now;
        _mediaFade     = Math.Clamp(_mediaFade + (shown ? step : -step), 0f, 1f);

        if (_previousMedia is null) return;
        _switchFade = Math.Min(1f, _switchFade + step);
        if (_switchFade >= 1f) DropPreviousMedia();
    }

    private bool IsMediaFading => _mediaFade is > 0f and < 1f || _previousMedia is not null;

    private bool IsMediaShown => Environment.TickCount64 - _lastPlayingTick <= HideAfterPausedMs;

    private static void DrawImage(Graphics g, Image image, Rectangle dest, ImageAttributes? fade)
    {
        if (fade is null) g.DrawImage(image, dest);
        else              g.DrawImage(image, dest, 0, 0, image.Width, image.Height, GraphicsUnit.Pixel, fade);
    }

    // cover, spotify icon and the title that scrolls
    private void DrawMediaInfo(Graphics g, int width, int height, MediaSnapshot media, Brush text, ImageAttributes? fade, bool current)
    {
        if (string.IsNullOrWhiteSpace(media.Title)) return;

        const int margin  = 10;
        const int artSize = 48;
        int textX = margin;
        int textY = height - 60;

        if (media.AlbumArt is not null)
        {
            DrawImage(g, media.AlbumArt, new Rectangle(textX, height - 80, artSize, artSize), fade);
            textX += artSize + 10;
        }

        if (_settings.Showsourceicon && SpotifyIcon is not null &&
            media.SourceApp?.Contains("Spotify", StringComparison.OrdinalIgnoreCase) == true)
        {
            DrawImage(g, SpotifyIcon, new Rectangle(textX, textY + (_mediaFont.Height - SourceIconSize) / 2, SourceIconSize, SourceIconSize), fade);
            textX += SourceIconSize + 6;
        }

        if (!_settings.Showtitle) return;

        string title         = string.IsNullOrWhiteSpace(media.Artist)
            ? media.Title!
            : $"{media.Title} - {media.Artist}";
        int   availableWidth = Math.Max(50, width - textX - margin);
        float textWidth      = g.MeasureString(title, _mediaFont).Width;
        var   titleArea      = new RectangleF(textX, textY - 2, availableWidth, _mediaFont.Height + 4);

        if (!current)
        {
            var clip = g.Clip;
            g.SetClip(titleArea);
            g.DrawString(title, _mediaFont, text, textX - _previousMarqueeOffset, textY);
            g.Clip = clip;
            return;
        }

        if (textWidth <= availableWidth)
        {
            if (_lastMarqueeText != title) _lastMarqueeText = title;
            _marqueeActive = false;
            _marqueeOffset = 0f;
            _marqueeWait   = 0f;
            g.DrawString(title, _mediaFont, text, textX, textY);
        }
        else
        {
            if (title != _lastMarqueeText)
            {
                _lastMarqueeText = title;
                _marqueeOffset   = 0f;
                _marqueeWait     = 0f;
            }

            _marqueeActive    = true;
            _marqueeFullWidth = textWidth;

            var savedClip = g.Clip;
            g.SetClip(titleArea);
            g.DrawString(title, _mediaFont, text, textX - _marqueeOffset, textY);
            g.Clip = savedClip;
        }
    }

    private void DrawProgressBar(Graphics g, int width, int height, Brush bar)
    {
        if (!_settings.Showprogressbar) return;

        if (_mediaDuration.TotalSeconds <= 0 || _anchorSetAt == DateTime.MinValue) return;

        TimeSpan current  = _isPlaying ? _positionAnchor + (DateTime.UtcNow - _anchorSetAt) : _positionAnchor;
        double   fraction = Math.Clamp(current.TotalSeconds / _mediaDuration.TotalSeconds, 0.0, 1.0);

        int barW = (int)(width * fraction);
        if (barW <= 0) return;

        g.FillRectangle(bar, 0, height - 3, barW, 3);
    }

    // spotify first if not then whatever windows has to offer, i love it fighting with anything i have open on youtube
    private async Task RefreshMediaAsync()
    {
        if (_isDisposed || _isRefreshingMedia || !_settings.Mediainfo) return;
        _isRefreshingMedia = true;
        try
        {
            _mediaManager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            var session = FindPlayingSpotifySession(_mediaManager) ?? _mediaManager.GetCurrentSession();

            if (session is null) { SetMedia(MediaSnapshot.Empty); return; }

            var props = await session.TryGetMediaPropertiesAsync();
            if (props is null) { SetMedia(MediaSnapshot.Empty); return; }

            string track = $"{session.SourceAppUserModelId}\n{props.Title}\n{props.Artist}";
            Image? albumArt;
            if (track == _coverTrack && (_media.AlbumArt is not null || _coverFailed))
            {
                albumArt = _media.AlbumArt;
            }
            else
            {
                _coverTrack  = track;
                _coverFailed = false;
                albumArt     = await LoadCoverAsync(props);
            }

            try
            {
                var      timeline    = session.GetTimelineProperties();
                TimeSpan newPosition = timeline.Position;
                TimeSpan newDuration = timeline.EndTime - timeline.StartTime;
                bool     playing     = session.GetPlaybackInfo().PlaybackStatus ==
                                       GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

                _mediaDuration = newDuration;

                if (_anchorSetAt == DateTime.MinValue || !playing || !_isPlaying)
                {
                    _positionAnchor = newPosition;
                    _anchorSetAt    = DateTime.UtcNow;
                }
                else
                {
                    TimeSpan estimate = _positionAnchor + (DateTime.UtcNow - _anchorSetAt);
                    double   diffSecs = Math.Abs((newPosition - estimate).TotalSeconds);

                    if (diffSecs > SeekThresholdSeconds)
                    {
                        _positionAnchor = newPosition;
                        _anchorSetAt    = DateTime.UtcNow;
                    }
                }

                _isPlaying = playing;
                if (playing) _lastPlayingTick = Environment.TickCount64;
            }
            catch { }

            SetMedia(new MediaSnapshot(
                string.IsNullOrWhiteSpace(props.Title)  ? null : props.Title,
                string.IsNullOrWhiteSpace(props.Artist) ? null : props.Artist,
                session.SourceAppUserModelId,
                albumArt));
        }
        catch
        {
            _mediaManager = null;
            SetMedia(MediaSnapshot.Empty);
        }
        finally
        {
            _isRefreshingMedia = false;
            if (!_isDisposed) _redraw();
        }
    }

    private async Task<Image?> LoadCoverAsync(GlobalSystemMediaTransportControlsSessionMediaProperties props)
    {
        if (props.Thumbnail is null) return null;
        try
        {
            using var stream = await props.Thumbnail.OpenReadAsync();
            using var reader = new DataReader(stream);
            var bytes = new byte[await reader.LoadAsync((uint)stream.Size)];
            reader.ReadBytes(bytes);
            using var temp = Image.FromStream(new MemoryStream(bytes));
            return new Bitmap(temp);
        }
        catch
        {
            _coverFailed = true;
            return null;
        }
    }

    private static GlobalSystemMediaTransportControlsSession? FindPlayingSpotifySession(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        foreach (var s in manager.GetSessions())
            if (!string.IsNullOrWhiteSpace(s.SourceAppUserModelId) &&
                s.SourceAppUserModelId.Contains("Spotify", StringComparison.OrdinalIgnoreCase) &&
                s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                return s;
        return null;
    }

    // fade on song change
    private void SetMedia(MediaSnapshot snapshot)
    {
        bool empty    = ReferenceEquals(snapshot, MediaSnapshot.Empty);
        bool newTrack = !empty && _mediaFade > 0f && !string.IsNullOrWhiteSpace(_media.Title) &&
                        (snapshot.Title, snapshot.Artist, snapshot.SourceApp) != (_media.Title, _media.Artist, _media.SourceApp);

        if (newTrack)
        {
            DropPreviousMedia();
            _previousMedia         = _media;
            _previousMarqueeOffset = _marqueeActive ? _marqueeOffset : 0f;
            _switchFade            = 0f;
        }
        else if (!ReferenceEquals(_media.AlbumArt, snapshot.AlbumArt))
        {
            _media.AlbumArt?.Dispose();
        }

        _media = snapshot;
        if (!empty) return;
        DropPreviousMedia();
        _mediaDuration = TimeSpan.Zero;
        _coverTrack    = null;
    }

    // fade end clean old cover
    private void DropPreviousMedia()
    {
        if (_previousMedia is not null && !ReferenceEquals(_previousMedia.AlbumArt, _media.AlbumArt))
            _previousMedia.AlbumArt?.Dispose();
        _previousMedia = null;
        _switchFade    = 1f;
    }

    public void Dispose()
    {
        if (_isDisposed) return;
        _isDisposed = true;

        _mediaTimer.Stop();
        _mediaTimer.Dispose();
        _mediaFont.Dispose();

        DropPreviousMedia();
        _media.AlbumArt?.Dispose();
        _media = MediaSnapshot.Empty;
    }

    private sealed record MediaSnapshot(string? Title, string? Artist, string? SourceApp, Image? AlbumArt)
    {
        public static MediaSnapshot Empty { get; } = new(null, null, null, null);
    }
}
