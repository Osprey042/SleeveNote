using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using AppleMusicCompanion.Models;

namespace AppleMusicCompanion.Services;

public sealed record LocalSyncEvent(string Source, int Count, List<string> PreviewTop3);

/// <summary>
/// Loopback-only HTTP sync server (127.0.0.1:47832..47836) using raw TcpListener so no admin rights,
/// URL ACL registration, or Windows Firewall prompts are required.
/// </summary>
public sealed class LocalSyncServerService : IDisposable
{
    private const int BasePort = 47832;
    private const int PortAttempts = 5;
    private const int MaxBodyBytes = 1024 * 1024; // 1 MB safety cap

    private static readonly string[] AllowedOriginHosts =
    {
        "rateyourmusic.com",
        "albumoftheyear.org",
        "chartmasters.org"
    };

    private readonly OfflineRankingsService _offline;
    private readonly CancellationTokenSource _cts = new();
    private TcpListener? _listener;
    private Task? _acceptTask;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public bool IsRunning { get; private set; }
    public int Port { get; private set; }
    public event Action<LocalSyncEvent>? SyncReceived;

    public LocalSyncServerService(OfflineRankingsService offline)
    {
        _offline = offline;
    }

    public void Start()
    {
        if (IsRunning) return;

        for (int port = BasePort; port < BasePort + PortAttempts; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Start();
                _listener = listener;
                Port = port;
                IsRunning = true;
                _acceptTask = Task.Run(() => AcceptLoopAsync(listener, _cts.Token));
                AppLogger.Info("LocalSync", $"Listening on http://127.0.0.1:{Port}");
                return;
            }
            catch (SocketException ex)
            {
                AppLogger.Warn("LocalSync", $"Port {port} unavailable: {ex.Message}");
            }
        }
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptTcpClientAsync(ct);
                _ = Task.Run(() => HandleClientAsync(client, ct), ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LocalSync", $"Accept error: {ex.Message}");
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using var stream = client.GetStream();

                var req = await ReadHttpRequestAsync(stream, ct);
                if (req == null) return;

                if (!string.IsNullOrWhiteSpace(req.Origin) && !IsAllowedOrigin(req.Origin))
                {
                    await WriteResponseAsync(stream, 403, "Forbidden",
                        JsonSerializer.Serialize(new { ok = false, error = "origin_not_allowed" }), null, ct);
                    return;
                }

                if (req.Method.Equals("OPTIONS", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteResponseAsync(stream, 204, "No Content", null, req.Origin, ct);
                    return;
                }

                if (req.Method.Equals("GET", StringComparison.OrdinalIgnoreCase)
                    && (req.Path == "/health" || req.Path == "/"))
                {
                    var payload = JsonSerializer.Serialize(new
                    {
                        ok = true,
                        app = "SleeveNote",
                        legacyApp = "AppleMusicCompanion",
                        port = Port
                    }, JsonOpts);
                    await WriteResponseAsync(stream, 200, "OK", payload, req.Origin, ct);
                    return;
                }

                if (req.Method.Equals("POST", StringComparison.OrdinalIgnoreCase)
                    && req.Path == "/sync")
                {
                    if (string.IsNullOrWhiteSpace(req.Body))
                    {
                        await WriteResponseAsync(stream, 400, "Bad Request",
                            JsonSerializer.Serialize(new { ok = false, error = "empty_body" }), req.Origin, ct);
                        return;
                    }

                    var (status, statusText, responseJson) = ProcessSyncPayload(req.Body);
                    await WriteResponseAsync(stream, status, statusText, responseJson, req.Origin, ct);
                    return;
                }

                await WriteResponseAsync(stream, 404, "Not Found",
                    JsonSerializer.Serialize(new { ok = false, error = "not_found" }), req.Origin, ct);
            }
            catch (Exception ex)
            {
                AppLogger.Warn("LocalSync", $"Request error: {ex.Message}");
            }
        }
    }

    private (int Status, string StatusText, string Body) ProcessSyncPayload(string jsonBody)
    {
        SyncRequest? payload;
        try
        {
            payload = JsonSerializer.Deserialize<SyncRequest>(jsonBody, JsonOpts);
        }
        catch (Exception ex)
        {
            AppLogger.Warn("LocalSync", $"Invalid sync JSON payload: {ex.Message}");
            return (400, "Bad Request", JsonSerializer.Serialize(new { ok = false, error = "invalid_json" }));
        }

        if (payload == null || payload.Items == null || payload.Items.Count == 0)
        {
            return (200, "OK", JsonSerializer.Serialize(new { ok = true, imported = 0, source = payload?.Source ?? "unknown" }));
        }

        var source = (payload.Source ?? "unknown").Trim().ToLowerInvariant();
        int imported = 0;
        var preview = new List<string>();

        if (source is "aoty_list" or "2010s")
        {
            var listItems = payload.Items
                .Where(x => x.Rank.HasValue)
                .Select(x => new DecadeRankRecord
                {
                    Rank = x.Rank!.Value,
                    Artist = x.Artist ?? string.Empty,
                    Album = x.Album ?? string.Empty,
                    Year = payload.Year ?? 2010
                });
            (imported, preview) = _offline.MergeSyncedListItems(
                source == "2010s" ? "2010s" : "yearend",
                payload.Year,
                listItems);
        }
        else if (source is "chartmasters" or "cm_sales")
        {
            var cmItems = payload.Items.Select(x => new CmSalesOfflineRecord
            {
                Artist = x.Artist ?? string.Empty,
                Album = x.Album ?? string.Empty,
                CspcEas = x.CspcEas,
                PureSales = x.PureSales,
                SourceUrl = x.Url
            });
            (imported, preview) = _offline.MergeSyncedCmSales(cmItems);
        }
        else if (source is "rym_album" or "rym_chart" or "aoty_album" or "aoty_users")
        {
            var scoreItems = payload.Items.Select(x => new UserScoreOfflineRecord
            {
                Artist = x.Artist ?? string.Empty,
                Album = x.Album ?? string.Empty,
                Rym = x.Rym,
                RymRank = x.RymRank,
                Aoty = x.Aoty,
                AotyCount = x.AotyCount
            });
            (imported, preview) = _offline.MergeSyncedUserScores(scoreItems);
        }
        else
        {
            return (400, "Bad Request", JsonSerializer.Serialize(new { ok = false, error = "unsupported_source" }));
        }

        if (imported > 0)
        {
            SyncReceived?.Invoke(new LocalSyncEvent(source, imported, preview));
        }

        return (200, "OK", JsonSerializer.Serialize(new
        {
            ok = true,
            imported,
            source
        }, JsonOpts));
    }

    private sealed class HttpRequestData
    {
        public required string Method { get; init; }
        public required string Path { get; init; }
        public string? Origin { get; init; }
        public string Body { get; init; } = string.Empty;
    }

    private sealed class SyncRequest
    {
        public string? Source { get; set; }
        public int? Year { get; set; }
        public List<SyncItem>? Items { get; set; }
    }

    private sealed class SyncItem
    {
        public int? Rank { get; set; }
        public string? Artist { get; set; }
        public string? Album { get; set; }
        public double? Rym { get; set; }
        public int? RymRank { get; set; }
        public int? Aoty { get; set; }
        public int? AotyCount { get; set; }
        public long? CspcEas { get; set; }
        public long? PureSales { get; set; }
        public string? Url { get; set; }
    }

    private static async Task<HttpRequestData?> ReadHttpRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        using var headerMs = new MemoryStream();
        var buf = new byte[4096];
        int headerEnd = -1;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(5000);

        while (headerMs.Length < 32768)
        {
            int read = await stream.ReadAsync(buf.AsMemory(0, buf.Length), timeoutCts.Token);
            if (read <= 0) return null;
            headerMs.Write(buf, 0, read);

            var arr = headerMs.GetBuffer();
            int len = (int)headerMs.Length;
            headerEnd = IndexOfHeaderEnd(arr, len);
            if (headerEnd >= 0) break;
        }

        if (headerEnd < 0) return null;

        var allBytes = headerMs.ToArray();
        var headerText = Encoding.ASCII.GetString(allBytes, 0, headerEnd);
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var reqParts = lines[0].Split(' ');
        if (reqParts.Length < 2) return null;

        string method = reqParts[0].Trim();
        string rawTarget = reqParts[1].Trim();
        int qIdx = rawTarget.IndexOf('?');
        string path = qIdx >= 0 ? rawTarget[..qIdx] : rawTarget;

        int contentLength = 0;
        string? origin = null;

        for (int i = 1; i < lines.Length; i++)
        {
            int colon = lines[i].IndexOf(':');
            if (colon <= 0) continue;
            var name = lines[i][..colon].Trim();
            var value = lines[i][(colon + 1)..].Trim();

            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                int.TryParse(value, out contentLength);
            }
            else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase))
            {
                origin = value;
            }
        }

        if (contentLength < 0 || contentLength > MaxBodyBytes) return null;

        int bodyStart = headerEnd + 4;
        int alreadyRead = allBytes.Length - bodyStart;
        string body = string.Empty;

        if (contentLength > 0)
        {
            var bodyBuf = new byte[contentLength];
            int copied = Math.Min(alreadyRead, contentLength);
            if (copied > 0)
            {
                Buffer.BlockCopy(allBytes, bodyStart, bodyBuf, 0, copied);
            }

            int offset = copied;
            while (offset < contentLength)
            {
                int read = await stream.ReadAsync(bodyBuf.AsMemory(offset, contentLength - offset), timeoutCts.Token);
                if (read <= 0) break;
                offset += read;
            }

            body = Encoding.UTF8.GetString(bodyBuf, 0, offset);
        }

        return new HttpRequestData
        {
            Method = method,
            Path = path,
            Origin = origin,
            Body = body
        };
    }

    private static int IndexOfHeaderEnd(byte[] data, int length)
    {
        for (int i = 0; i <= length - 4; i++)
        {
            if (data[i] == '\r' && data[i + 1] == '\n' && data[i + 2] == '\r' && data[i + 3] == '\n')
                return i;
        }
        return -1;
    }

    public static bool IsAllowedOrigin(string? origin)
    {
        if (string.IsNullOrWhiteSpace(origin)) return false;
        var trimmed = origin.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;

        // Allow browser userscript extension origins (Tampermonkey / Violentmonkey MV3 in Edge/Chrome/Firefox)
        if (uri.Scheme.Equals("chrome-extension", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("moz-extension", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("extension", StringComparison.OrdinalIgnoreCase)
            || uri.Scheme.Equals("safari-web-extension", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)
            && !uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrEmpty(uri.UserInfo)) return false;

        var host = uri.Host;
        foreach (var allowed in AllowedOriginHosts)
        {
            if (host.Equals(allowed, StringComparison.OrdinalIgnoreCase)
                || host.EndsWith("." + allowed, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static async Task WriteResponseAsync(NetworkStream stream, int statusCode, string statusText, string? jsonBody, string? origin, CancellationToken ct)
    {
        var allowOrigin = IsAllowedOrigin(origin) ? origin!.Trim() : null;
        var bodyBytes = string.IsNullOrEmpty(jsonBody) ? Array.Empty<byte>() : Encoding.UTF8.GetBytes(jsonBody);

        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {statusText}\r\n");
        if (allowOrigin != null)
        {
            sb.Append($"Access-Control-Allow-Origin: {allowOrigin}\r\n");
            sb.Append("Vary: Origin\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, POST, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: Content-Type\r\n");
            sb.Append("Access-Control-Allow-Private-Network: true\r\n");
        }
        sb.Append("Connection: close\r\n");
        if (bodyBytes.Length > 0)
        {
            sb.Append("Content-Type: application/json; charset=utf-8\r\n");
        }
        sb.Append($"Content-Length: {bodyBytes.Length}\r\n\r\n");

        var headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
        await stream.WriteAsync(headerBytes, ct);
        if (bodyBytes.Length > 0)
        {
            await stream.WriteAsync(bodyBytes, ct);
        }
        await stream.FlushAsync(ct);
    }

    public void Dispose()
    {
        IsRunning = false;
        try { _cts.Cancel(); } catch (Exception ex) { AppLogger.Warn("LocalSync", $"Dispose cancel error: {ex.Message}"); }
        try { _listener?.Stop(); } catch (Exception ex) { AppLogger.Warn("LocalSync", $"Dispose stop error: {ex.Message}"); }
        try { _cts.Dispose(); } catch (Exception ex) { AppLogger.Warn("LocalSync", $"Dispose CTS error: {ex.Message}"); }
    }
}
