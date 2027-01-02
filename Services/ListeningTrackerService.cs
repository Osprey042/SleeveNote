using AppleMusicCompanion.Models;

namespace AppleMusicCompanion.Services;

public sealed class ListeningTrackerService : IDisposable
{
    private readonly DatabaseService _db;
    private readonly Func<DateTime> _nowProvider;
    private readonly System.Timers.Timer _tickTimer;
    private readonly object _lock = new();

    private NowPlayingState? _activeTrack;
    private ListeningSnapshot? _cachedSnapshot;
    private string _cachedDateKey;
    private bool _trackCountedInAlbumHeard;
    private long _pendingFlushSeconds;
    private double _sessionTrackSeconds;
    private bool _playCountedForSession;
    private double _lastObservedPosition;

    public event Action<ListeningSnapshot>? StatsUpdated;

    public ListeningTrackerService(DatabaseService db, Func<DateTime>? nowProvider = null)
    {
        _db = db;
        _nowProvider = nowProvider ?? (() => DateTime.Now);
        _cachedDateKey = _nowProvider().ToString("yyyy-MM-dd");
        _tickTimer = new System.Timers.Timer(1000)
        {
            AutoReset = true
        };
        _tickTimer.Elapsed += (_, _) => OnSecondTick();
    }

    internal void SimulateSecondTick(int seconds = 1)
    {
        for (int i = 0; i < seconds; i++)
        {
            OnSecondTick();
        }
    }

    public void Start() => _tickTimer.Start();

    public void OnPlaybackStateUpdated(NowPlayingState incoming)
    {
        ListeningSnapshot? snapToEmit = null;

        lock (_lock)
        {
            bool trackChanged = _activeTrack == null
                || !string.Equals(_activeTrack.TrackKey, incoming.TrackKey, StringComparison.Ordinal)
                || _activeTrack.IsConnected != incoming.IsConnected;

            if (trackChanged)
            {
                FlushLocked();
                _activeTrack = incoming.IsConnected ? incoming : null;
                _sessionTrackSeconds = 0;
                _playCountedForSession = false;
                _lastObservedPosition = incoming.PositionSeconds;
                ReloadSnapshotLocked();
            }
            else if (_activeTrack != null)
            {
                // Detect track replay / repeat-one loop
                if (_playCountedForSession && _lastObservedPosition >= 30 && incoming.PositionSeconds >= 0 && incoming.PositionSeconds < 8)
                {
                    _sessionTrackSeconds = 0;
                    _playCountedForSession = false;
                }

                if (!incoming.IsPlaying)
                {
                    FlushLocked();
                }

                bool albumEnriched = string.IsNullOrWhiteSpace(_activeTrack.AlbumKey)
                    && !string.IsNullOrWhiteSpace(incoming.AlbumKey);

                _activeTrack = incoming;
                _lastObservedPosition = incoming.PositionSeconds;

                if (_cachedSnapshot == null || albumEnriched)
                {
                    ReloadSnapshotLocked();
                }
                else
                {
                    SyncDayRolloverLocked();
                    if (incoming.AlbumTrackCount is > 0)
                    {
                        _cachedSnapshot.AlbumTotalTracks = incoming.AlbumTrackCount;
                    }
                }
            }

            if (_activeTrack != null && _activeTrack.IsConnected && _cachedSnapshot != null)
            {
                snapToEmit = CloneSnapshot(_cachedSnapshot);
            }
        }

        if (snapToEmit != null)
        {
            StatsUpdated?.Invoke(snapToEmit);
        }
    }

    public void OnTimelineUpdated(double positionSeconds, double durationSeconds)
    {
        lock (_lock)
        {
            if (_activeTrack == null || !_activeTrack.IsConnected) return;

            if (_playCountedForSession && _lastObservedPosition >= 30 && positionSeconds >= 0 && positionSeconds < 8)
            {
                _sessionTrackSeconds = 0;
                _playCountedForSession = false;
            }

            _activeTrack.PositionSeconds = positionSeconds;
            if (durationSeconds > 0) _activeTrack.DurationSeconds = durationSeconds;
            _lastObservedPosition = positionSeconds;
        }
    }

    public ListeningSnapshot GetCurrentSnapshot()
    {
        lock (_lock)
        {
            if (_cachedSnapshot == null)
            {
                ReloadSnapshotLocked();
            }
            else
            {
                SyncDayRolloverLocked();
                if (_activeTrack?.AlbumTrackCount is > 0)
                {
                    _cachedSnapshot.AlbumTotalTracks = _activeTrack.AlbumTrackCount;
                }
            }

            return CloneSnapshot(_cachedSnapshot!);
        }
    }

