using System.Buffers;
using System.Buffers.Binary;
using System.Buffers.Text;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PDM.Core.Ipc;

namespace PDM.Core.Relay;

/// <summary>The browser that fetched for PDM is gone (closed, extension reloaded).</summary>
public sealed class BrowserGoneException() : HttpRequestException("the browser is not connected");

/// <summary>What the browser answered. <see cref="Body"/> must be disposed; doing so early stops the transfer.</summary>
public sealed record RelayResponse(int Status, List<KeyValuePair<string, string>> Headers, Stream Body);

/// <summary>
/// One browser that fetches addresses for PDM: a download then takes the browser's way into the internet, with its VPN or
/// proxy. The extension opened this connection itself (through the native host and PDM's pipe) after it handed over a job.
///
/// The browser adds nothing of its own to a request: no cookies, no logins. It sends the headers PDM gives it, which are the
/// ones PDM would send itself. It does check certificates, like for any page.
///
/// Frames are JSON, [length][UTF-8] in both directions. PDM → browser: get, ack, cancel, bye. Browser → PDM: head, data
/// (base64), end, fail. The browser stops reading from the site when <see cref="Window"/> bytes are not acknowledged yet, so
/// a slow disk or a speed limit reaches the server instead of filling memory.
/// </summary>
public sealed class RelaySession : IDisposable
{
    /// <summary>Bytes of one answer that may be on their way (the extension has the same number).</summary>
    public const int Window = 1024 * 1024;
    private const int AckEvery = Window / 8;
    /// <summary>Browsers refuse messages above 1 MB from a native host.</summary>
    private const int MaxToBrowser = 1024 * 1024 - 1024;
    /// <summary>Larger request bodies do not fit into one message (video sites send a few KB).</summary>
    public const int MaxBody = 512 * 1024;

    private readonly Stream _stream;
    private readonly CancellationTokenSource _closed = new();
    private readonly ConcurrentDictionary<int, Call> _calls = new();
    private readonly Channel<byte[]> _out = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
    private int _nextId;
    private long _lastUse = Environment.TickCount64;
    private volatile bool _leaving;

    /// <param name="stream">Connection to the extension.</param>
    /// <param name="client">Random id of the browser profile, the same one that is in the jobs it hands over.</param>
    public RelaySession(Stream stream, string client)
    {
        _stream = stream;
        Client = client;
    }

    public string Client { get; }
    public bool IsOpen => !_leaving && !_closed.IsCancellationRequested;
    public int OpenCalls => _calls.Count;
    public TimeSpan IdleFor => OpenCalls > 0 ? TimeSpan.Zero : TimeSpan.FromMilliseconds(Environment.TickCount64 - Volatile.Read(ref _lastUse));

    /// <summary>Works until the browser or <see cref="Dispose"/> ends the connection.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        using var stop = ct.Register(Close);
        var write = WriteLoopAsync();
        try { await ReadLoopAsync().ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        // What the reader throws for anything that is not one of the expected messages.
        catch (Exception ex) when (ex is InvalidDataException or JsonException or InvalidOperationException or FormatException) { Log.Warn("Browser: unreadable message, connection closed"); }
        Close();
        await write.ConfigureAwait(false);
        foreach (var call in _calls.Values) call.Fail(new BrowserGoneException());
        _calls.Clear();
    }

    private void Close()
    {
        try { _closed.Cancel(); } catch (ObjectDisposedException) { }
        _out.Writer.TryComplete();
    }

    public void Dispose() => Close();

    /// <summary>Tells the extension that it is not needed any more, then closes. (Without this it tries to come back: PDM was
    /// closed or updated.)</summary>
    public void Goodbye()
    {
        _leaving = true;
        _out.Writer.TryWrite("{\"t\":\"bye\"}"u8.ToArray());
        _out.Writer.TryComplete(); // see WriteLoopAsync
    }

    /// <summary>One request, exactly as given: redirects come back as such, compressed answers are already unpacked.</summary>
    public async Task<RelayResponse> SendAsync(string method, string url, IEnumerable<KeyValuePair<string, string>> headers, byte[]? body, CancellationToken ct)
    {
        if (!IsOpen) throw new BrowserGoneException();
        if (body is { Length: > MaxBody }) throw new HttpRequestException("request body too large for the browser");
        var id = Interlocked.Increment(ref _nextId);
        var call = new Call(this, id);
        _calls[id] = call;
        try
        {
            var frame = Request(id, method, url, headers, body);
            if (frame.Length > MaxToBrowser) throw new HttpRequestException("request too large for the browser");
            if (!_out.Writer.TryWrite(frame) || !IsOpen) throw new BrowserGoneException();
            var (status, answer) = await call.Head.Task.WaitAsync(ct).ConfigureAwait(false);
            return new RelayResponse(status, answer, new Body(call));
        }
        catch
        {
            Finish(call);
            throw;
        }
    }

