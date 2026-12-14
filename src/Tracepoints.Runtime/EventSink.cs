using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Tracepoints.Runtime;

// Keep slow receivers off application threads and independent of the lossless Parquet queue.
internal sealed class EventSink
{
    private record struct Hit(byte[] Bytes, long Timestamp, string? TraceId, string? SpanId, int Flags);
    private record Point(string Name, string Site, JsonElement[] Columns);
    private readonly Dictionary<int, Point> _points = new();
    private readonly BlockingCollection<Hit> _queue = new(4096);
    private readonly Thread _worker;
    private readonly bool _console;
    private readonly string _service;
    private HttpClient? _client;
    private long _pendingBytes, _dropped;
    private static string? Env(string key) => Environment.GetEnvironmentVariable(key) is { Length: > 0 } s ? s : null;

    public EventSink(string schema, bool console, bool otel)
    {
        _console = console;
        _service = Env("OTEL_SERVICE_NAME") ?? AppDomain.CurrentDomain.FriendlyName;
        var root = JsonSerializer.Deserialize<JsonElement>(schema);
        var traces = root.GetProperty("traces").EnumerateArray().ToDictionary(
            t => t.GetProperty("name").GetString()!, t => t.GetProperty("columns").EnumerateArray().ToArray());
        foreach (var p in root.GetProperty("points").EnumerateArray())
        {
            var name = p.GetProperty("trace").GetString()!;
            _points.Add(p.GetProperty("id").GetInt32(), new(name, p.GetProperty("site").GetString()!, traces[name]));
        }
        if (otel)
        {
            try
            {
                var url = Env("OTEL_EXPORTER_OTLP_LOGS_ENDPOINT") ??
                    (Env("OTEL_EXPORTER_OTLP_ENDPOINT") ?? "http://localhost:4318").TrimEnd('/') + "/v1/logs";
                var uri = new Uri(url, UriKind.Absolute);
                if (uri.Scheme is not ("http" or "https")) throw new FormatException();
                _client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
                    { BaseAddress = uri, Timeout = TimeSpan.FromSeconds(3) };
                var headers = Env("OTEL_EXPORTER_OTLP_LOGS_HEADERS") ?? Env("OTEL_EXPORTER_OTLP_HEADERS") ?? "";
                foreach (var pair in headers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var parts = pair.Split('=', 2);
                    if (parts.Length != 2) throw new FormatException();
                    _client.DefaultRequestHeaders.Add(parts[0], Uri.UnescapeDataString(parts[1]));
                }
            }
            catch (Exception)
            {
                DisableExporter("invalid endpoint or headers");
            }
        }
        _worker = new Thread(Run) { IsBackground = true, Name = "tracepoints-events" };
        _worker.Start();
    }

    public void Offer(ReadOnlySpan<byte> record)
    {
        if (!_console && _client == null) return;
        if (Interlocked.Add(ref _pendingBytes, record.Length) <= 16 * 1024 * 1024)
        {
            var a = Activity.Current;
            if (a?.IdFormat != ActivityIdFormat.W3C) a = null;
            try
            {
                if (_queue.TryAdd(new(record.ToArray(), (DateTime.UtcNow.Ticks - DateTime.UnixEpoch.Ticks) * 100,
                    a?.TraceId.ToHexString(), a?.SpanId.ToHexString(), (int)(a?.ActivityTraceFlags ?? 0)))) return;
            }
            catch (InvalidOperationException) { } // racing process exit
        }
        Interlocked.Add(ref _pendingBytes, -record.Length);
        Interlocked.Increment(ref _dropped);
    }

    public void Complete()
    {
        _queue.CompleteAdding();
        if (!_worker.Join(TimeSpan.FromSeconds(5))) Console.Error.WriteLine("[tracepoints] event flush timed out");
        if (_dropped != 0) Console.Error.WriteLine($"[tracepoints] event queue full: dropped {_dropped} events");
    }

    private void Run()
    {
        try
        {
            var logs = new List<object>(256);
            foreach (var first in _queue.GetConsumingEnumerable())
            {
                var hit = first;
                long until = Environment.TickCount64 + 200;
                int bytes = 0;
                do
                {
                    bytes += hit.Bytes.Length;
                    Interlocked.Add(ref _pendingBytes, -hit.Bytes.Length);
                    Decode(hit, logs);
                } while (_client != null && logs.Count < 256 && bytes < 512 * 1024 &&
                    _queue.TryTake(out hit, (int)Math.Max(0, until - Environment.TickCount64)));
                if (logs.Count == 0) continue;
                try { Export(logs); }
                catch (Exception e) { DisableExporter(e.GetType().Name); }
                logs.Clear();
            }
        }
        catch (Exception e) { Console.Error.WriteLine($"[tracepoints] events stopped: {e.GetType().Name}"); }
        finally { _client?.Dispose(); }
    }

