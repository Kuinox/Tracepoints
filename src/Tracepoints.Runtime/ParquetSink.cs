using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Plank.Schema;
using Plank.Writing;

namespace Tracepoints.Runtime;

/// <summary>
/// Background side of the probes. Writes one Parquet dataset per trace with Plank:
///   $TP_OUT/run-&lt;utc time&gt;-&lt;pid&gt;/&lt;trace&gt;/part-00000.parquet
/// Columns: seq (global order), thread (managed thread id), then the captures.
///
/// Pipeline: probes -> thread buffers -> [decode thread] -> column batches -> [encoder thread(s)] -> Plank -> files.
/// Each column is double-buffered: the decode thread fills one batch while an encoder writes the previous one.
/// If encoding falls behind, the decode thread waits, the chunk queue fills, and the probes slow the program
/// down instead of growing memory.
///
/// Settings (environment):
///   TP_OUT            output root (default ./tp-out)
///   TP_ROWGROUP_ROWS  rows per row group (default 262144)
///   TP_PART_ROWS      rows per file before the next part starts (default 16777216); a crash loses only the open part
///   TP_COMPRESSION    none | snappy | zstd (default zstd)
///   TP_WORKERS        encoder threads; traces are spread over them (default 1)
/// The traced program is never failed by this class: an error disables the affected trace and is printed once.
/// </summary>
internal sealed class ParquetSink
{
    private readonly BlockingCollection<(byte[] Data, int Length, bool Pooled)> _queue = new(boundedCapacity: 64);
    private readonly ConcurrentBag<byte[]> _pool = new();
    private readonly Thread _thread;
    private readonly Table?[] _byPoint;
    private readonly List<Table> _tables = new();
    private readonly Encoder[] _encoders;
    private bool _broken;

    public string RunDirectory { get; }

    public ParquetSink(string schemaJson)
    {
        using var doc = JsonDocument.Parse(schemaJson);
        var root = doc.RootElement;
        string outRoot = Env("TP_OUT", Path.Combine(Environment.CurrentDirectory, "tp-out"));
        RunDirectory = Path.Combine(outRoot, $"run-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Environment.ProcessId}");
        Directory.CreateDirectory(RunDirectory);
        File.WriteAllText(Path.Combine(RunDirectory, "tracepoints.schema.json"), schemaJson);

        var settings = new Settings
        {
            RowGroupRows = int.Parse(Env("TP_ROWGROUP_ROWS", "262144")),
            PartRows = long.Parse(Env("TP_PART_ROWS", "16777216")),
            Compression = Env("TP_COMPRESSION", "zstd").ToLowerInvariant() switch
            {
                "none" => CompressionKind.None,
                "snappy" => CompressionKind.Snappy,
                "zstd" => CompressionKind.Zstd,
                var c => throw new InvalidOperationException($"TP_COMPRESSION={c}: expected none, snappy or zstd"),
            },
        };
        if (settings.RowGroupRows < 1 || settings.PartRows < 1)
            throw new InvalidOperationException("TP_ROWGROUP_ROWS and TP_PART_ROWS must be positive");
        int workers = int.Parse(Env("TP_WORKERS", "1"));
        if (workers is < 1 or > 64) throw new InvalidOperationException("TP_WORKERS must be between 1 and 64");
        _encoders = Enumerable.Range(0, workers).Select(i => new Encoder(i)).ToArray();

        var byName = new Dictionary<string, Table>();
        foreach (var t in root.GetProperty("traces").EnumerateArray())
        {
            var table = new Table(t, RunDirectory, settings, _encoders[_tables.Count % _encoders.Length]);
            byName[table.Name] = table;
            _tables.Add(table);
        }
        int maxId = -1;
        foreach (var p in root.GetProperty("points").EnumerateArray()) maxId = Math.Max(maxId, p.GetProperty("id").GetInt32());
        _byPoint = new Table?[maxId + 1];
        foreach (var p in root.GetProperty("points").EnumerateArray())
        {
            var table = byName[p.GetProperty("trace").GetString()!];
            _byPoint[p.GetProperty("id").GetInt32()] = table;
            table.Sites.Add(p.GetProperty("site").GetString()!);
        }

        Console.Error.WriteLine($"[tracepoints] writing {RunDirectory}");
        _thread = new Thread(Run) { IsBackground = true, Name = "tracepoints-decode" };
        _thread.Start();
    }

