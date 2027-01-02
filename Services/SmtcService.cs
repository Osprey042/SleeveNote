using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using AppleMusicCompanion.Models;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace AppleMusicCompanion.Services;

public sealed partial class SmtcService : IDisposable
{
    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _activeSession;
    private readonly List<GlobalSystemMediaTransportControlsSession> _watchedSessions = new();
    private readonly SemaphoreSlim _syncLock = new(1, 1);

    private string _lastAlbumKey = string.Empty;
    private string _lastTrackKey = string.Empty;
    private string _lastAlbumThumbHash = string.Empty;
    private string _currentThumbHash = string.Empty;
    private string? _currentThumbDataUrl;
    private string _lastEmittedSignature = string.Empty;
    private CancellationTokenSource? _thumbRetryCts;
    private Timer? _windowFallbackTimer;
    private string _lastFallbackSignature = string.Empty;
    private string _lastFallbackPlayerKind = string.Empty;
    private bool _usingWindowFallback;
    private bool _disposed;

    [GeneratedRegex(@"^(?:\[正在播放\]|【正在播放】)\s*", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex LeadingPlayingTagRegex();

    [GeneratedRegex(@"\s*[-–—|·]\s*(?:酷狗音乐|酷我音乐|网易云音乐|汽水音乐|QQ音乐|KuGou(?:\s*Music)?|KuWo(?:\s*Music)?|NetEase\s*Cloud\s*Music|Soda\s*Music)\s*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex TrailingPlayerBrandRegex();

    public event Action<NowPlayingState>? PlaybackStateChanged;
    public event Action<double, double>? TimelineUpdated;

    public NowPlayingState CurrentState { get; private set; } = new();

    public async Task StartAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            _manager.SessionsChanged += OnSessionsChanged;
            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AppLogger.Info("SMTC", "Session manager initialized.");
            await BindSupportedSessionAsync();
            StartWindowFallbackPolling();
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"Failed to initialize SMTC session manager: {ex.Message}");
            EmitDisconnected();
            StartWindowFallbackPolling();
        }
    }

    public async Task RefreshAsync()
    {
        if (_manager == null)
        {
            await StartAsync();
            return;
        }

        if (_activeSession == null)
        {
            await BindSupportedSessionAsync();
        }
        else
        {
            await ReadSessionStateAsync(_activeSession, forceEmit: true);
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        try
        {
            if (_usingWindowFallback)
            {
                SendMediaVirtualKey(0xB3); // VK_MEDIA_PLAY_PAUSE
                return;
            }
            if (_activeSession != null)
            {
                await _activeSession.TryTogglePlayPauseAsync();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"TogglePlayPause failed: {ex.Message}");
        }
    }

    public async Task NextTrackAsync()
    {
        try
        {
            if (_usingWindowFallback)
            {
                SendMediaVirtualKey(0xB0); // VK_MEDIA_NEXT_TRACK
                return;
            }
            if (_activeSession != null)
            {
                await _activeSession.TrySkipNextAsync();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"NextTrack failed: {ex.Message}");
        }
    }

    public async Task PreviousTrackAsync()
    {
        try
        {
            if (_usingWindowFallback)
            {
                SendMediaVirtualKey(0xB1); // VK_MEDIA_PREV_TRACK
                return;
            }
            if (_activeSession != null)
            {
                await _activeSession.TrySkipPreviousAsync();
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"PreviousTrack failed: {ex.Message}");
        }
    }

    private void OnSessionsChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args)
    {
        _ = BindSupportedSessionAsync();
    }

    private void OnCurrentSessionChanged(GlobalSystemMediaTransportControlsSessionManager sender, CurrentSessionChangedEventArgs args)
    {
        _ = BindSupportedSessionAsync();
    }

    private async Task BindSupportedSessionAsync()
    {
        if (_disposed || _manager == null) return;

        await _syncLock.WaitAsync();
        try
        {
            var sessions = _manager.GetSessions();
            var supported = new List<GlobalSystemMediaTransportControlsSession>();

            foreach (var session in sessions)
            {
                var appId = session.SourceAppUserModelId ?? string.Empty;
                if (IsSupportedSession(appId))
                {
                    supported.Add(session);
                }
            }

            // Watch PlaybackInfoChanged on all supported sessions so switching playback between Apple Music and QQ Music is instant
            for (int i = _watchedSessions.Count - 1; i >= 0; i--)
            {
                var existing = _watchedSessions[i];
                if (!supported.Any(s => ReferenceEquals(s, existing)))
                {
                    try { existing.PlaybackInfoChanged -= OnWatchedPlaybackInfoChanged; } catch { }
                    _watchedSessions.RemoveAt(i);
                }
            }

            foreach (var session in supported)
            {
                if (!_watchedSessions.Any(w => ReferenceEquals(w, session)))
                {
                    session.PlaybackInfoChanged += OnWatchedPlaybackInfoChanged;
                    _watchedSessions.Add(session);
                }
            }

            var currentSysSession = _manager.GetCurrentSession();
            GlobalSystemMediaTransportControlsSession? matched = SelectPreferredSession(supported, currentSysSession);

            if (!ReferenceEquals(_activeSession, matched))
            {
                DetachActiveSession(_activeSession);
                _activeSession = matched;

                // Reset per-session artwork/signature tracking when switching player sessions
                _lastAlbumKey = string.Empty;
                _lastTrackKey = string.Empty;
                _lastAlbumThumbHash = string.Empty;
                _currentThumbHash = string.Empty;
                _currentThumbDataUrl = null;
                _lastEmittedSignature = string.Empty;

                if (_activeSession != null)
                {
                    _activeSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                    _activeSession.TimelinePropertiesChanged += OnTimelinePropertiesChanged;
                    AppLogger.Info("SMTC", $"Bound active session: {_activeSession.SourceAppUserModelId}");
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"Bind session error: {ex.Message}");
        }
        finally
        {
            _syncLock.Release();
        }

        if (_activeSession != null)
        {
            await ReadSessionStateAsync(_activeSession, forceEmit: true);
        }
        else if (!TryEmitWindowFallback(forceEmit: true))
        {
            EmitDisconnected();
        }
    }

    private GlobalSystemMediaTransportControlsSession? SelectPreferredSession(
        List<GlobalSystemMediaTransportControlsSession> supported,
        GlobalSystemMediaTransportControlsSession? currentSysSession)
    {
        if (supported.Count == 0) return null;
        if (supported.Count == 1) return supported[0];

        var playing = supported.Where(IsSessionPlaying).ToList();
        if (playing.Count > 0)
        {
            if (currentSysSession != null)
            {
                var sysPlaying = playing.FirstOrDefault(s => ReferenceEquals(s, currentSysSession)
                    || string.Equals(s.SourceAppUserModelId, currentSysSession.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase));
                if (sysPlaying != null) return sysPlaying;
            }
            if (_activeSession != null && playing.Any(s => ReferenceEquals(s, _activeSession)))
            {
                return _activeSession;
            }
            return playing[0];
        }

        if (currentSysSession != null)
        {
            var sysSupported = supported.FirstOrDefault(s => ReferenceEquals(s, currentSysSession)
                || string.Equals(s.SourceAppUserModelId, currentSysSession.SourceAppUserModelId, StringComparison.OrdinalIgnoreCase));
            if (sysSupported != null) return sysSupported;
        }

        if (_activeSession != null && supported.Any(s => ReferenceEquals(s, _activeSession)))
        {
            return _activeSession;
        }

        return supported[0];
    }

    private static bool IsSessionPlaying(GlobalSystemMediaTransportControlsSession session)
    {
        try
        {
            var info = session.GetPlaybackInfo();
            return info?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    private void DetachActiveSession(GlobalSystemMediaTransportControlsSession? session)
    {
        if (session == null) return;
        try
        {
            session.MediaPropertiesChanged -= OnMediaPropertiesChanged;
            session.TimelinePropertiesChanged -= OnTimelinePropertiesChanged;
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"DetachActiveSession error: {ex.Message}");
        }
    }

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _activeSession)) return;
        _ = ReadSessionStateAsync(sender, forceEmit: false);
    }

    private void OnWatchedPlaybackInfoChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args)
    {
        if (ReferenceEquals(sender, _activeSession))
        {
            _ = ReadSessionStateAsync(sender, forceEmit: false);
            return;
        }

        if (IsSessionPlaying(sender))
        {
            _ = BindSupportedSessionAsync();
        }
    }

    private void OnTimelinePropertiesChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args)
    {
        if (!ReferenceEquals(sender, _activeSession)) return;
        try
        {
            var tl = sender.GetTimelineProperties();
            if (tl == null) return;
            var pos = Math.Max(0, tl.Position.TotalSeconds);
            var dur = Math.Max(0, tl.EndTime.TotalSeconds);
            CurrentState.PositionSeconds = pos;
            if (dur > 0) CurrentState.DurationSeconds = dur;
            TimelineUpdated?.Invoke(pos, dur);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"Timeline update error: {ex.Message}");
        }
    }

    private async Task ReadSessionStateAsync(GlobalSystemMediaTransportControlsSession session, bool forceEmit)
    {
        if (_disposed) return;

        bool scheduleThumbRetry = false;
        string expectedTrackKey = string.Empty;
        string staleHashToAvoid = string.Empty;

        await _syncLock.WaitAsync();
        try
        {
            var mediaProps = await session.TryGetMediaPropertiesAsync();
            var playbackInfo = session.GetPlaybackInfo();
            var statusEnum = playbackInfo?.PlaybackStatus ?? GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
            var isPlaying = statusEnum == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            var sourceAppId = session.SourceAppUserModelId ?? string.Empty;
            var isSpotifyAdOrIdle = IsSpotifySession(sourceAppId)
                && IsSpotifyAdOrPlaceholder(mediaProps?.Title, mediaProps?.Artist);
            var isDomesticAd = IsDomesticMusicSession(sourceAppId)
                && string.Equals(mediaProps?.Title?.Trim(), "广告", StringComparison.OrdinalIgnoreCase)
                && string.IsNullOrWhiteSpace(mediaProps?.Artist);

            if (mediaProps == null || string.IsNullOrWhiteSpace(mediaProps.Title)
                || isSpotifyAdOrIdle
                || isDomesticAd
                || (!isPlaying && IsIdlePlaceholderTitle(mediaProps.Title)))
            {
                if (_usingWindowFallback || TryReadFallbackDesktopTrack(out _, out _, out _, out _))
                {
                    // Release lock below and let desktop window-title fallback take over
                    scheduleThumbRetry = false;
                }
                else
                {
                    EmitDisconnected();
                }
                return;
            }

            // Active SMTC playback always takes precedence over desktop window-title fallback
            if (isPlaying || HasLiveSmtcSessionForKind(ResolveFallbackKindFromAppId(sourceAppId)))
            {
                _usingWindowFallback = false;
            }
            else if (_usingWindowFallback)
            {
                // Keep showing desktop window fallback while other SMTC sessions are merely Paused
                return;
            }

            var timeline = session.GetTimelineProperties();

            var rawTitle = mediaProps.Title?.Trim() ?? string.Empty;
            var displayTitle = IsDomesticMusicSession(sourceAppId)
                ? MetadataCleaner.StripExplicitCleanTag(rawTitle)
                : rawTitle;
            var rawArtist = mediaProps.Artist?.Trim() ?? string.Empty;
            var rawAlbum = mediaProps.AlbumTitle?.Trim() ?? string.Empty;

            var (splitArtist, splitAlbum) = MetadataCleaner.SplitCompositeArtistAlbum(rawArtist, rawAlbum);
            var cleanAlbum = MetadataCleaner.CleanAlbumTitle(splitAlbum);
            var trackKey = MetadataCleaner.BuildTrackKey(splitArtist, displayTitle);
            var albumKey = string.IsNullOrWhiteSpace(cleanAlbum)
                ? string.Empty
                : MetadataCleaner.BuildAlbumKey(splitArtist, cleanAlbum);
            var artistKey = MetadataCleaner.BuildArtistKey(splitArtist);

            bool albumSwitched = !string.IsNullOrEmpty(_lastAlbumKey)
                && !string.Equals(_lastAlbumKey, albumKey, StringComparison.Ordinal);
            bool trackSwitchedWithoutAlbum = string.IsNullOrEmpty(albumKey)
                && !string.IsNullOrEmpty(_lastTrackKey)
                && !string.Equals(_lastTrackKey, trackKey, StringComparison.Ordinal);
            bool coverContextSwitched = albumSwitched || trackSwitchedWithoutAlbum;

            if (coverContextSwitched)
            {
                // Remember the previous thumbnail hash so we detect delayed SMTC thumbnail updates
                _lastAlbumThumbHash = _currentThumbHash;
                _currentThumbHash = string.Empty;
                _currentThumbDataUrl = null;
            }

            // Always inspect SMTC thumbnail bytes fresh so late thumbnail updates are caught immediately
            var (thumbDataUrl, thumbHash) = await ReadThumbnailWithHashAsync(mediaProps.Thumbnail);

            if (!string.IsNullOrEmpty(thumbHash))
            {
                // Detect stale thumbnail from previous album/track when switching
                bool isStalePreviousAlbumArt = !string.IsNullOrEmpty(_lastAlbumThumbHash)
                    && thumbHash == _lastAlbumThumbHash
                    && (!string.IsNullOrEmpty(albumKey)
                        ? !string.Equals(_lastAlbumKey, albumKey, StringComparison.Ordinal)
                        : !string.Equals(_lastTrackKey, trackKey, StringComparison.Ordinal));

                if (isStalePreviousAlbumArt)
                {
                    // Player hasn't pushed the new thumbnail yet! Don't display the wrong old cover.
                    thumbDataUrl = null;
                    scheduleThumbRetry = true;
                    expectedTrackKey = trackKey;
                    staleHashToAvoid = _lastAlbumThumbHash;
                }
                else
                {
                    _currentThumbHash = thumbHash;
                    _currentThumbDataUrl = thumbDataUrl;
                    _lastAlbumKey = albumKey;
                    _lastTrackKey = trackKey;
                    _lastAlbumThumbHash = string.Empty;
                }
            }
            else if (coverContextSwitched || string.IsNullOrEmpty(_currentThumbDataUrl))
            {
                scheduleThumbRetry = true;
                expectedTrackKey = trackKey;
                staleHashToAvoid = _lastAlbumThumbHash;
            }

            if (string.IsNullOrEmpty(_lastAlbumKey))
            {
                _lastAlbumKey = albumKey;
            }
            if (string.IsNullOrEmpty(_lastTrackKey))
            {
                _lastTrackKey = trackKey;
            }

            var effectiveThumb = thumbDataUrl ?? _currentThumbDataUrl;

            var duration = timeline?.EndTime.TotalSeconds ?? 0;
            var position = timeline?.Position.TotalSeconds ?? 0;
            if (duration < 0) duration = 0;
            if (position < 0) position = 0;

            var sig = $"{trackKey}|{albumKey}|{isPlaying}|{statusEnum}|{_currentThumbHash}";
            if (!forceEmit && sig == _lastEmittedSignature)
            {
                CurrentState.PositionSeconds = position;
                if (duration > 0) CurrentState.DurationSeconds = duration;
                TimelineUpdated?.Invoke(position, duration);
                return;
            }
            _lastEmittedSignature = sig;

            var state = new NowPlayingState
            {
                IsConnected = true,
                IsPlaying = isPlaying,
                Status = statusEnum.ToString(),
                TrackKey = trackKey,
                AlbumKey = albumKey,
                ArtistKey = artistKey,
                Title = displayTitle,
                Artist = splitArtist,
                Album = cleanAlbum,
                RawAlbum = splitAlbum,
                ArtworkDataUrl = effectiveThumb,
                PositionSeconds = position,
                DurationSeconds = duration,
                SourceAppId = session.SourceAppUserModelId,
                UpdatedAt = DateTimeOffset.UtcNow
            };

            CurrentState = state;
            PlaybackStateChanged?.Invoke(state);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"Read state error: {ex.Message}");
        }
        finally
        {
            _syncLock.Release();
        }

        if (scheduleThumbRetry && !string.IsNullOrEmpty(expectedTrackKey))
        {
            ScheduleThumbnailRetry(session, expectedTrackKey, staleHashToAvoid);
        }
    }

    private void ScheduleThumbnailRetry(GlobalSystemMediaTransportControlsSession session, string expectedTrackKey, string staleHashToAvoid)
    {
        _thumbRetryCts?.Cancel();
        _thumbRetryCts?.Dispose();
        var cts = new CancellationTokenSource();
        _thumbRetryCts = cts;

        _ = Task.Run(async () =>
        {
            var delays = new[] { 350, 700, 1200, 2000 };
            foreach (var delay in delays)
            {
                try
                {
                    await Task.Delay(delay, cts.Token);
                    if (cts.Token.IsCancellationRequested || _disposed) return;
                    if (CurrentState.TrackKey != expectedTrackKey) return;

                    var props = await session.TryGetMediaPropertiesAsync();
                    if (props == null) continue;

                    var (url, hash) = await ReadThumbnailWithHashAsync(props.Thumbnail);
                    if (!string.IsNullOrEmpty(hash) && hash != staleHashToAvoid)
                    {
                        await ReadSessionStateAsync(session, forceEmit: true);
                        return;
                    }
                }
                catch (OperationCanceledException)
                {
                    return;
                }
                catch (Exception ex)
                {
                    AppLogger.Warn("SMTC", $"Thumbnail retry error: {ex.Message}");
                }
            }
        }, cts.Token);
    }

    private static async Task<(string? DataUrl, string Hash)> ReadThumbnailWithHashAsync(IRandomAccessStreamReference? thumbRef)
    {
        if (thumbRef == null) return (null, string.Empty);
        try
        {
            using var stream = await thumbRef.OpenReadAsync();
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            var bytes = ms.ToArray();
            if (bytes.Length == 0) return (null, string.Empty);

            var hashBytes = SHA256.HashData(bytes);
            var hash = Convert.ToHexString(hashBytes.AsSpan(0, 8));
            var mime = DetectImageMimeType(bytes, stream.ContentType);
            return ($"data:{mime};base64,{Convert.ToBase64String(bytes)}", hash);
        }
        catch
        {
            return (null, string.Empty);
        }
    }

    private static string DetectImageMimeType(byte[] bytes, string? reportedContentType)
    {
        if (bytes.Length >= 4)
        {
            if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return "image/jpeg";
            if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return "image/png";
            if (bytes[0] == 0x47 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x38) return "image/gif";
            if (bytes.Length >= 12 && bytes[0] == 0x52 && bytes[1] == 0x49 && bytes[2] == 0x46 && bytes[3] == 0x46
                && bytes[8] == 0x57 && bytes[9] == 0x45 && bytes[10] == 0x42 && bytes[11] == 0x50)
                return "image/webp";
        }

        if (!string.IsNullOrWhiteSpace(reportedContentType))
        {
            var first = reportedContentType.Split(',', ';')[0].Trim();
            if (first.StartsWith("image/", StringComparison.OrdinalIgnoreCase))
            {
                return first;
            }
        }

        return "image/jpeg";
    }

    public static bool IsIdlePlaceholderTitle(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var t = title.Trim();
        return t.Equals("未在播放", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Not Playing", StringComparison.OrdinalIgnoreCase)
            || t.Equals("正在播放", StringComparison.OrdinalIgnoreCase)
            || t.Equals("广告", StringComparison.OrdinalIgnoreCase)
            || t.Equals("网易云音乐", StringComparison.OrdinalIgnoreCase)
            || t.Equals("NetEase Cloud Music", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Apple Music", StringComparison.OrdinalIgnoreCase)
            || t.Equals("QQ音乐", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Spotify", StringComparison.OrdinalIgnoreCase)
            || t.Equals("汽水音乐", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Soda Music", StringComparison.OrdinalIgnoreCase)
            || t.Equals("酷狗音乐", StringComparison.OrdinalIgnoreCase)
            || t.Equals("KuGou", StringComparison.OrdinalIgnoreCase)
            || t.Equals("酷我音乐", StringComparison.OrdinalIgnoreCase)
            || t.Equals("KuWo", StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryParseDesktopPlayerWindowTitle(string playerKind, string? rawWindowTitle, out string title, out string artist)
    {
        title = string.Empty;
        artist = string.Empty;
        if (string.IsNullOrWhiteSpace(rawWindowTitle)) return false;

        var cleaned = rawWindowTitle.Trim();
        if (IsIdlePlaceholderTitle(cleaned)) return false;

        cleaned = LeadingPlayingTagRegex().Replace(cleaned, string.Empty).Trim();
        for (int i = 0; i < 2; i++)
        {
            var next = TrailingPlayerBrandRegex().Replace(cleaned, string.Empty).Trim();
            if (next == cleaned) break;
            cleaned = next;
        }

        if (string.IsNullOrWhiteSpace(cleaned) || IsIdlePlaceholderTitle(cleaned)) return false;

        bool isCloudMusic = string.Equals(playerKind, "cloudmusic", StringComparison.OrdinalIgnoreCase);
        var separators = new[] { " - ", " — ", " – " };
        foreach (var sep in separators)
        {
            int idx = isCloudMusic
                ? cleaned.LastIndexOf(sep, StringComparison.Ordinal)
                : cleaned.IndexOf(sep, StringComparison.Ordinal);
            if (idx <= 0 || idx + sep.Length >= cleaned.Length) continue;

            var left = cleaned[..idx].Trim();
            var right = cleaned[(idx + sep.Length)..].Trim();
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) continue;

            var parsedTitle = isCloudMusic ? left : right;
            var parsedArtist = isCloudMusic ? right : left;
            if (IsIdlePlaceholderTitle(parsedTitle) || IsIdlePlaceholderTitle(parsedArtist))
                return false;

            title = parsedTitle;
            artist = parsedArtist;
            return true;
        }

        return false;
    }

    private static bool IsSpotifyAdOrPlaceholder(string? title, string? artist)
    {
        if (string.IsNullOrWhiteSpace(title)) return true;
        var t = title.Trim();
        if (t.Equals("Advertisement", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Spotify", StringComparison.OrdinalIgnoreCase)
            || t.Equals("Spotify Free", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        var a = (artist ?? string.Empty).Trim();
        if ((t.Equals("广告", StringComparison.OrdinalIgnoreCase) || t.Equals("Sponsor", StringComparison.OrdinalIgnoreCase))
            && (string.IsNullOrEmpty(a) || a.Equals("Spotify", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }
        return false;
    }

    private void StartWindowFallbackPolling()
    {
        if (_disposed || _windowFallbackTimer != null) return;
        _windowFallbackTimer = new Timer(_ =>
        {
            if (_disposed) return;
            try
            {
                PollWindowFallback();
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SMTC", $"Window fallback poll error: {ex.Message}");
            }
        }, null, TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(1200));
    }

    private bool HasLiveSmtcSessionForKind(string kind)
    {
        if (string.IsNullOrEmpty(kind)) return false;
        foreach (var s in _watchedSessions.ToArray())
        {
            if (string.Equals(ResolveFallbackKindFromAppId(s.SourceAppUserModelId ?? string.Empty), kind, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static string ResolveFallbackKindFromAppId(string appId)
    {
        if (IsCloudMusicSession(appId)) return "cloudmusic";
        if (IsKuGouSession(appId)) return "kugou";
        if (IsKuWoSession(appId)) return "kuwo";
        return string.Empty;
    }

    private void PollWindowFallback()
    {
        if (_disposed) return;

        // If any SMTC session is currently Playing, SMTC is always authoritative
        foreach (var s in _watchedSessions.ToArray())
        {
            if (IsSessionPlaying(s))
            {
                _usingWindowFallback = false;
                return;
            }
        }

        if (!TryReadFallbackDesktopTrack(out var playerKind, out var rawWinTitle, out var title, out var artist))
        {
            if (_usingWindowFallback)
            {
                _usingWindowFallback = false;
                _lastFallbackSignature = string.Empty;
                _lastFallbackPlayerKind = string.Empty;
                if (_activeSession != null)
                    _ = ReadSessionStateAsync(_activeSession, forceEmit: true);
                else
                    EmitDisconnected();
            }
            return;
        }

        var fallbackSig = $"{playerKind}|{rawWinTitle}";
        bool changed = !string.Equals(_lastFallbackSignature, fallbackSig, StringComparison.Ordinal);
        bool currentIsIdleOrDisconnected = !CurrentState.IsConnected || IsIdlePlaceholderTitle(CurrentState.Title);
        bool fallbackInForeground = IsProcessForegroundForKind(playerKind);

        if (_usingWindowFallback || changed || currentIsIdleOrDisconnected || fallbackInForeground)
        {
            _lastFallbackSignature = fallbackSig;
            _lastFallbackPlayerKind = playerKind;
            EmitWindowFallbackTrack(playerKind, title, artist, forceEmit: false);
        }
    }

    private bool TryEmitWindowFallback(bool forceEmit)
    {
        if (!TryReadFallbackDesktopTrack(out var playerKind, out var rawWinTitle, out var title, out var artist))
            return false;
        _lastFallbackSignature = $"{playerKind}|{rawWinTitle}";
        _lastFallbackPlayerKind = playerKind;
        EmitWindowFallbackTrack(playerKind, title, artist, forceEmit);
        return true;
    }

    private void EmitWindowFallbackTrack(string playerKind, string title, string artist, bool forceEmit)
    {
        var displayTitle = MetadataCleaner.StripExplicitCleanTag(title);
        var trackKey = MetadataCleaner.BuildTrackKey(artist, displayTitle);
        var artistKey = MetadataCleaner.BuildArtistKey(artist);
        var sig = $"WINFALLBACK|{playerKind}|{trackKey}";
        if (!forceEmit && _usingWindowFallback && sig == _lastEmittedSignature)
            return;

        _usingWindowFallback = true;
        _lastEmittedSignature = sig;
        _lastAlbumKey = string.Empty;
        _lastTrackKey = trackKey;
        _lastAlbumThumbHash = string.Empty;
        _currentThumbHash = string.Empty;
        _currentThumbDataUrl = null;

        var state = new NowPlayingState
        {
            IsConnected = true,
            IsPlaying = true,
            Status = "Playing",
            TrackKey = trackKey,
            AlbumKey = string.Empty,
            ArtistKey = artistKey,
            Title = displayTitle,
            Artist = artist,
            Album = string.Empty,
            RawAlbum = string.Empty,
            ArtworkDataUrl = null,
            PositionSeconds = 0,
            DurationSeconds = 0,
            SourceAppId = $"windowfallback::{playerKind}",
            UpdatedAt = DateTimeOffset.UtcNow
        };

        CurrentState = state;
        PlaybackStateChanged?.Invoke(state);
    }

    private bool TryReadFallbackDesktopTrack(out string playerKind, out string rawWindowTitle, out string title, out string artist)
    {
        playerKind = string.Empty;
        rawWindowTitle = string.Empty;
        title = string.Empty;
        artist = string.Empty;

        var smtcPresentKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in _watchedSessions.ToArray())
        {
            var k = ResolveFallbackKindFromAppId(s.SourceAppUserModelId ?? string.Empty);
            if (!string.IsNullOrEmpty(k)) smtcPresentKinds.Add(k);
        }

        var fg = GetForegroundWindow();
        var candidates = new List<(string Kind, string RawTitle, string Title, string Artist, bool IsForeground)>();

        try
        {
            EnumWindows((hwnd, _) =>
            {
                if (!IsWindowVisible(hwnd)) return true;

                int exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
                if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0) return true;

                string procName;
                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    procName = proc.ProcessName;
                }
                catch
                {
                    return true;
                }

                string kind = ResolveFallbackKindFromProcessName(procName);
                if (string.IsNullOrEmpty(kind) || smtcPresentKinds.Contains(kind))
                    return true;

                var cls = GetWindowClassName(hwnd);
                if (IsLyricOrAuxiliaryClass(cls)) return true;

                var wt = GetWindowTitle(hwnd).Trim();
                if (string.IsNullOrWhiteSpace(wt) || IsIdlePlaceholderTitle(wt)) return true;
                if (wt.Contains("桌面歌词", StringComparison.OrdinalIgnoreCase)
                    || wt.Contains("歌词", StringComparison.OrdinalIgnoreCase)
                    || wt.Contains("Desktop Lyric", StringComparison.OrdinalIgnoreCase))
                    return true;

                if (!TryParseDesktopPlayerWindowTitle(kind, wt, out var pTitle, out var pArtist))
                    return true;

                candidates.Add((kind, wt, pTitle, pArtist, hwnd == fg));
                return true;
            }, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("SMTC", $"Window enumeration error during fallback: {ex.Message}");
        }

        if (candidates.Count == 0) return false;

        var chosen = candidates.FirstOrDefault(c => c.IsForeground);
        if (string.IsNullOrEmpty(chosen.Kind) && !string.IsNullOrEmpty(_lastFallbackPlayerKind))
        {
            chosen = candidates.FirstOrDefault(c => string.Equals(c.Kind, _lastFallbackPlayerKind, StringComparison.OrdinalIgnoreCase));
        }
        if (string.IsNullOrEmpty(chosen.Kind))
        {
            chosen = candidates[0];
        }

        playerKind = chosen.Kind;
        rawWindowTitle = chosen.RawTitle;
        title = chosen.Title;
        artist = chosen.Artist;
        return true;
    }

    private static string ResolveFallbackKindFromProcessName(string procName)
    {
        if (string.IsNullOrWhiteSpace(procName)) return string.Empty;
        if (procName.Equals("cloudmusic", StringComparison.OrdinalIgnoreCase)) return "cloudmusic";
        if (procName.Contains("KuGou", StringComparison.OrdinalIgnoreCase)) return "kugou";
        if (procName.Contains("kwmusic", StringComparison.OrdinalIgnoreCase)
            || procName.Contains("KuWo", StringComparison.OrdinalIgnoreCase)) return "kuwo";
        return string.Empty;
    }

    private static bool IsLyricOrAuxiliaryClass(string cls)
    {
        if (string.IsNullOrWhiteSpace(cls)) return false;
        return cls.Contains("Lyric", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("DesktopLyric", StringComparison.OrdinalIgnoreCase)
            || cls.Contains("OSD", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsProcessForegroundForKind(string playerKind)
    {
        if (string.IsNullOrEmpty(playerKind)) return false;
        try
        {
            var fg = GetForegroundWindow();
            if (fg == IntPtr.Zero) return false;
            GetWindowThreadProcessId(fg, out uint pid);
            if (pid == 0) return false;
            using var proc = Process.GetProcessById((int)pid);
            return string.Equals(ResolveFallbackKindFromProcessName(proc.ProcessName), playerKind, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string GetWindowClassName(IntPtr hwnd)
    {
        var sb = new StringBuilder(256);
        int len = GetClassName(hwnd, sb, sb.Capacity);
        return len > 0 ? sb.ToString() : string.Empty;
    }

    private static string GetWindowTitle(IntPtr hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0) return string.Empty;
        var sb = new StringBuilder(len + 1);
        GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    private static void SendMediaVirtualKey(byte vk)
    {
        const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        const uint KEYEVENTF_KEYUP = 0x0002;
        keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
        keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
    }

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    public static bool IsAppleMusicSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("AppleMusic", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("AppleInc.AppleMusicWin", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsQQMusicSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("QQMusic", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsCloudMusicSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("cloudmusic", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("NetEase", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSpotifySession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("Spotify.exe", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("SpotifyAB.SpotifyMusic", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSodaMusicSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("SodaMusic", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("Qishui", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("com.luna.music", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKuGouSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("KuGou", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsKuWoSession(string appId)
    {
        if (string.IsNullOrWhiteSpace(appId)) return false;
        return appId.Contains("kwmusic", StringComparison.OrdinalIgnoreCase)
            || appId.Contains("KuWo", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsDomesticMusicSession(string appId)
    {
        return IsQQMusicSession(appId)
            || IsCloudMusicSession(appId)
            || IsSodaMusicSession(appId)
            || IsKuGouSession(appId)
            || IsKuWoSession(appId);
    }

    public static bool IsSupportedSession(string appId)
    {
        return IsAppleMusicSession(appId)
            || IsSpotifySession(appId)
            || IsDomesticMusicSession(appId);
    }

    private void EmitDisconnected()
    {
        if (_lastEmittedSignature == "DISCONNECTED") return;
        _lastEmittedSignature = "DISCONNECTED";
        _lastAlbumKey = string.Empty;
        _lastTrackKey = string.Empty;
        _lastAlbumThumbHash = string.Empty;
        _currentThumbHash = string.Empty;
        _currentThumbDataUrl = null;
        var idle = new NowPlayingState
        {
            IsConnected = false,
            IsPlaying = false,
            Status = "Idle",
            UpdatedAt = DateTimeOffset.UtcNow
        };
        CurrentState = idle;
        PlaybackStateChanged?.Invoke(idle);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _windowFallbackTimer?.Dispose();
        _windowFallbackTimer = null;
        _thumbRetryCts?.Cancel();
        _thumbRetryCts?.Dispose();
        DetachActiveSession(_activeSession);
        foreach (var watched in _watchedSessions)
        {
            try { watched.PlaybackInfoChanged -= OnWatchedPlaybackInfoChanged; } catch { }
        }
        _watchedSessions.Clear();
        if (_manager != null)
        {
            try
            {
                _manager.SessionsChanged -= OnSessionsChanged;
                _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("SMTC", $"Dispose session manager detach error: {ex.Message}");
            }
        }
        _syncLock.Dispose();
    }
}
