using System.Net.Http.Headers;

namespace ServiceLib.Helper;

/// <summary>
///     Тело HTTP-запроса для замера upload: отдаёт в поток фиксированный объём несжимаемых байт
///     и считает пропускную способность по факту записи (байты/время → МБ/с, см. <see cref="SpeedUnit" />).
///     Клок инжектируется, поэтому расчёт проверяется юнит-тестом без сети.
/// </summary>
public sealed class UploadSpeedContent : HttpContent
{
    /// <summary>Размер куска, который пишется за одну итерацию.</summary>
    public const int DefaultChunkSize = 64 * 1024;

    private static readonly byte[] _noiseChunk = CreateNoiseChunk();

    private readonly byte[] _chunk;
    private readonly long _totalBytes;
    private readonly Func<TimeSpan>? _clock;
    private readonly Action<decimal>? _onSample;
    private readonly Stopwatch _stopwatch = new();
    private readonly TimeSpan _sampleInterval;
    private TimeSpan _lastSample = TimeSpan.Zero;
    private long _sent;
    private decimal _mbps;

    public UploadSpeedContent(long totalBytes, int chunkSize = DefaultChunkSize,
        Func<TimeSpan>? clock = null, Action<decimal>? onSample = null,
        TimeSpan? sampleInterval = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(totalBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(chunkSize);

        _totalBytes = totalBytes;
        _chunk = chunkSize == _noiseChunk.Length ? _noiseChunk : Resize(_noiseChunk, chunkSize);
        _clock = clock;
        _onSample = onSample;
        _sampleInterval = sampleInterval ?? TimeSpan.FromSeconds(1);
        Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
    }

    /// <summary>Сколько байт фактически отдано в поток.</summary>
    public long BytesSent => Interlocked.Read(ref _sent);

    /// <summary>Объём полезной нагрузки запроса.</summary>
    public long PayloadBytes => _totalBytes;

    /// <summary>Последняя измеренная скорость, МБ/с (хранение).</summary>
    public decimal MBps => _mbps;

    /// <summary>Последняя измеренная скорость, Мбит/с (отображение).</summary>
    public decimal Mbps => SpeedUnit.MBpsToMbps(_mbps);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        _stopwatch.Start();
        try
        {
            while (BytesSent < _totalBytes)
            {
                var size = (int)Math.Min(_chunk.Length, _totalBytes - BytesSent);
                await stream.WriteAsync(_chunk.AsMemory(0, size)).ConfigureAwait(false);
                Interlocked.Add(ref _sent, size);
                Sample(false);
            }

            Sample(true);
        }
        finally
        {
            _stopwatch.Stop();
        }
    }

    protected override bool TryComputeLength(out long length)
    {
        length = _totalBytes;
        return true;
    }

    private void Sample(bool force)
    {
        // Пока данные только копятся в буфере, время может быть нулевым — такие замеры пропускаем,
        // иначе деление на ноль даст ложный «бесконечный» результат.
        var elapsed = _clock?.Invoke() ?? _stopwatch.Elapsed;
        if (elapsed <= TimeSpan.Zero)
        {
            return;
        }

        if (!force && elapsed - _lastSample < _sampleInterval)
        {
            return;
        }

        _lastSample = elapsed;
        _mbps = SpeedUnit.BytesToMBps(BytesSent, elapsed);
        _onSample?.Invoke(_mbps);
    }

    private static byte[] CreateNoiseChunk()
    {
        var chunk = new byte[DefaultChunkSize];
        RandomNumberGenerator.Fill(chunk);
        return chunk;
    }

    private static byte[] Resize(byte[] source, int size)
    {
        var chunk = new byte[size];
        var copied = 0;
        while (copied < size)
        {
            var n = Math.Min(source.Length, size - copied);
            Array.Copy(source, 0, chunk, copied, n);
            copied += n;
        }

        return chunk;
    }
}