    private void OnSecondTick()
    {
        ListeningSnapshot? snapToEmit = null;

        lock (_lock)
        {
            if (_activeTrack == null || !_activeTrack.IsConnected || !_activeTrack.IsPlaying)
            {
                return;
            }

            if (_cachedSnapshot == null)
            {
                ReloadSnapshotLocked();
            }
            else
            {
                SyncDayRolloverLocked();
            }

            _pendingFlushSeconds++;
            _sessionTrackSeconds++;

            // Smoothly interpolate playback progress every second between SMTC timeline events
            if (_activeTrack.DurationSeconds > 0)
            {
                _activeTrack.PositionSeconds = Math.Min(_activeTrack.DurationSeconds, _activeTrack.PositionSeconds + 1.0);
            }
            else
            {
                _activeTrack.PositionSeconds += 1.0;
            }
            _lastObservedPosition = _activeTrack.PositionSeconds;

            // Increment cached counters in memory (zero SQLite reads per second)
            var snap = _cachedSnapshot!;
            snap.TrackListenSeconds++;
            if (!string.IsNullOrWhiteSpace(_activeTrack.AlbumKey))
            {
                snap.AlbumListenSeconds++;
                if (!_trackCountedInAlbumHeard && snap.TrackListenSeconds >= 15)
                {
                    snap.AlbumTracksHeard++;
                    _trackCountedInAlbumHeard = true;
                }
            }
            if (!string.IsNullOrWhiteSpace(_activeTrack.ArtistKey))
            {
                snap.ArtistListenSeconds++;
            }
            snap.TodayListenSeconds++;
            snap.TotalListenSeconds++;

            // Effective play count threshold: >= 50% of track length OR >= 60 seconds
            double threshold = _activeTrack.DurationSeconds > 10
                ? Math.Min(60.0, _activeTrack.DurationSeconds * 0.5)
                : 60.0;

            if (!_playCountedForSession && _sessionTrackSeconds >= threshold)
            {
                _db.FlushAndRecordTrackPlay(_activeTrack, _pendingFlushSeconds, _cachedDateKey);
                _pendingFlushSeconds = 0;
                _playCountedForSession = true;

                snap.TrackPlayCount++;
                var nowIso = _nowProvider().ToString("yyyy-MM-dd HH:mm:ss");
                snap.TrackFirstPlayedAt ??= nowIso;
                snap.TrackLastPlayedAt = nowIso;
                if (!string.IsNullOrWhiteSpace(_activeTrack.AlbumKey))
                {
                    snap.AlbumPlayCount++;
                    if (!_trackCountedInAlbumHeard)
                    {
                        snap.AlbumTracksHeard++;
                        _trackCountedInAlbumHeard = true;
                    }
                }
                if (!string.IsNullOrWhiteSpace(_activeTrack.ArtistKey))
                {
                    snap.ArtistPlayCount++;
                }
            }
            else if (_pendingFlushSeconds >= 5)
            {
                FlushLocked();
            }

            snapToEmit = CloneSnapshot(snap);
        }

        if (snapToEmit != null)
        {
            StatsUpdated?.Invoke(snapToEmit);
        }
    }

    private void ReloadSnapshotLocked()
    {
        _cachedDateKey = _nowProvider().ToString("yyyy-MM-dd");
        if (_activeTrack == null || !_activeTrack.IsConnected)
        {
            _cachedSnapshot = _db.GetListeningSnapshot(string.Empty, string.Empty, string.Empty, 0);
            _trackCountedInAlbumHeard = false;
            return;
        }

        _cachedSnapshot = _db.GetListeningSnapshot(
            _activeTrack.TrackKey,
            _activeTrack.AlbumKey,
            _activeTrack.ArtistKey,
            0);

        if (_activeTrack.AlbumTrackCount is > 0 && !_cachedSnapshot.AlbumTotalTracks.HasValue)
        {
            _cachedSnapshot.AlbumTotalTracks = _activeTrack.AlbumTrackCount;
        }

        _trackCountedInAlbumHeard = _cachedSnapshot.TrackPlayCount > 0 || _cachedSnapshot.TrackListenSeconds >= 15;
    }

    private void SyncDayRolloverLocked()
    {
        var todayKey = _nowProvider().ToString("yyyy-MM-dd");
        if (!string.Equals(_cachedDateKey, todayKey, StringComparison.Ordinal))
        {
            FlushLocked();
            _cachedDateKey = todayKey;
            if (_cachedSnapshot != null)
            {
                _cachedSnapshot.TodayListenSeconds = 0;
            }
        }
    }

    private static ListeningSnapshot CloneSnapshot(ListeningSnapshot src) => new()
    {
        TrackPlayCount = src.TrackPlayCount,
        TrackListenSeconds = src.TrackListenSeconds,
        TrackFirstPlayedAt = src.TrackFirstPlayedAt,
        TrackLastPlayedAt = src.TrackLastPlayedAt,
        AlbumPlayCount = src.AlbumPlayCount,
        AlbumListenSeconds = src.AlbumListenSeconds,
        AlbumTracksHeard = src.AlbumTracksHeard,
        AlbumTotalTracks = src.AlbumTotalTracks,
        ArtistPlayCount = src.ArtistPlayCount,
        ArtistListenSeconds = src.ArtistListenSeconds,
        TodayListenSeconds = src.TodayListenSeconds,
        TotalListenSeconds = src.TotalListenSeconds
    };

    private void FlushLocked()
    {
        if (_activeTrack != null && _pendingFlushSeconds > 0)
        {
            _db.AddListeningSeconds(_activeTrack, _pendingFlushSeconds, _cachedDateKey);
            _pendingFlushSeconds = 0;
        }
    }

    public void Flush()
    {
        lock (_lock)
        {
            FlushLocked();
        }
    }

    public void Dispose()
    {
        _tickTimer.Stop();
        _tickTimer.Dispose();
        Flush();
    }
}
