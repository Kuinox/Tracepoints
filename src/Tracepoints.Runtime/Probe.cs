using System.Runtime.CompilerServices;
using System.Text;

namespace Tracepoints.Runtime;

/// <summary>Per-thread record buffer. Woven code only passes it between Probe calls.</summary>
public sealed class TpBuffer
{
    internal byte[] Data;
    internal int Pos;
    internal int Committed;
    internal TpBuffer(byte[] data) => Data = data;
}

/// <summary>
/// Entry points called by woven IL. The hot path only appends bytes to a thread-local buffer:
///   Begin(pointId)  -> [i32 pointId][i64 seq][i32 managedThreadId]
///   Write*(b, v)    -> [u8 present][payload]   (one per capture, in schema order)
///   End(b)          -> commits the record
/// Full buffers go to <see cref="ParquetSink"/>, whose thread turns them into Parquet columns.
/// Woven code computes every captured value (running user getters / ToString) before Begin,
/// so no user code runs while a record is open and re-entrancy is safe.
/// </summary>
public static class Probe
{
    internal const int ChunkSize = 1 << 20;
    internal const int FlushThreshold = ChunkSize - (64 << 10);

    [ThreadStatic] private static TpBuffer? t_buffer;
    private static long s_seq;
    private static ParquetSink? s_sink;
    private static EventSink? s_events;
    private static bool s_initialized;
    private static readonly object s_gate = new();
    private static readonly List<TpBuffer> s_buffers = new();
    private static volatile bool s_closed;

    /// <summary>Called by the module initializer of every woven assembly; the first call wins.</summary>
    public static void Init(string schemaJson)
    {
        lock (s_gate)
        {
            if (s_initialized || s_closed) return;
            s_initialized = true;
            var sinks = (Environment.GetEnvironmentVariable("TP_SINK") ?? "parquet")
                .Split(',', StringSplitOptions.TrimEntries).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (sinks.Remove("parquet"))
            {
                try { s_sink = new ParquetSink(schemaJson); }
                catch (Exception e) { Console.Error.WriteLine($"[tracepoints] parquet disabled: {e.Message}"); }
            }
            bool console = sinks.Remove("console"), otel = sinks.Remove("otel");
            if (sinks.Count != 0) Console.Error.WriteLine("[tracepoints] unknown TP_SINK entry; expected parquet, console or otel");
            if (console || otel) s_events = new EventSink(schemaJson, console, otel);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Shutdown();
        }
    }

    /// <summary>Flushes every buffer and closes the Parquet files. Runs at process exit; can be called earlier.</summary>
    public static void Shutdown()
    {
        lock (s_gate)
        {
            if (s_closed) return;
            s_closed = true;
            s_events?.Complete();
            if (s_sink == null) return;
            foreach (var b in s_buffers)
            {
                lock (b)
                {
                    int n = b.Committed;
                    if (n == 0) continue;
                    var copy = new byte[n];
                    Buffer.BlockCopy(b.Data, 0, copy, 0, n);
                    s_sink.Enqueue(copy, n, pooled: false);
                }
            }
            s_sink.Complete();
        }
    }

    public static TpBuffer Begin(int pointId)
    {
        var b = t_buffer ?? CreateBuffer();
        b.Pos = b.Committed; // drop anything left by an interrupted record
        int p = Reserve(b, 16);
        ref byte d = ref b.Data[p];
        Unsafe.WriteUnaligned(ref d, pointId);
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, 4), Interlocked.Increment(ref s_seq));
        Unsafe.WriteUnaligned(ref Unsafe.Add(ref d, 12), Environment.CurrentManagedThreadId);
        return b;
    }

    public static void End(TpBuffer b)
    {
        if (!s_closed) s_events?.Offer(b.Data.AsSpan(b.Committed, b.Pos - b.Committed));
        b.Committed = b.Pos;
        if (b.Pos >= FlushThreshold) Flush(b);
    }

    public static TpBuffer WriteNull(TpBuffer b)
    {
        int p = Reserve(b, 1);
        b.Data[p] = 0;
        return b;
    }

    public static TpBuffer WriteBool(TpBuffer b, bool v)
    {
        int p = Reserve(b, 2);
        var d = b.Data;
        d[p] = 1;
        d[p + 1] = v ? (byte)1 : (byte)0;
        return b;
    }

    public static TpBuffer WriteI4(TpBuffer b, int v) { int p = Reserve(b, 5); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }
    public static TpBuffer WriteI8(TpBuffer b, long v) { int p = Reserve(b, 9); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }
    public static TpBuffer WriteR8(TpBuffer b, double v) { int p = Reserve(b, 9); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }
    public static TpBuffer WriteDecimal(TpBuffer b, decimal v) { int p = Reserve(b, 17); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }
    public static TpBuffer WriteDateTime(TpBuffer b, DateTime v) { int p = Reserve(b, 9); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }
    public static TpBuffer WriteTimeSpan(TpBuffer b, TimeSpan v) { int p = Reserve(b, 9); var d = b.Data; d[p] = 1; Unsafe.WriteUnaligned(ref d[p + 1], v); return b; }

    public static TpBuffer WriteString(TpBuffer b, string? v)
    {
        if (v is null) return WriteNull(b);
        int max = Encoding.UTF8.GetMaxByteCount(v.Length);
        int p = Reserve(b, 5 + max);
        var d = b.Data;
        d[p] = 1;
        int n = Encoding.UTF8.GetBytes(v, 0, v.Length, d, p + 5);
        Unsafe.WriteUnaligned(ref d[p + 1], n);
        b.Pos = p + 5 + n;
        return b;
    }

    /// <summary>Called by woven code, before Begin, for values without a binary encoding.</summary>
    public static string? Stringify(object? o)
    {
        try { return o?.ToString(); }
        catch (Exception e) { return "<" + e.GetType().Name + ">"; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Reserve(TpBuffer b, int n)
    {
        int p = b.Pos;
        if ((uint)(p + n) > (uint)b.Data.Length) Grow(b, n);
        b.Pos = p + n;
        return p;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Grow(TpBuffer b, int n)
    {
        lock (b)
        {
            var bigger = new byte[Math.Max(b.Data.Length * 2, b.Pos + n)];
            Buffer.BlockCopy(b.Data, 0, bigger, 0, b.Pos);
            b.Data = bigger;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static TpBuffer CreateBuffer()
    {
        var b = new TpBuffer(new byte[ChunkSize]);
        if (s_sink != null) lock (s_gate) s_buffers.Add(b);
        t_buffer = b;
        return b;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Flush(TpBuffer b)
    {
        lock (b)
        {
            int n = b.Committed;
            var sink = s_sink;
            if (!s_closed && sink != null)
            {
                var full = b.Data;
                b.Data = sink.Rent();
                sink.Enqueue(full, n, pooled: true);
            }
            b.Pos = b.Committed = 0;
        }
    }
}
