using System.IO;
using System.Text;
using System.Text.Json;
using AppleMusicCompanion.Models;
using Microsoft.Data.Sqlite;

namespace AppleMusicCompanion.Services;

public sealed class DatabaseService
{
    private readonly string _dbPath;
    private readonly string _connectionString;
    private readonly object _lock = new();
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true
    };

    public string DatabaseDirectory { get; }

    public DatabaseService(string? customDirectory = null)
    {
        DatabaseDirectory = string.IsNullOrWhiteSpace(customDirectory)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AppleMusicCompanion")
            : customDirectory;
        Directory.CreateDirectory(DatabaseDirectory);
        _dbPath = Path.Combine(DatabaseDirectory, "companion.db");
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate
        }.ToString();

        InitializeSchema();
    }

    private SqliteConnection OpenConnection()
    {
        var conn = new SqliteConnection(_connectionString);
        conn.Open();
        return conn;
    }

    private void InitializeSchema()
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;

                CREATE TABLE IF NOT EXISTS track_stats (
                    track_key TEXT PRIMARY KEY,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    album TEXT NOT NULL,
                    album_key TEXT NOT NULL,
                    artist_key TEXT NOT NULL,
                    play_count INTEGER NOT NULL DEFAULT 0,
                    listen_seconds INTEGER NOT NULL DEFAULT 0,
                    first_played_at TEXT NOT NULL,
                    last_played_at TEXT NOT NULL
                );

                CREATE INDEX IF NOT EXISTS idx_track_album_key ON track_stats(album_key);
                CREATE INDEX IF NOT EXISTS idx_track_play_count ON track_stats(play_count DESC);

                CREATE TABLE IF NOT EXISTS album_stats (
                    album_key TEXT PRIMARY KEY,
                    album TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    artist_key TEXT NOT NULL,
                    play_count INTEGER NOT NULL DEFAULT 0,
                    listen_seconds INTEGER NOT NULL DEFAULT 0,
                    total_tracks INTEGER,
                    first_played_at TEXT NOT NULL,
                    last_played_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS artist_stats (
                    artist_key TEXT PRIMARY KEY,
                    artist TEXT NOT NULL,
                    play_count INTEGER NOT NULL DEFAULT 0,
                    listen_seconds INTEGER NOT NULL DEFAULT 0,
                    last_played_at TEXT NOT NULL
                );

                CREATE TABLE IF NOT EXISTS daily_logs (
                    date_key TEXT PRIMARY KEY,
                    listen_seconds INTEGER NOT NULL DEFAULT 0,
                    play_count INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS user_ratings (
                    target_type TEXT NOT NULL,
                    target_key TEXT NOT NULL,
                    title TEXT NOT NULL,
                    artist TEXT NOT NULL,
                    album TEXT NOT NULL,
                    score REAL,
                    note TEXT NOT NULL DEFAULT '',
                    updated_at TEXT NOT NULL,
                    PRIMARY KEY (target_type, target_key)
                );

                CREATE TABLE IF NOT EXISTS critic_cache (
                    album_key TEXT PRIMARY KEY,
                    payload_json TEXT NOT NULL,
                    fetched_at TEXT NOT NULL,
                    is_manual INTEGER NOT NULL DEFAULT 0
                );

                CREATE TABLE IF NOT EXISTS app_settings (
                    key TEXT PRIMARY KEY,
                    value_json TEXT NOT NULL
                );
                """;
            cmd.ExecuteNonQuery();
        }
    }

    public void AddListeningSeconds(NowPlayingState state, long deltaSeconds, string? dateKeyOverride = null)
    {
        if (deltaSeconds <= 0 || string.IsNullOrWhiteSpace(state.TrackKey)) return;

        var nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var todayKey = string.IsNullOrWhiteSpace(dateKeyOverride)
            ? DateTime.Now.ToString("yyyy-MM-dd")
            : dateKeyOverride;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            // Track
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO track_stats (track_key, title, artist, album, album_key, artist_key, play_count, listen_seconds, first_played_at, last_played_at)
                    VALUES ($tk, $title, $artist, $album, $ak, $artk, 0, $sec, $now, $now)
                    ON CONFLICT(track_key) DO UPDATE SET
                        title = excluded.title,
                        artist = excluded.artist,
                        album = CASE WHEN excluded.album != '' THEN excluded.album ELSE track_stats.album END,
                        album_key = CASE WHEN excluded.album_key != '' THEN excluded.album_key ELSE track_stats.album_key END,
                        listen_seconds = track_stats.listen_seconds + excluded.listen_seconds,
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$tk", state.TrackKey);
                cmd.Parameters.AddWithValue("$title", state.Title);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$album", state.Album);
                cmd.Parameters.AddWithValue("$ak", state.AlbumKey);
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$sec", deltaSeconds);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            // Album
            if (!string.IsNullOrWhiteSpace(state.AlbumKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO album_stats (album_key, album, artist, artist_key, play_count, listen_seconds, total_tracks, first_played_at, last_played_at)
                    VALUES ($ak, $album, $artist, $artk, 0, $sec, $total, $now, $now)
                    ON CONFLICT(album_key) DO UPDATE SET
                        album = excluded.album,
                        artist = excluded.artist,
                        total_tracks = COALESCE(excluded.total_tracks, album_stats.total_tracks),
                        listen_seconds = album_stats.listen_seconds + excluded.listen_seconds,
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$ak", state.AlbumKey);
                cmd.Parameters.AddWithValue("$album", state.Album);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$sec", deltaSeconds);
                cmd.Parameters.AddWithValue("$total", state.AlbumTrackCount.HasValue ? state.AlbumTrackCount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            // Artist
            if (!string.IsNullOrWhiteSpace(state.ArtistKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO artist_stats (artist_key, artist, play_count, listen_seconds, last_played_at)
                    VALUES ($artk, $artist, 0, $sec, $now)
                    ON CONFLICT(artist_key) DO UPDATE SET
                        artist = excluded.artist,
                        listen_seconds = artist_stats.listen_seconds + excluded.listen_seconds,
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$sec", deltaSeconds);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            // Daily log
            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO daily_logs (date_key, listen_seconds, play_count)
                    VALUES ($day, $sec, 0)
                    ON CONFLICT(date_key) DO UPDATE SET
                        listen_seconds = daily_logs.listen_seconds + excluded.listen_seconds;
                    """;
                cmd.Parameters.AddWithValue("$day", todayKey);
                cmd.Parameters.AddWithValue("$sec", deltaSeconds);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void RecordTrackPlay(NowPlayingState state)
    {
        FlushAndRecordTrackPlay(state, 0);
    }

    public void FlushAndRecordTrackPlay(NowPlayingState state, long deltaSeconds, string? dateKeyOverride = null)
    {
        if (string.IsNullOrWhiteSpace(state.TrackKey)) return;

        var sec = Math.Max(0, deltaSeconds);
        var nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        var todayKey = string.IsNullOrWhiteSpace(dateKeyOverride)
            ? DateTime.Now.ToString("yyyy-MM-dd")
            : dateKeyOverride;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO track_stats (track_key, title, artist, album, album_key, artist_key, play_count, listen_seconds, first_played_at, last_played_at)
                    VALUES ($tk, $title, $artist, $album, $ak, $artk, 1, $sec, $now, $now)
                    ON CONFLICT(track_key) DO UPDATE SET
                        title = excluded.title,
                        artist = excluded.artist,
                        album = CASE WHEN excluded.album != '' THEN excluded.album ELSE track_stats.album END,
                        album_key = CASE WHEN excluded.album_key != '' THEN excluded.album_key ELSE track_stats.album_key END,
                        play_count = track_stats.play_count + 1,
                        listen_seconds = track_stats.listen_seconds + excluded.listen_seconds,
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$tk", state.TrackKey);
                cmd.Parameters.AddWithValue("$title", state.Title);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$album", state.Album);
                cmd.Parameters.AddWithValue("$ak", state.AlbumKey);
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$sec", sec);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            if (!string.IsNullOrWhiteSpace(state.AlbumKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO album_stats (album_key, album, artist, artist_key, play_count, listen_seconds, total_tracks, first_played_at, last_played_at)
                    VALUES ($ak, $album, $artist, $artk, 1, $sec, $total, $now, $now)
                    ON CONFLICT(album_key) DO UPDATE SET
                        album = excluded.album,
                        artist = excluded.artist,
                        play_count = album_stats.play_count + 1,
                        listen_seconds = album_stats.listen_seconds + excluded.listen_seconds,
                        total_tracks = COALESCE(excluded.total_tracks, album_stats.total_tracks),
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$ak", state.AlbumKey);
                cmd.Parameters.AddWithValue("$album", state.Album);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$sec", sec);
                cmd.Parameters.AddWithValue("$total", state.AlbumTrackCount.HasValue ? state.AlbumTrackCount.Value : DBNull.Value);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            if (!string.IsNullOrWhiteSpace(state.ArtistKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO artist_stats (artist_key, artist, play_count, listen_seconds, last_played_at)
                    VALUES ($artk, $artist, 1, $sec, $now)
                    ON CONFLICT(artist_key) DO UPDATE SET
                        artist = excluded.artist,
                        play_count = artist_stats.play_count + 1,
                        listen_seconds = artist_stats.listen_seconds + excluded.listen_seconds,
                        last_played_at = excluded.last_played_at;
                    """;
                cmd.Parameters.AddWithValue("$artk", state.ArtistKey);
                cmd.Parameters.AddWithValue("$artist", state.Artist);
                cmd.Parameters.AddWithValue("$sec", sec);
                cmd.Parameters.AddWithValue("$now", nowIso);
                cmd.ExecuteNonQuery();
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO daily_logs (date_key, listen_seconds, play_count)
                    VALUES ($day, $sec, 1)
                    ON CONFLICT(date_key) DO UPDATE SET
                        listen_seconds = daily_logs.listen_seconds + excluded.listen_seconds,
                        play_count = daily_logs.play_count + 1;
                    """;
                cmd.Parameters.AddWithValue("$day", todayKey);
                cmd.Parameters.AddWithValue("$sec", sec);
                cmd.ExecuteNonQuery();
            }

            tx.Commit();
        }
    }

    public void UpdateAlbumTrackTotal(string albumKey, int totalTracks)
    {
        if (string.IsNullOrWhiteSpace(albumKey) || totalTracks <= 0) return;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "UPDATE album_stats SET total_tracks = $total WHERE album_key = $ak;";
            cmd.Parameters.AddWithValue("$total", totalTracks);
            cmd.Parameters.AddWithValue("$ak", albumKey);
            cmd.ExecuteNonQuery();
        }
    }

    public ListeningSnapshot GetListeningSnapshot(string trackKey, string albumKey, string artistKey, long pendingSeconds = 0)
    {
        var snap = new ListeningSnapshot();
        var todayKey = DateTime.Now.ToString("yyyy-MM-dd");

        lock (_lock)
        {
            using var conn = OpenConnection();

            if (!string.IsNullOrWhiteSpace(trackKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT play_count, listen_seconds, first_played_at, last_played_at FROM track_stats WHERE track_key = $tk;";
                cmd.Parameters.AddWithValue("$tk", trackKey);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    snap.TrackPlayCount = r.GetInt32(0);
                    snap.TrackListenSeconds = r.GetInt64(1);
                    snap.TrackFirstPlayedAt = r.GetString(2);
                    snap.TrackLastPlayedAt = r.GetString(3);
                }
            }

            if (!string.IsNullOrWhiteSpace(albumKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT play_count, listen_seconds, total_tracks FROM album_stats WHERE album_key = $ak;";
                cmd.Parameters.AddWithValue("$ak", albumKey);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    snap.AlbumPlayCount = r.GetInt32(0);
                    snap.AlbumListenSeconds = r.GetInt64(1);
                    snap.AlbumTotalTracks = r.IsDBNull(2) ? null : r.GetInt32(2);
                }

                using var countCmd = conn.CreateCommand();
                countCmd.CommandText = "SELECT COUNT(*) FROM track_stats WHERE album_key = $ak AND (play_count > 0 OR listen_seconds >= 15);";
                countCmd.Parameters.AddWithValue("$ak", albumKey);
                snap.AlbumTracksHeard = Convert.ToInt32(countCmd.ExecuteScalar() ?? 0);
            }

            if (!string.IsNullOrWhiteSpace(artistKey))
            {
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT play_count, listen_seconds FROM artist_stats WHERE artist_key = $artk;";
                cmd.Parameters.AddWithValue("$artk", artistKey);
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    snap.ArtistPlayCount = r.GetInt32(0);
                    snap.ArtistListenSeconds = r.GetInt64(1);
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(listen_seconds, 0) FROM daily_logs WHERE date_key = $day;";
                cmd.Parameters.AddWithValue("$day", todayKey);
                var val = cmd.ExecuteScalar();
                snap.TodayListenSeconds = val == null || val == DBNull.Value ? 0 : Convert.ToInt64(val);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(SUM(listen_seconds), 0) FROM daily_logs;";
                var val = cmd.ExecuteScalar();
                snap.TotalListenSeconds = val == null || val == DBNull.Value ? 0 : Convert.ToInt64(val);
            }
        }

        if (pendingSeconds > 0)
        {
            snap.TrackListenSeconds += pendingSeconds;
            if (!string.IsNullOrWhiteSpace(albumKey)) snap.AlbumListenSeconds += pendingSeconds;
            if (!string.IsNullOrWhiteSpace(artistKey)) snap.ArtistListenSeconds += pendingSeconds;
            snap.TodayListenSeconds += pendingSeconds;
            snap.TotalListenSeconds += pendingSeconds;
        }

        return snap;
    }

    public UserRatingEntry? GetUserRating(string targetType, string targetKey)
    {
        if (string.IsNullOrWhiteSpace(targetKey)) return null;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT target_type, target_key, title, artist, album, score, note, updated_at
                FROM user_ratings
                WHERE target_type = $type AND target_key = $key;
                """;
            cmd.Parameters.AddWithValue("$type", targetType);
            cmd.Parameters.AddWithValue("$key", targetKey);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            return new UserRatingEntry
            {
                TargetType = r.GetString(0),
                TargetKey = r.GetString(1),
                Title = r.GetString(2),
                Artist = r.GetString(3),
                Album = r.GetString(4),
                Score = r.IsDBNull(5) ? null : r.GetDouble(5),
                Note = r.GetString(6),
                UpdatedAt = r.GetString(7)
            };
        }
    }

    public UserRatingEntry SaveUserRating(UserRatingEntry entry)
    {
        var nowIso = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
        entry.UpdatedAt = nowIso;
        entry.Note = (entry.Note ?? string.Empty).Trim();

        if (entry.Score.HasValue)
        {
            entry.Score = Math.Round(Math.Clamp(entry.Score.Value, 0.0, 10.0), 1);
        }

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();

            if (!entry.Score.HasValue && string.IsNullOrWhiteSpace(entry.Note))
            {
                cmd.CommandText = "DELETE FROM user_ratings WHERE target_type = $type AND target_key = $key;";
                cmd.Parameters.AddWithValue("$type", entry.TargetType);
                cmd.Parameters.AddWithValue("$key", entry.TargetKey);
                cmd.ExecuteNonQuery();
                return entry;
            }

            cmd.CommandText = """
                INSERT INTO user_ratings (target_type, target_key, title, artist, album, score, note, updated_at)
                VALUES ($type, $key, $title, $artist, $album, $score, $note, $now)
                ON CONFLICT(target_type, target_key) DO UPDATE SET
                    title = excluded.title,
                    artist = excluded.artist,
                    album = excluded.album,
                    score = excluded.score,
                    note = excluded.note,
                    updated_at = excluded.updated_at;
                """;
            cmd.Parameters.AddWithValue("$type", entry.TargetType);
            cmd.Parameters.AddWithValue("$key", entry.TargetKey);
            cmd.Parameters.AddWithValue("$title", entry.Title);
            cmd.Parameters.AddWithValue("$artist", entry.Artist);
            cmd.Parameters.AddWithValue("$album", entry.Album);
            cmd.Parameters.AddWithValue("$score", entry.Score.HasValue ? entry.Score.Value : DBNull.Value);
            cmd.Parameters.AddWithValue("$note", entry.Note);
            cmd.Parameters.AddWithValue("$now", nowIso);
            cmd.ExecuteNonQuery();
        }

        return entry;
    }

    public ArchivePayload GetArchivePayload()
    {
        var payload = new ArchivePayload();
        var todayKey = DateTime.Now.ToString("yyyy-MM-dd");
        var weekStartKey = DateTime.Now.AddDays(-6).ToString("yyyy-MM-dd");

        lock (_lock)
        {
            using var conn = OpenConnection();

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(SUM(listen_seconds),0), COALESCE(SUM(play_count),0) FROM daily_logs;";
                using var r = cmd.ExecuteReader();
                if (r.Read())
                {
                    payload.TotalListenSeconds = r.GetInt64(0);
                    payload.TotalPlays = r.GetInt32(1);
                }
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(listen_seconds,0) FROM daily_logs WHERE date_key = $day;";
                cmd.Parameters.AddWithValue("$day", todayKey);
                var val = cmd.ExecuteScalar();
                payload.TodayListenSeconds = val == null || val == DBNull.Value ? 0 : Convert.ToInt64(val);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COALESCE(SUM(listen_seconds),0) FROM daily_logs WHERE date_key >= $start;";
                cmd.Parameters.AddWithValue("$start", weekStartKey);
                var val = cmd.ExecuteScalar();
                payload.WeekListenSeconds = val == null || val == DBNull.Value ? 0 : Convert.ToInt64(val);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM track_stats;";
                payload.UniqueTracksCount = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM user_ratings WHERE target_type = 'album' AND score IS NOT NULL;";
                payload.RatedAlbumsCount = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            }

            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM user_ratings WHERE target_type = 'track' AND score IS NOT NULL;";
                payload.RatedTracksCount = Convert.ToInt32(cmd.ExecuteScalar() ?? 0);
            }

            // Top played tracks
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT t.track_key, t.title, t.artist, t.album, t.play_count, t.listen_seconds,
                           r.score, r.note, t.last_played_at
                    FROM track_stats t
                    LEFT JOIN user_ratings r ON r.target_type = 'track' AND r.target_key = t.track_key
                    ORDER BY t.play_count DESC, t.listen_seconds DESC
                    LIMIT 100;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    payload.TopTracks.Add(new TrackArchiveItem
                    {
                        TrackKey = r.GetString(0),
                        Title = r.GetString(1),
                        Artist = r.GetString(2),
                        Album = r.GetString(3),
                        PlayCount = r.GetInt32(4),
                        ListenSeconds = r.GetInt64(5),
                        UserScore = r.IsDBNull(6) ? null : r.GetDouble(6),
                        UserNote = r.IsDBNull(7) ? null : r.GetString(7),
                        LastPlayedAt = r.GetString(8)
                    });
                }
            }

            // Top played albums (by listen duration)
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT a.album_key, a.album, a.artist, a.play_count, a.listen_seconds,
                           r.score, r.note, a.last_played_at
                    FROM album_stats a
                    LEFT JOIN user_ratings r ON r.target_type = 'album' AND r.target_key = a.album_key
                    ORDER BY a.listen_seconds DESC, a.play_count DESC
                    LIMIT 100;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    payload.TopAlbums.Add(new AlbumArchiveItem
                    {
                        AlbumKey = r.GetString(0),
                        Album = r.GetString(1),
                        Artist = r.GetString(2),
                        PlayCount = r.GetInt32(3),
                        ListenSeconds = r.GetInt64(4),
                        UserScore = r.IsDBNull(5) ? null : r.GetDouble(5),
                        UserNote = r.IsDBNull(6) ? null : r.GetString(6),
                        UpdatedAt = r.GetString(7)
                    });
                }
            }

            // Rated albums
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT r.target_key, r.album, r.artist,
                           COALESCE(a.play_count, 0), COALESCE(a.listen_seconds, 0),
                           r.score, r.note, r.updated_at
                    FROM user_ratings r
                    LEFT JOIN album_stats a ON a.album_key = r.target_key
                    WHERE r.target_type = 'album'
                    ORDER BY COALESCE(r.score, -1) DESC, r.updated_at DESC
                    LIMIT 150;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    payload.RatedAlbums.Add(new AlbumArchiveItem
                    {
                        AlbumKey = r.GetString(0),
                        Album = r.GetString(1),
                        Artist = r.GetString(2),
                        PlayCount = r.GetInt32(3),
                        ListenSeconds = r.GetInt64(4),
                        UserScore = r.IsDBNull(5) ? null : r.GetDouble(5),
                        UserNote = r.IsDBNull(6) ? null : r.GetString(6),
                        UpdatedAt = r.GetString(7)
                    });
                }
            }

            // Rated tracks
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT r.target_key, r.title, r.artist, r.album,
                           COALESCE(t.play_count, 0), COALESCE(t.listen_seconds, 0),
                           r.score, r.note, r.updated_at
                    FROM user_ratings r
                    LEFT JOIN track_stats t ON t.track_key = r.target_key
                    WHERE r.target_type = 'track'
                    ORDER BY COALESCE(r.score, -1) DESC, r.updated_at DESC
                    LIMIT 150;
                    """;
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    payload.RatedTracks.Add(new TrackArchiveItem
                    {
                        TrackKey = r.GetString(0),
                        Title = r.GetString(1),
                        Artist = r.GetString(2),
                        Album = r.GetString(3),
                        PlayCount = r.GetInt32(4),
                        ListenSeconds = r.GetInt64(5),
                        UserScore = r.IsDBNull(6) ? null : r.GetDouble(6),
                        UserNote = r.IsDBNull(7) ? null : r.GetString(7),
                        LastPlayedAt = r.GetString(8)
                    });
                }
            }
        }

        return payload;
    }

    public string ExportArchiveToFile(string format)
    {
        var exportDir = Path.Combine(DatabaseDirectory, "Exports");
        Directory.CreateDirectory(exportDir);
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        var archive = GetArchivePayload();

        if (format.Equals("csv", StringComparison.OrdinalIgnoreCase))
        {
            var path = Path.Combine(exportDir, $"SleeveNote_{stamp}.csv");
            var sb = new StringBuilder();
            sb.AppendLine("Type,Title,Artist,Album,PlayCount,ListenSeconds,MyScore,MyNote,LastUpdated");

            foreach (var a in archive.RatedAlbums)
            {
                sb.AppendLine(string.Join(",",
                    "AlbumRating",
                    CsvEscape(a.Album),
                    CsvEscape(a.Artist),
                    CsvEscape(a.Album),
                    a.PlayCount,
                    a.ListenSeconds,
                    a.UserScore?.ToString("0.0") ?? "",
                    CsvEscape(a.UserNote ?? ""),
                    CsvEscape(a.UpdatedAt)));
            }

            foreach (var t in archive.TopTracks)
            {
                sb.AppendLine(string.Join(",",
                    "Track",
                    CsvEscape(t.Title),
                    CsvEscape(t.Artist),
                    CsvEscape(t.Album),
                    t.PlayCount,
                    t.ListenSeconds,
                    t.UserScore?.ToString("0.0") ?? "",
                    CsvEscape(t.UserNote ?? ""),
                    CsvEscape(t.LastPlayedAt)));
            }

            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
            return path;
        }
        else
        {
            var path = Path.Combine(exportDir, $"SleeveNote_{stamp}.json");
            File.WriteAllText(path, JsonSerializer.Serialize(archive, JsonOpts), new UTF8Encoding(false));
            return path;
        }
    }

    public string BackupDatabaseToFile(string? destinationPath = null)
    {
        string targetPath;
        if (!string.IsNullOrWhiteSpace(destinationPath))
        {
            var dir = Path.GetDirectoryName(destinationPath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            targetPath = destinationPath;
        }
        else
        {
            var backupDir = Path.Combine(DatabaseDirectory, "Backups");
            Directory.CreateDirectory(backupDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            targetPath = Path.Combine(backupDir, $"companion_backup_{stamp}.db");
        }

        if (File.Exists(targetPath))
        {
            File.Delete(targetPath);
        }

        var destConnString = new SqliteConnectionStringBuilder
        {
            DataSource = targetPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        // Uses SQLite Online Backup API (lock-free hot backup while WAL database stays live)
        using var source = OpenConnection();
        using var destination = new SqliteConnection(destConnString);
        destination.Open();
        source.BackupDatabase(destination);
        destination.Close();
        SqliteConnection.ClearPool(destination);

        return targetPath;
    }

    public string RestoreDatabaseFromFile(string sourceBackupPath)
    {
        if (string.IsNullOrWhiteSpace(sourceBackupPath) || !File.Exists(sourceBackupPath))
        {
            throw new FileNotFoundException("指定的备份数据库文件不存在。", sourceBackupPath);
        }

        var fullSource = Path.GetFullPath(sourceBackupPath);
        var fullTarget = Path.GetFullPath(_dbPath);
        if (string.Equals(fullSource, fullTarget, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不能从当前正在使用的 companion.db 本身恢复。");
        }

        // Validate SQLite integrity & required core tables on a read-only non-pooled connection before touching live DB
        var verifyConnString = new SqliteConnectionStringBuilder
        {
            DataSource = fullSource,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false
        }.ToString();

        using (var verifyConn = new SqliteConnection(verifyConnString))
        {
            verifyConn.Open();
            using (var checkCmd = verifyConn.CreateCommand())
            {
                checkCmd.CommandText = "PRAGMA integrity_check;";
                var integrityResult = Convert.ToString(checkCmd.ExecuteScalar())?.Trim();
                if (!string.Equals(integrityResult, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"备份数据库完整性校验失败（{integrityResult ?? "unknown"}）。");
                }
            }

            using (var tblCmd = verifyConn.CreateCommand())
            {
                tblCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN ('track_stats', 'user_ratings');";
                var foundTables = Convert.ToInt32(tblCmd.ExecuteScalar() ?? 0);
                if (foundTables < 2)
                {
                    throw new InvalidOperationException("所选数据库缺少核心表（track_stats / user_ratings），不是有效的 Sleeve Note 备份。");
                }
            }

            verifyConn.Close();
            SqliteConnection.ClearPool(verifyConn);
        }

        lock (_lock)
        {
            var stamp = DateTime.Now.ToString("yyyyMMddHHmmss");
            var safetyBackupPath = Path.Combine(DatabaseDirectory, $"companion.db.before-restore-{stamp}.bak");
            BackupDatabaseToFile(safetyBackupPath);

            SqliteConnection.ClearAllPools();

            foreach (var suffix in new[] { "-wal", "-shm" })
            {
                var sidecar = fullTarget + suffix;
                if (File.Exists(sidecar))
                {
                    File.Delete(sidecar);
                }
            }

            File.Copy(fullSource, fullTarget, overwrite: true);
            InitializeSchema();
            AppLogger.Info("Database", $"Restored database from '{fullSource}' (previous DB saved to '{safetyBackupPath}')");
            return safetyBackupPath;
        }
    }

    private static string CsvEscape(string s)
    {
        if (s.Contains(',') || s.Contains('"') || s.Contains('\n') || s.Contains('\r'))
        {
            return $"\"{s.Replace("\"", "\"\"")}\"";
        }
        return s;
    }

    public AlbumCritics? GetCachedCritics(string albumKey)
    {
        if (string.IsNullOrWhiteSpace(albumKey)) return null;

        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT payload_json, fetched_at, is_manual FROM critic_cache WHERE album_key = $ak;";
            cmd.Parameters.AddWithValue("$ak", albumKey);
            using var r = cmd.ExecuteReader();
            if (!r.Read()) return null;

            var json = r.GetString(0);
            var isManual = r.GetInt32(2) == 1;
            var critics = JsonSerializer.Deserialize<AlbumCritics>(json, JsonOpts);
            if (critics == null) return null;

            // Manual overrides stay valid indefinitely; newer releases refresh after 7 days; catalog albums 90 days
            if (!isManual)
            {
                var age = DateTimeOffset.UtcNow - critics.FetchedAt;
                var maxAgeDays = (critics.ReleaseYear.HasValue && critics.ReleaseYear.Value >= DateTime.Now.Year - 1) ? 7 : 90;
                if (age.TotalDays > maxAgeDays)
                {
                    return null;
                }
            }

            return critics;
        }
    }

    public void SaveCachedCritics(AlbumCritics critics)
    {
        if (string.IsNullOrWhiteSpace(critics.AlbumKey)) return;

        var json = JsonSerializer.Serialize(critics, JsonOpts);
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO critic_cache (album_key, payload_json, fetched_at, is_manual)
                VALUES ($ak, $json, $at, $manual)
                ON CONFLICT(album_key) DO UPDATE SET
                    payload_json = excluded.payload_json,
                    fetched_at = excluded.fetched_at,
                    is_manual = excluded.is_manual;
                """;
            cmd.Parameters.AddWithValue("$ak", critics.AlbumKey);
            cmd.Parameters.AddWithValue("$json", json);
            cmd.Parameters.AddWithValue("$at", critics.FetchedAt.ToString("O"));
            cmd.Parameters.AddWithValue("$manual", critics.IsManualOverride ? 1 : 0);
            cmd.ExecuteNonQuery();
        }
    }

    public int PurgeOutdatedCriticCache(int minSchemaVersion)
    {
        int removed = 0;
        lock (_lock)
        {
            using var conn = OpenConnection();
            var toDelete = new List<string>();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT album_key, payload_json, is_manual FROM critic_cache;";
                using var r = cmd.ExecuteReader();
                while (r.Read())
                {
                    if (r.GetInt32(2) == 1) continue; // Never delete user's manual overrides!
                    var key = r.GetString(0);
                    var json = r.GetString(1);
                    try
                    {
                        var item = JsonSerializer.Deserialize<AlbumCritics>(json, JsonOpts);
                        if (item == null || item.CacheSchemaVersion < minSchemaVersion)
                        {
                            toDelete.Add(key);
                        }
                    }
                    catch
                    {
                        toDelete.Add(key);
                    }
                }
            }

            foreach (var key in toDelete)
            {
                using var del = conn.CreateCommand();
                del.CommandText = "DELETE FROM critic_cache WHERE album_key = $ak;";
                del.Parameters.AddWithValue("$ak", key);
                removed += del.ExecuteNonQuery();
            }
        }
        return removed;
    }

    public AppSettings LoadSettings()
    {
        lock (_lock)
        {
            using var conn = OpenConnection();
            AppSettings? loaded = null;
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT value_json FROM app_settings WHERE key = 'main';";
                var val = cmd.ExecuteScalar() as string;
                if (!string.IsNullOrWhiteSpace(val))
                {
                    try
                    {
                        loaded = JsonSerializer.Deserialize<AppSettings>(val, JsonOpts);
                    }
                    catch { }
                }
            }

            if (loaded != null)
            {
                loaded.Thresholds ??= new DisplayThresholds();
                loaded.SectionOrder = AppSettings.NormalizeSectionOrder(loaded.SectionOrder);

                // One-time v11 migration: hide Wikipedia global certified sales fallback by default
                using var migCheck = conn.CreateCommand();
                migCheck.CommandText = "SELECT value_json FROM app_settings WHERE key = 'mig_hide_cert_fallback_v11';";
                var migrated = migCheck.ExecuteScalar() as string;
                if (string.IsNullOrWhiteSpace(migrated))
                {
                    loaded.Thresholds.ShowCertifiedSalesFallback = false;
                    using var tx = conn.BeginTransaction();
                    using (var upd = conn.CreateCommand())
                    {
                        upd.Transaction = tx;
                        upd.CommandText = """
                            INSERT INTO app_settings (key, value_json)
                            VALUES ('main', $json)
                            ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json;
                            """;
                        upd.Parameters.AddWithValue("$json", JsonSerializer.Serialize(loaded, JsonOpts));
                        upd.ExecuteNonQuery();
                    }
                    using (var mark = conn.CreateCommand())
                    {
                        mark.Transaction = tx;
                        mark.CommandText = """
                            INSERT INTO app_settings (key, value_json)
                            VALUES ('mig_hide_cert_fallback_v11', 'true')
                            ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json;
                            """;
                        mark.ExecuteNonQuery();
                    }
                    tx.Commit();
                }

                return loaded;
            }
        }
        return new AppSettings();
    }

    public void SaveSettings(AppSettings settings)
    {
        var json = JsonSerializer.Serialize(settings, JsonOpts);
        lock (_lock)
        {
            using var conn = OpenConnection();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO app_settings (key, value_json)
                VALUES ('main', $json)
                ON CONFLICT(key) DO UPDATE SET value_json = excluded.value_json;
                """;
            cmd.Parameters.AddWithValue("$json", json);
            cmd.ExecuteNonQuery();
        }
    }
}
