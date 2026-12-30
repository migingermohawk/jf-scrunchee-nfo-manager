using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.ScrunchNfoManager.Tests;

/// <summary>
/// Stands in for TMDB: answers each request with whatever the test says,
/// and records the requests made.
/// </summary>
internal sealed class FakeTmdb : HttpMessageHandler
{
    private readonly Func<Uri, CancellationToken, Task<HttpResponseMessage>> _respond;

    public FakeTmdb(Func<Uri, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;

    public FakeTmdb(Func<Uri, HttpResponseMessage> respond)
        : this((uri, _) => Task.FromResult(respond(uri)))
    {
    }

    public List<Uri> Requests { get; } = new();

    public static HttpResponseMessage Json(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static HttpResponseMessage Bytes(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    public static HttpResponseMessage Stream(Stream stream) =>
        new(HttpStatusCode.OK) { Content = new StreamContent(stream) };

    /// <summary>Never answers: with a short <see cref="HttpClient.Timeout"/>, a real HttpClient timeout.</summary>
    public static async Task<HttpResponseMessage> Hang(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.Infinite, cancellationToken);
        throw new InvalidOperationException("unreachable");
    }

    public HttpClient Client(TimeSpan? timeout = null, bool disposeHandler = true) =>
        new(this, disposeHandler) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        lock (Requests)
        {
            Requests.Add(request.RequestUri!);
        }

        return _respond(request.RequestUri!, cancellationToken);
    }
}

/// <summary>A response body that breaks off part-way, like a dropped connection.</summary>
internal sealed class BreakingStream : Stream
{
    private readonly int _bytesBeforeBreak;
    private int _sent;

    public BreakingStream(int bytesBeforeBreak) => _bytesBeforeBreak = bytesBeforeBreak;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _sent; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        if (_sent >= _bytesBeforeBreak)
        {
            throw new IOException("The connection was reset.");
        }

        var n = Math.Min(count, _bytesBeforeBreak - _sent);
        Array.Fill(buffer, (byte)0xFF, offset, n);
        _sent += n;
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}

/// <summary>An endless-looking body of the given length that gives no Content-Length.</summary>
internal sealed class LongStream : Stream
{
    private readonly long _length;
    private long _sent;

    public LongStream(long length) => _length = length;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => _sent; set => throw new NotSupportedException(); }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var n = (int)Math.Min(count, _length - _sent);
        Array.Clear(buffer, offset, n);
        _sent += n;
        return n;
    }

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