    private static string Env(string name, string fallback) => Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    public byte[] Rent() => _pool.TryTake(out var a) ? a : new byte[Probe.ChunkSize];

    public void Enqueue(byte[] data, int length, bool pooled)
    {
        if (length == 0) { if (pooled && data.Length == Probe.ChunkSize) _pool.Add(data); return; }
        try { _queue.Add((data, length, pooled)); } catch (InvalidOperationException) { }
    }

    /// <summary>Stops accepting chunks, writes everything queued and closes every file.</summary>
    public void Complete()
    {
        _queue.CompleteAdding();
        _thread.Join(TimeSpan.FromMinutes(5));
    }

    private void Run()
    {
        foreach (var (data, length, pooled) in _queue.GetConsumingEnumerable())
        {
            if (!_broken)
            {
                try { Decode(data, length); }
                catch (Exception e)
                {
                    // A decoding error means the stream is out of sync: nothing after it can be trusted.
                    _broken = true;
                    Console.Error.WriteLine($"[tracepoints] corrupt record stream, tracing stopped: {e.Message}");
                }
            }
            if (pooled && data.Length == Probe.ChunkSize) _pool.Add(data);
        }
        foreach (var t in _tables) t.Close();
        foreach (var e in _encoders) e.Complete();
    }

    private void Decode(byte[] d, int length)
    {
        int pos = 0;
        while (pos < length)
        {
            int id = Unsafe.ReadUnaligned<int>(ref d[pos]);
            long seq = Unsafe.ReadUnaligned<long>(ref d[pos + 4]);
            int thread = Unsafe.ReadUnaligned<int>(ref d[pos + 12]);
            pos += 16;
            var table = (uint)id < (uint)_byPoint.Length ? _byPoint[id] : null;
            if (table == null) throw new InvalidDataException($"unknown point {id}");
            table.Append(seq, thread, d, ref pos);
        }
    }

    internal sealed class Settings
    {
        public int RowGroupRows;
        public long PartRows;
        public CompressionKind Compression;
    }

    /// <summary>A thread running the Parquet work of the traces assigned to it, in order.</summary>
    private sealed class Encoder
    {
        private readonly BlockingCollection<Action> _work = new();
        private readonly Thread _thread;

        public Encoder(int index)
        {
            _thread = new Thread(() => { foreach (var a in _work.GetConsumingEnumerable()) a(); })
            {
                IsBackground = true,
                Name = $"tracepoints-encode-{index}",
            };
            _thread.Start();
        }

        public void Post(Action a) => _work.Add(a);

        public void Complete()
        {
            _work.CompleteAdding();
            _thread.Join(TimeSpan.FromMinutes(5));
        }
    }

    /// <summary>One trace: its columns, the open Parquet file, and the rows not yet written.</summary>
    private sealed class Table
    {
        public string Name { get; }
        public List<string> Sites { get; } = new();
        private readonly string _dir, _traceJson;
        private readonly Settings _settings;
        private readonly Encoder _encoder;
        private readonly Column[] _columns;   // seq, thread, captures...
        private readonly ParquetSchema _schema;
        private readonly SemaphoreSlim _backFree = new(1, 1);
        private int _rows;
        private bool _allocated;
        // encoder thread only:
        private ParquetWriter? _writer;
        private int _part;
        private long _rowsInPart;
        private volatile bool _failed;

        public Table(JsonElement t, string runDir, Settings settings, Encoder encoder)
        {
            Name = t.GetProperty("name").GetString()!;
            _traceJson = t.GetRawText();
            _dir = Path.Combine(runDir, Name);
            _settings = settings;
            _encoder = encoder;
            var cols = new List<Column> { new RequiredColumn<long>("seq", ParquetPhysicalType.Int64), new RequiredColumn<int>("thread", ParquetPhysicalType.Int32) };
            foreach (var c in t.GetProperty("columns").EnumerateArray()) cols.Add(Column.For(c));
            _columns = cols.ToArray();
            _schema = new ParquetSchema(_columns.Select(c => c.Definition).ToImmutableArray());
        }

