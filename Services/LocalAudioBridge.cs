using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace InterviewPilot.Services;

/// <summary>
/// Minimal local HTTP server that exposes the assistant's synthesized reply WAV files
/// to a browser page. The portal loads mic-bridge.js, which overrides
/// navigator.mediaDevices.getUserMedia so the WebRTC call's microphone is fed by
/// these WAVs, without needing a virtual audio cable.
/// Endpoints:
///   GET /health      -> JSON status
///   GET /next.wav?after=N -> next published WAV with sequence > N
///   GET /latest.wav  -> most recent WAV
///   GET /mic-bridge.js -> the bridge client script
/// </summary>
public sealed class LocalAudioBridge : IDisposable
{
    private const int DefaultPort = 17800;
    private const int MaxChunks = 300;

    private readonly object _gate = new();
    private readonly SortedDictionary<long, byte[]> _chunks = new();
    private TcpListener? _listener;
    private readonly CancellationTokenSource _cts = new();
    private Task? _acceptTask;
    private long _nextSequence = 1;
    private long _latestSequence = 0;
    private long _stopVersion = 0;

    public int Port { get; }
    public long StopVersion => _stopVersion;

    public LocalAudioBridge() : this(DefaultPort) { }

    public LocalAudioBridge(int port)
    {
        Port = port;
    }

    public void Start()
    {
        _listener = new TcpListener(IPAddress.Loopback, Port);
        _listener.Start();
        _acceptTask = Task.Run(AcceptLoopAsync);
    }

    public void Publish(byte[] wav)
    {
        if (wav is null || wav.Length == 0) return;

        lock (_gate)
        {
            var seq = _nextSequence++;
            _chunks[seq] = wav;
            _latestSequence = seq;

            while (_chunks.Count > MaxChunks)
            {
                var first = _chunks.Keys.First();
                _chunks.Remove(first);
            }
        }
    }

    public void Stop()
    {
        lock (_gate)
        {
            _stopVersion++;
            _chunks.Clear();
        }
    }

    public (long seq, byte[] wav)? GetNext(long after)
    {
        lock (_gate)
        {
            foreach (var seq in _chunks.Keys)
            {
                if (seq <= after) continue;
                if (_chunks.TryGetValue(seq, out var wav))
                {
                    return (seq, wav);
                }
            }

            return null;
        }
    }

    public (long seq, byte[] wav)? GetLatest()
    {
        lock (_gate)
        {
            if (_chunks.Count == 0) return null;

            var seq = _chunks.Keys.Last();
            if (_chunks.TryGetValue(seq, out var wav))
            {
                return (seq, wav);
            }

            return null;
        }
    }

    public long LatestSequence
    {
        get { lock (_gate) { return _latestSequence; } }
    }

