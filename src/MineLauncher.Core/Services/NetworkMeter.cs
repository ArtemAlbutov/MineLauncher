using System.Diagnostics;
using System.Net;
using System.Net.Http;

namespace MineLauncher.Core.Services;

/// <summary>
/// Счётчик скачанных байт для статус-бара. Все загрузки CmlLib идут через один HttpClient, поэтому
/// достаточно обернуть его handler: скорость считается по реальному трафику, а не по числу файлов.
/// </summary>
public static class NetworkMeter
{
    private static long _total;
    private static long _sampleBytes;
    private static long _sampleTicks = Stopwatch.GetTimestamp();
    private static double _lastSpeed;

    public static void Add(long bytes)
    {
        if (bytes > 0)
            Interlocked.Add(ref _total, bytes);
    }

    public static long Total => Interlocked.Read(ref _total);

    /// <summary>МБ/с за время с прошлого вызова; чаще раза в 0,5 с значение не пересчитывается.</summary>
    public static double SampleMbPerSecond()
    {
        var now = Stopwatch.GetTimestamp();
        var previousTicks = Interlocked.Read(ref _sampleTicks);
        var elapsed = (now - previousTicks) / (double)Stopwatch.Frequency;
        if (elapsed < 0.5)
            return _lastSpeed;

        var bytes = Interlocked.Read(ref _total);
        var delta = bytes - Interlocked.Read(ref _sampleBytes);
        Interlocked.Exchange(ref _sampleBytes, bytes);
        Interlocked.Exchange(ref _sampleTicks, now);

        _lastSpeed = delta > 0 ? delta / elapsed / (1024 * 1024) : 0;
        return _lastSpeed;
    }
}

/// <summary>Оборачивает ответ, чтобы прочитать его через <see cref="CountingContent"/>.</summary>
internal sealed class CountingHandler(HttpMessageHandler innerHandler) : DelegatingHandler(innerHandler)
{
    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (response.Content is not null)
            response.Content = new CountingContent(response.Content);
        return response;
    }
}

/// <summary>Считает байты при любом способе чтения тела: поток, CopyTo или сериализация.</summary>
internal sealed class CountingContent : HttpContent
{
    private const int BufferSize = 81920;

    private readonly HttpContent _inner;

    public CountingContent(HttpContent inner)
    {
        _inner = inner;
        foreach (var header in inner.Headers)
            Headers.TryAddWithoutValidation(header.Key, header.Value);
    }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await using var source = await _inner.ReadAsStreamAsync().ConfigureAwait(false);
        var buffer = new byte[BufferSize];
        int read;
        while ((read = await source.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            NetworkMeter.Add(read);
            await stream.WriteAsync(buffer.AsMemory(0, read)).ConfigureAwait(false);
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _inner.Headers.ContentLength ?? -1;
        return length >= 0;
    }

    protected override async Task<Stream> CreateContentReadStreamAsync()
    {
        var source = await _inner.ReadAsStreamAsync().ConfigureAwait(false);
        return new CountingStream(source);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _inner.Dispose();
        base.Dispose(disposing);
    }
}

/// <summary>Поток ответа, который сообщает счётчику каждый прочитанный байт.</summary>
internal sealed class CountingStream(Stream inner) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => inner.CanSeek;

    public override bool CanWrite => false;

    public override long Length => inner.Length;

    public override long Position
    {
        get => inner.Position;
        set => inner.Position = value;
    }

    public override int Read(byte[] buffer, int offset, int count)
    {
        var read = inner.Read(buffer, offset, count);
        NetworkMeter.Add(read);
        return read;
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var read = await inner.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
        NetworkMeter.Add(read);
        return read;
    }

    public override void Flush() => inner.Flush();

    public override long Seek(long offset, SeekOrigin origin) => inner.Seek(offset, origin);

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            inner.Dispose();
        base.Dispose(disposing);
    }
}