        // ---- decode thread

        public void Append(long seq, int thread, byte[] d, ref int pos)
        {
            int row = _rows;
            if (!_allocated)
            {
                // Buffers are sized once, for a full row group, the first time the trace fires.
                foreach (var c in _columns) c.Allocate(_settings.RowGroupRows);
                _allocated = true;
            }
            ((RequiredColumn<long>)_columns[0]).Set(row, seq);
            ((RequiredColumn<int>)_columns[1]).Set(row, thread);
            for (int i = 2; i < _columns.Length; i++) _columns[i].Decode(d, ref pos, row);
            _rows = row + 1;
            if (_rows >= _settings.RowGroupRows) Submit();
        }

        /// <summary>Hands the filled batch to the encoder; waits while the encoder still holds the previous one.</summary>
        private void Submit()
        {
            int rows = _rows;
            if (rows == 0) return;
            _rows = 0;
            if (_failed) return;
            _backFree.Wait();
            foreach (var c in _columns) c.Flip();
            _encoder.Post(() => WriteRowGroup(rows));
        }

        public void Close()
        {
            Submit();
            _encoder.Post(CloseFiles);
        }

        // ---- encoder thread

        private void WriteRowGroup(int rows)
        {
            try
            {
                if (_failed) return;
                _writer ??= Open();
                var rowGroup = _writer.StartRowGroup();
                foreach (var c in _columns) c.Write(rowGroup, rows);
                _rowsInPart += rows;
                if (_rowsInPart >= _settings.PartRows) CloseFile();
            }
            catch (Exception e) { Fail(e); }
            finally
            {
                foreach (var c in _columns) c.ResetBack();
                _backFree.Release();
            }
        }

        private ParquetWriter Open()
        {
            Directory.CreateDirectory(_dir);
            var path = Path.Combine(_dir, $"part-{_part:D5}.parquet");
            var options = new ParquetWriterOptions
            {
                Compression = _settings.Compression,
                Execution = new Plank.ParquetExecutionOptions { WorkerCount = 1 },
                InitialColumnBufferBytes = 1 << 20,
                CreatedBy = "tracepoints",
                KeyValueMetadata =
                [
                    new ParquetKeyValueMetadata("tracepoints.trace", _traceJson),
                    new ParquetKeyValueMetadata("tracepoints.sites", JsonSerializer.Serialize(Sites)),
                ],
            };
            var writer = _schema.CreateWriter(File.Create(path), options);
            for (int i = 0; i < _columns.Length; i++) _columns[i].Bind(writer, _schema.LeafColumns[i]);
            return writer;
        }

        private void CloseFile()
        {
            var w = _writer;
            _writer = null;
            _rowsInPart = 0;
            _part++;
            if (w == null) return;
            try { w.CloseFile(); } finally { w.Dispose(); }
        }

        /// <summary>Writes the footer. A trace that never fired still gets an empty file with its schema.</summary>
        private void CloseFiles()
        {
            if (_failed) return;
            try
            {
                if (_writer == null && _part == 0) _writer = Open();
                CloseFile();
            }
            catch (Exception e) { Fail(e); }
        }

        private void Fail(Exception e)
        {
            _failed = true;
            Console.Error.WriteLine($"[tracepoints] trace '{Name}' disabled after a write error: {e.Message}");
            try { _writer?.Dispose(); } catch { }
            _writer = null;
        }
    }

    // ---- columns ------------------------------------------------------------------------------
    // Decoding must not allocate per value: garbage on the sink threads triggers GCs, and a GC pauses the traced
    // program too. Values go into arrays sized once; strings stay UTF-8 bytes in a per-column arena and are handed
    // to Plank as ReadOnlyMemory<byte>. Every column has a front buffer (filled by the decode thread) and a back
    // buffer (written by the encoder); Flip swaps them.

    private abstract class Column
    {
        public abstract ColumnDefinition Definition { get; }
        public abstract void Allocate(int rows);
        public abstract void Bind(ParquetWriter writer, LeafColumn leaf);
        public virtual void Decode(byte[] d, ref int pos, int row) => throw new InvalidOperationException();
        public abstract void Flip();
        /// <summary>Serializes the back buffer into the row group.</summary>
        public abstract void Write(RowGroupWriter rowGroup, int rows);
        /// <summary>The back buffer has been written and may be refilled.</summary>
        public virtual void ResetBack() { }