    public int ChunkCount
    {
        get { lock (_gate) { return _chunks.Count; } }
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                var listener = _listener ?? throw new InvalidOperationException("The bridge listener is not started.");
                client = await listener.AcceptTcpClientAsync(_cts.Token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                continue;
            }

            _ = Task.Run(() => HandleClientAsync(client));
        }
    }

    private static async Task<string?> ReadRequestAsync(TcpClient client)
    {
        var buffer = new byte[8192];
        var sb = new StringBuilder();
        var headerEnd = -1;

        while (headerEnd < 0)
        {
            var read = await client.GetStream().ReadAsync(buffer);
            if (read == 0) break;

            sb.Append(Encoding.ASCII.GetString(buffer, 0, read));
            var text = sb.ToString();
            headerEnd = text.IndexOf("\r\n\r\n");
            if (headerEnd < 0) break;
        }

        if (headerEnd < 0) return null;
        return sb.ToString();
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            var request = await ReadRequestAsync(client);
            if (request is null) return;

            var lines = request.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) return;

            var requestLine = lines[0];
            var parts = requestLine.Split(' ');
            if (parts.Length < 2) return;

            var method = parts[0];
            var target = parts[1];

            if (method == "OPTIONS")
            {
                await WriteResponseAsync(client, 204, "No Content", null, null, null);
                return;
            }

            if (method != "GET")
            {
                await WriteResponseAsync(client, 405, "Method Not Allowed", null, null, null);
                return;
            }

            var path = target?.Split('?')[0] ?? "/";
            var query = string.Empty;
            if (target?.Contains('?') == true)
            {
                query = target.Substring(target.IndexOf('?') + 1);
            }
            var parameters = new Dictionary<string, string>();
            if (query.Length > 0)
            {
                foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
                {
                    var kv = pair.Split('=');
                    if (kv.Length == 2) parameters[kv[0]] = kv[1];
                }
            }

            switch (path)
            {
                case "/health":
                {
                    var json = $"{{\"ok\":true,\"port\":{Port},\"latest\":{LatestSequence},\"chunks\":{ChunkCount},\"stop\":{StopVersion}}}";
                    var bytes = Encoding.UTF8.GetBytes(json);
                    await WriteResponseAsync(client, 200, "OK", bytes, "application/json; charset=utf-8", null);
                    break;
                }
                case "/next.wav":
                {
                    if (!long.TryParse(parameters.GetValueOrDefault("after"), out var after))
                    {
                        await WriteResponseAsync(client, 400, "Bad Request", null, null, null);
                        break;
                    }

                    var next = GetNext(after);
                    if (next is null)
                    {
                        var headers = new Dictionary<string, string>
                        {
                            ["X-InterviewPilot-Latest"] = LatestSequence.ToString(),
                            ["X-InterviewPilot-Stop"] = StopVersion.ToString()
                        };
                        await WriteResponseAsync(client, 204, "No Content", null, null, headers);
                    }
                    else
                    {
                        var headers = new Dictionary<string, string>
                        {
                            ["X-InterviewPilot-Sequence"] = next.Value.seq.ToString(),
                            ["X-InterviewPilot-Stop"] = StopVersion.ToString()
                        };
                        await WriteResponseAsync(client, 200, "OK", next.Value.wav, "audio/wav", headers);
                    }

                    break;
                }
                case "/latest.wav":
                {
                    var latest = GetLatest();
                    if (latest is null)
                    {
                        var headers = new Dictionary<string, string>
                        {
                            ["X-InterviewPilot-Latest"] = LatestSequence.ToString(),
                            ["X-InterviewPilot-Stop"] = StopVersion.ToString()
                        };
                        await WriteResponseAsync(client, 204, "No Content", null, null, headers);
                    }
                    else
                    {
                        var headers = new Dictionary<string, string>
                        {
                            ["X-InterviewPilot-Sequence"] = latest.Value.seq.ToString(),
                            ["X-InterviewPilot-Stop"] = StopVersion.ToString()
                        };
                        await WriteResponseAsync(client, 200, "OK", latest.Value.wav, "audio/wav", headers);
                    }

                    break;
                }
                case "/mic-bridge.js":
                {
                    var scriptPath = Path.Combine(AppContext.BaseDirectory, "mic-bridge.js");
                    if (!File.Exists(scriptPath))
                    {
                        await WriteResponseAsync(client, 404, "Not Found", null, null, null);
                    }
                    else
                    {
                        var bytes = File.ReadAllBytes(scriptPath);
                        await WriteResponseAsync(client, 200, "OK", bytes, "application/javascript; charset=utf-8", null);
                    }

                    break;
                }
                default:
                    await WriteResponseAsync(client, 404, "Not Found", null, null, null);
                    break;
            }
        }
        catch
        {
            // Client disconnected or a malformed request. Ignore.
        }
        finally
        {
            try { client.Close(); } catch { }
        }
    }

    private static async Task WriteResponseAsync(
        TcpClient client,
        int statusCode,
        string statusText,
        byte[]? content,
        string? contentType,
        Dictionary<string, string>? headers)
    {
        var sb = new StringBuilder();
        sb.Append($"HTTP/1.1 {statusCode} {statusText}\r\n");
        if (contentType is not null)
        {
            sb.Append($"Content-Type: {contentType}\r\n");
        }

        if (headers is not null)
        {
            foreach (var header in headers)
            {
                sb.Append($"{header.Key}: {header.Value}\r\n");
            }
        }

        sb.Append("Access-Control-Allow-Origin: *\r\n");
        sb.Append("Access-Control-Allow-Methods: GET, OPTIONS\r\n");
        sb.Append("Access-Control-Allow-Headers: *\r\n");
        sb.Append("Access-Control-Expose-Headers: X-InterviewPilot-Sequence, X-InterviewPilot-Latest, X-InterviewPilot-Stop\r\n");
        sb.Append("Cache-Control: no-store\r\n");

        if (content is not null)
        {
            sb.Append($"Content-Length: {content.Length}\r\n");
        }

        sb.Append("Connection: close\r\n\r\n");

        var head = Encoding.ASCII.GetBytes(sb.ToString());
        using var stream = client.GetStream();
        await stream.WriteAsync(head);

        if (content is not null && content.Length > 0)
        {
            await stream.WriteAsync(content);
        }
    }

    public void Dispose()
    {
        try { _cts.Cancel(); } catch { }

        if (_listener is not null)
        {
            try { _listener.Stop(); } catch { }
        }
    }
}