    private void DisableExporter(string reason)
    {
        _client?.Dispose();
        _client = null;
        Console.Error.WriteLine($"[tracepoints] otel disabled: {reason}");
    }

    private void Export(List<object> logs)
    {
        var resource = new { attributes = new[] { Attribute("service.name", _service) } };
        var scopeLogs = new[] { new { scope = new { name = "Tracepoints" }, logRecords = logs } };
        var request = new { resourceLogs = new[] { new { resource, scopeLogs } } };
        using var content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(request));
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = _client!.PostAsync("", content).GetAwaiter().GetResult();
        if (!response.IsSuccessStatusCode) DisableExporter($"HTTP {(int)response.StatusCode}");
    }

    private static object Attribute(string key, object data)
    {
        object value = data switch
        {
            bool b => new { boolValue = b },
            int or long => new { intValue = Convert.ToString(data, CultureInfo.InvariantCulture) },
            double d => new { doubleValue = d },
            _ => new { stringValue = Convert.ToString(data, CultureInfo.InvariantCulture) }
        };
        return new { key, value };
    }

    private void Decode(Hit hit, List<object> logs)
    {
        ReadOnlySpan<byte> bytes = hit.Bytes;
        var point = _points[Take<int>(ref bytes)];
        var seq = Take<long>(ref bytes);
        var thread = Take<int>(ref bytes);
        var captures = new Dictionary<string, object?>();
        foreach (var col in point.Columns)
            captures[col.GetProperty("name").GetString()!] = Take<byte>(ref bytes) == 0 ? null : ReadValue(col, ref bytes);
        if (_console) Console.Error.WriteLine(JsonSerializer.Serialize(new { trace = point.Name, seq, thread, captures }));
        if (_client == null) return;
        var attributes = new List<object> { Attribute("tp.seq", seq), Attribute("tp.thread", thread), Attribute("tp.site", point.Site) };
        foreach (var (key, value) in captures)
            if (value != null) attributes.Add(Attribute(key, value));
        var log = new Dictionary<string, object> {
            ["timeUnixNano"] = hit.Timestamp.ToString(CultureInfo.InvariantCulture), ["eventName"] = point.Name,
            ["body"] = new { stringValue = point.Name }, ["attributes"] = attributes
        };
        if (hit.TraceId != null)
        {
            log["traceId"] = hit.TraceId;
            log["spanId"] = hit.SpanId!;
            log["flags"] = hit.Flags;
        }
        logs.Add(log);
    }

    private static T Take<T>(ref ReadOnlySpan<byte> bytes) where T : unmanaged
    {
        var value = MemoryMarshal.Read<T>(bytes);
        bytes = bytes[System.Runtime.CompilerServices.Unsafe.SizeOf<T>()..];
        return value;
    }

    private static object ReadValue(JsonElement col, ref ReadOnlySpan<byte> bytes)
    {
        switch (col.GetProperty("store").GetString())
        {
            case "Bool": return Take<byte>(ref bytes) != 0;
            case "I4": case "I8":
                long n = col.GetProperty("store").GetString() == "I4" ? Take<int>(ref bytes) : Take<long>(ref bytes);
                if (col.TryGetProperty("enum", out var names) && names.ValueKind == JsonValueKind.Object &&
                    names.TryGetProperty(n.ToString(CultureInfo.InvariantCulture), out var name)) return name.GetString()!;
                return col.GetProperty("kind").GetString() switch {
                    "char" => ((char)n).ToString(), "u64" => unchecked((ulong)n).ToString(CultureInfo.InvariantCulture), _ => n };
            case "Dec": return Take<decimal>(ref bytes);
            case "TimeSpan": return Take<long>(ref bytes);
            case "DateTime": return Take<DateTime>(ref bytes).ToString("O", CultureInfo.InvariantCulture);
            case "R8":
                double d = Take<double>(ref bytes);
                return double.IsFinite(d) ? d : d.ToString(CultureInfo.InvariantCulture);
            case "Str":
                int size = Take<int>(ref bytes);
                var text = Encoding.UTF8.GetString(bytes[..size]);
                bytes = bytes[size..];
                return text;
            default: throw new InvalidDataException("Unknown capture type");
        }
    }
}