        /// <summary>Picks the Parquet column for a capture from its storage in the record stream.</summary>
        public static Column For(JsonElement c)
        {
            string name = c.GetProperty("name").GetString()!;
            string store = c.GetProperty("store").GetString()!;
            string kind = c.GetProperty("kind").GetString()!;
            if (c.TryGetProperty("enum", out var e) && e.ValueKind == JsonValueKind.Object)
            {
                var names = new Dictionary<long, string>();
                foreach (var p in e.EnumerateObject()) names[long.Parse(p.Name)] = p.Value.GetString()!;
                bool flags = c.TryGetProperty("flags", out var f) && f.GetBoolean();
                return new NameColumn(name, store == "I8", names, flags);
            }
            return (store, kind) switch
            {
                ("Bool", _) => new ValueColumn<bool>(name, ParquetPhysicalType.Boolean),
                ("I4", "char") => new CharColumn(name),
                ("I4", _) => new ValueColumn<int>(name, ParquetPhysicalType.Int32),
                ("I8", "u64") => new ValueColumn<ulong>(name, ParquetPhysicalType.Int64, new LogicalType.Int(64, false)),
                ("I8", _) => new ValueColumn<long>(name, ParquetPhysicalType.Int64),
                ("R8", _) => new ValueColumn<double>(name, ParquetPhysicalType.Double),
                ("Dec", _) => new DecimalColumn(name),
                ("DateTime", _) => new DateTimeColumn(name),
                ("TimeSpan", _) => new ValueColumn<long>(name, ParquetPhysicalType.Int64), // ticks (100 ns)
                ("Str", _) => new Utf8Column(name),
                _ => throw new InvalidOperationException($"capture '{name}': unknown storage {store}"),
            };
        }
    }

    /// <summary>Column of T values with front/back arrays.</summary>
    private abstract class Buffered<T> : Column
    {
        protected T[] Front = [];
        protected T[] Back = [];
        private SerializedColumn<T>? _serialized;
        public override void Allocate(int rows) { Front = new T[rows]; Back = new T[rows]; }
        public override void Bind(ParquetWriter writer, LeafColumn leaf) => _serialized = writer.CreateSerializedColumn<T>(leaf);
        public override void Flip() => (Front, Back) = (Back, Front);
        public override void Write(RowGroupWriter rowGroup, int rows) { _serialized!.Serialize(Back.AsSpan(0, rows)); rowGroup.Write(_serialized); }
    }

    /// <summary>A required column filled by the table itself (seq, thread).</summary>
    private sealed class RequiredColumn<T>(string name, ParquetPhysicalType physical) : Buffered<T> where T : unmanaged
    {
        public override ColumnDefinition Definition { get; } = ColumnDefinition.RequiredLeaf(name, physical);
        public void Set(int row, T value) => Front[row] = value;
    }