    /// <summary>Forgets a call; tells the browser to stop when its answer is not complete.</summary>
    private void Finish(Call call)
    {
        if (!_calls.TryRemove(call.Id, out _)) return;
        Volatile.Write(ref _lastUse, Environment.TickCount64);
        if (!call.Ended) _out.Writer.TryWrite(Encoding.UTF8.GetBytes($"{{\"t\":\"cancel\",\"id\":{call.Id}}}"));
        call.Drain();
    }

    private static byte[] Request(int id, string method, string url, IEnumerable<KeyValuePair<string, string>> headers, byte[]? body)
    {
        var buffer = new ArrayBufferWriter<byte>(1024);
        using (var w = new Utf8JsonWriter(buffer))
        {
            w.WriteStartObject();
            w.WriteString("t", "get");
            w.WriteNumber("id", id);
            w.WriteString("method", method);
            w.WriteString("url", url);
            w.WriteStartArray("headers");
            foreach (var (name, value) in headers)
            {
                w.WriteStartArray();
                w.WriteStringValue(name);
                w.WriteStringValue(value);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            if (body is { Length: > 0 }) w.WriteBase64String("body", body);
            w.WriteEndObject();
        }
        return buffer.WrittenSpan.ToArray();
    }

    private async Task WriteLoopAsync()
    {
        try
        {
            await foreach (var frame in _out.Reader.ReadAllAsync(_closed.Token).ConfigureAwait(false))
                await PipeFraming.WriteAsync(_stream, frame, _closed.Token).ConfigureAwait(false);
            // The goodbye was the last word. The extension hangs up when it has read it; hanging up first could swallow it.
            await Task.Delay(TimeSpan.FromSeconds(2), _closed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        Close();
    }

    private async Task ReadLoopAsync()
    {
        var header = new byte[4];
        while (true)
        {
            await _stream.ReadExactlyAsync(header, _closed.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt32LittleEndian(header);
            if (length > PipeFraming.MaxFrame) throw new InvalidDataException("frame too large");
            var frame = ArrayPool<byte>.Shared.Rent((int)length);
            try
            {
                await _stream.ReadExactlyAsync(frame.AsMemory(0, (int)length), _closed.Token).ConfigureAwait(false);
                Handle(frame.AsSpan(0, (int)length));
            }
            finally { ArrayPool<byte>.Shared.Return(frame); }
        }
    }

    /// <summary>One frame from the browser. Everything in it is checked: it carries what servers sent.</summary>
    private void Handle(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json, new JsonReaderOptions { MaxDepth = 4 });
        string? type = null, error = null;
        int id = 0, status = 0;
        var headers = new List<KeyValuePair<string, string>>();
        ArraySegment<byte> data = default;
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new InvalidDataException("object expected");
        while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
        {
            if (reader.ValueTextEquals("t"u8)) { reader.Read(); type = reader.GetString(); }
            else if (reader.ValueTextEquals("id"u8)) { reader.Read(); id = reader.GetInt32(); }
            else if (reader.ValueTextEquals("status"u8)) { reader.Read(); status = reader.GetInt32(); }
            else if (reader.ValueTextEquals("error"u8)) { reader.Read(); error = reader.GetString(); }
            else if (reader.ValueTextEquals("d"u8)) { reader.Read(); data = Decode(ref reader); }
            else if (reader.ValueTextEquals("headers"u8))
            {
                reader.Read();
                while (reader.Read() && reader.TokenType == JsonTokenType.StartArray)
                {
                    reader.Read(); var name = reader.GetString() ?? "";
                    reader.Read(); var value = reader.GetString() ?? "";
                    if (!reader.Read() || reader.TokenType != JsonTokenType.EndArray) throw new InvalidDataException("header");
                    if (headers.Count < 200) headers.Add(new(name, value));
                }
            }
            else { reader.Read(); reader.Skip(); }
        }
        if (!_calls.TryGetValue(id, out var call))
        {
            if (data.Array != null) ArrayPool<byte>.Shared.Return(data.Array); // was cancelled meanwhile
            return;
        }
        switch (type)
        {
            case "head" when status is >= 100 and <= 599: call.Head.TrySetResult((status, headers)); break;
            case "data" when data.Array != null: call.Add(data); break;
            case "end": call.End(); break;
            case "fail": call.Fail(new HttpRequestException("browser: " + (error is { Length: < 200 } ? error : "failed"))); break;
        }
    }

    private static ArraySegment<byte> Decode(ref Utf8JsonReader reader)
    {
        if (reader.TokenType != JsonTokenType.String) throw new InvalidDataException("data");
        if (!reader.ValueIsEscaped) return Decode(reader.ValueSpan);
        var plain = ArrayPool<byte>.Shared.Rent(reader.ValueSpan.Length);
        try { return Decode(plain.AsSpan(0, reader.CopyString(plain))); }
        finally { ArrayPool<byte>.Shared.Return(plain); }
    }

    private static ArraySegment<byte> Decode(ReadOnlySpan<byte> base64)
    {
        var target = ArrayPool<byte>.Shared.Rent(Base64.GetMaxDecodedFromUtf8Length(base64.Length));
        if (Base64.DecodeFromUtf8(base64, target, out _, out var written) == OperationStatus.Done) return new(target, 0, written);
        ArrayPool<byte>.Shared.Return(target);
        throw new InvalidDataException("base64");
    }

    /// <summary>One request on its way. The read loop fills it, <see cref="Body"/> empties it.</summary>
    private sealed class Call(RelaySession session, int id)
    {
        private readonly Channel<ArraySegment<byte>> _data = Channel.CreateUnbounded<ArraySegment<byte>>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        private int _unacked;
        private long _waiting;

        public int Id => id;
        public RelaySession Session => session;
        public volatile bool Ended;
        public TaskCompletionSource<(int Status, List<KeyValuePair<string, string>> Headers)> Head { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Add(ArraySegment<byte> data)
        {
            // An extension that ignores the window must not be able to fill PDM's memory.
            if (Interlocked.Add(ref _waiting, data.Count) > 4L * Window) { ArrayPool<byte>.Shared.Return(data.Array!); Fail(new HttpRequestException("browser: too much data")); return; }
            if (!_data.Writer.TryWrite(data)) ArrayPool<byte>.Shared.Return(data.Array!);
        }

        public void End()
        {
            Ended = true;
            Head.TrySetException(new HttpRequestException("browser: no answer"));
            _data.Writer.TryComplete();
        }

        public void Fail(HttpRequestException error)
        {
            Ended = true;
            Head.TrySetException(error);
            _data.Writer.TryComplete(error);
        }

        public async ValueTask<ArraySegment<byte>?> NextAsync(CancellationToken ct)
        {
            try { return await _data.Reader.ReadAsync(ct).ConfigureAwait(false); }
            catch (ChannelClosedException ex) when (ex.InnerException is { } error) { throw new IOException(error.Message, error); }
            catch (ChannelClosedException) { return null; }
        }

        public void Consumed(int bytes)
        {
            Interlocked.Add(ref _waiting, -bytes);
            _unacked += bytes;
            if (_unacked < AckEvery) return;
            session._out.Writer.TryWrite(Encoding.UTF8.GetBytes($"{{\"t\":\"ack\",\"id\":{id},\"n\":{_unacked}}}"));
            _unacked = 0;
        }

        public void Drain()
        {
            _data.Writer.TryComplete();
            while (_data.Reader.TryRead(out var left)) ArrayPool<byte>.Shared.Return(left.Array!);
        }

        public void Close() => session.Finish(this);
    }

    /// <summary>The answer's content, read as the browser delivers it.</summary>
    private sealed class Body(Call call) : Stream
    {
        private ArraySegment<byte> _current;
        private bool _end, _disposed;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (buffer.Length == 0 || _end) return 0;
            while (_current.Count == 0)
            {
                if (_current.Array != null) { ArrayPool<byte>.Shared.Return(_current.Array); _current = default; }
                if (await call.NextAsync(ct).ConfigureAwait(false) is not { } next) { _end = true; return 0; }
                _current = next;
            }
            var n = Math.Min(buffer.Length, _current.Count);
            _current.AsSpan(0, n).CopyTo(buffer.Span);
            _current = _current[n..];
            call.Consumed(n);
            return n;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed && disposing)
            {
                _disposed = true;
                if (_current.Array != null) { ArrayPool<byte>.Shared.Return(_current.Array); _current = default; }
                call.Close();
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