    /// <summary>Optional column of a value read straight from the record bytes: [present][raw T].</summary>
    private class ValueColumn<T>(string name, ParquetPhysicalType physical, LogicalType? logical = null, ColumnOptions? options = null) : Buffered<T?>
        where T : unmanaged
    {
        public override ColumnDefinition Definition { get; } = ColumnDefinition.OptionalLeaf(name, physical, options, logicalType: logical);

        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            Front[row] = Unsafe.ReadUnaligned<T>(ref d[pos]);
            pos += Unsafe.SizeOf<T>();
        }
    }

    /// <summary>Timestamps (ns, UTC-adjusted). Unspecified is taken as UTC, Local is converted.</summary>
    private sealed class DateTimeColumn(string name)
        : ValueColumn<DateTime>(name, ParquetPhysicalType.Int64, new LogicalType.Timestamp(TimeUnit.Nanos, true))
    {
        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            var v = Unsafe.ReadUnaligned<DateTime>(ref d[pos]);
            pos += 8;
            Front[row] = v.Kind switch
            {
                DateTimeKind.Utc => v,
                DateTimeKind.Local => v.ToUniversalTime(),
                _ => DateTime.SpecifyKind(v, DateTimeKind.Utc),
            };
        }
    }

    /// <summary>
    /// decimal(29, 10): System.Decimal values rounded to 10 fractional digits; values whose integer part
    /// needs more than 19 digits are written as null (reported once).
    /// </summary>
    private sealed class DecimalColumn(string name) : ValueColumn<decimal>(name, ParquetPhysicalType.FixedLenByteArray,
        new LogicalType.Decimal(Precision, Scale), new ColumnOptions(typeLength: (uint)Math.Ceiling((Precision / Math.Log10(2) + 1) / 8)))
    {
        private const int Precision = 29, Scale = 10;
        private static readonly decimal Limit = 10_000_000_000_000_000_000m; // 10^19
        private bool _reported;

        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            var v = Unsafe.ReadUnaligned<decimal>(ref d[pos]);
            pos += 16;
            if (Math.Abs(v) >= Limit)
            {
                if (!_reported) Console.Error.WriteLine($"[tracepoints] column '{Definition.Name}': {v} does not fit decimal({Precision},{Scale}), written as null");
                _reported = true;
                Front[row] = null;
                return;
            }
            Front[row] = decimal.Round(v, Scale, MidpointRounding.ToEven);
        }
    }

    /// <summary>Strings as UTF-8 slices of a per-column arena (one per buffer), reused after each row group.</summary>
    private sealed class Utf8Column(string name) : Buffered<ReadOnlyMemory<byte>?>
    {
        private byte[] _arena = new byte[1 << 16], _backArena = new byte[1 << 16];
        private int _used;
        public override ColumnDefinition Definition { get; } = ColumnDefinition.OptionalLeaf(name, ParquetPhysicalType.ByteArray, logicalType: new LogicalType.String());

        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            int n = Unsafe.ReadUnaligned<int>(ref d[pos]);
            pos += 4;
            if (_arena.Length - _used < n)
            {
                // Earlier slices keep the old arena alive until their row group is written.
                _arena = new byte[Math.Max(_arena.Length * 2, n)];
                _used = 0;
            }
            Buffer.BlockCopy(d, pos, _arena, _used, n);
            Front[row] = new ReadOnlyMemory<byte>(_arena, _used, n);
            _used += n;
            pos += n;
        }

        public override void Flip()
        {
            base.Flip();
            (_arena, _backArena) = (_backArena, _arena);
            _used = 0; // the arena now in front was written (ResetBack) before the flip was allowed
        }
    }

    /// <summary>Enums, written by name. Names are cached strings: no allocation per value.</summary>
    private sealed class NameColumn(string name, bool wide, Dictionary<long, string> names, bool flags) : Buffered<string?>
    {
        public override ColumnDefinition Definition { get; } = ColumnDefinition.OptionalLeaf(name, ParquetPhysicalType.ByteArray, logicalType: new LogicalType.String());

        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            long v = wide ? Unsafe.ReadUnaligned<long>(ref d[pos]) : Unsafe.ReadUnaligned<int>(ref d[pos]);
            pos += wide ? 8 : 4;
            if (!names.TryGetValue(v, out var n))
            {
                var parts = flags && v != 0 ? names.Where(kv => kv.Key != 0 && (v & kv.Key) == kv.Key).Select(kv => kv.Value).ToList() : [];
                n = names[v] = parts.Count > 0 ? string.Join('|', parts) : v.ToString(); // cached from now on
            }
            Front[row] = n;
        }
    }

    /// <summary>A char, written as a one-character string (ASCII cached).</summary>
    private sealed class CharColumn(string name) : Buffered<string?>
    {
        private static readonly string[] Ascii = Enumerable.Range(0, 128).Select(i => ((char)i).ToString()).ToArray();
        public override ColumnDefinition Definition { get; } = ColumnDefinition.OptionalLeaf(name, ParquetPhysicalType.ByteArray, logicalType: new LogicalType.String());

        public override void Decode(byte[] d, ref int pos, int row)
        {
            if (d[pos++] == 0) { Front[row] = null; return; }
            int c = Unsafe.ReadUnaligned<int>(ref d[pos]);
            pos += 4;
            Front[row] = c < 128 ? Ascii[c] : ((char)c).ToString();
        }
    }
}
