using System.Net;

namespace ServiceLib.Tests.Helper;

/// <summary>
///     Замер upload без сети: тело запроса пишется в MemoryStream, «время» подаётся тестовыми часами.
/// </summary>
public class UploadSpeedContentTests
{
    [Test]
    public async Task Serialize_WithDeterministicClock_ShouldComputeMBpsAndMbps()
    {
        var samples = new List<decimal>();
        // 12.5 МБ за 1 с → 12.5 МБ/с = 100.0 Мбит/с (контракт R-06).
        var content = new UploadSpeedContent(12_500_000, chunkSize: 1_000_000,
            clock: () => TimeSpan.FromSeconds(1), onSample: samples.Add);

        await using var stream = new MemoryStream();
        await content.CopyToAsync(stream);

        await content.BytesSent.Should().BeEqualTo(12_500_000L);
        await content.PayloadBytes.Should().BeEqualTo(12_500_000L);
        await content.MBps.Should().BeEqualTo(12.5m);
        await content.Mbps.Should().BeEqualTo(100m);
        await (samples.Count >= 1).Should().BeTrue();
        await samples[^1].Should().BeEqualTo(12.5m);
    }

    [Test]
    public async Task Serialize_ShouldReportContentLength()
    {
        var content = new UploadSpeedContent(1_000_000);

        await (content.Headers.ContentLength == 1_000_000L).Should().BeTrue();

        var payload = await content.ReadAsByteArrayAsync();
        await payload.Length.Should().BeEqualTo(1_000_000);
    }

    [Test]
    public async Task Serialize_ZeroClock_ShouldNotDivideByZero()
    {
        var content = new UploadSpeedContent(100_000, chunkSize: 50_000, clock: () => TimeSpan.Zero);

        await using var stream = new MemoryStream();
        await content.CopyToAsync(stream);

        await content.BytesSent.Should().BeEqualTo(100_000L);
        await content.MBps.Should().BeEqualTo(0m);
    }

    [Test]
    public async Task Serialize_TwoSeconds_ShouldHalveTheMeasuredSpeed()
    {
        var content = new UploadSpeedContent(25_000_000, chunkSize: 5_000_000,
            clock: () => TimeSpan.FromSeconds(2));

        await using var stream = new MemoryStream();
        await content.CopyToAsync(stream);

        await content.MBps.Should().BeEqualTo(12.5m);
        await content.Mbps.Should().BeEqualTo(100m);
    }

    [Test]
    public async Task UploadDataAsync4Speed_HandlerThatNeverAnswers_ShouldBeCancelledByTimeout()
    {
        // «Мёртвый» узел: запрос не завершается, пока не сработает таймаут вызывающего кода.
        await InitCertPemManager();
        using var helper = new DownloaderHelper { Handler = new HangingHandler() };
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        var cancelled = false;
        try
        {
            await helper.UploadDataAsync4Speed("https://speed.example.test/__up", 1_000_000, _ => { }, cts.Token);
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }

        await cancelled.Should().BeTrue();
    }

    [Test]
    public async Task UploadDataAsync4Speed_ServerError_ShouldSurfaceAsHttpRequestException()
    {
        await InitCertPemManager();
        using var helper = new DownloaderHelper { Handler = new StatusHandler(HttpStatusCode.MethodNotAllowed) };

        var failed = false;
        try
        {
            await helper.UploadDataAsync4Speed("https://speed.example.test/__up", 1024, _ => { });
        }
        catch (HttpRequestException)
        {
            failed = true;
        }

        await failed.Should().BeTrue();
    }

    /// <summary>
    ///     DownloaderHelper инициализирует Handler из HttpClientHelper.Instance.DirectHandler, а тот
    ///     строит цепочку сертификатов через CertPemManager. Без Init Lazy падает и кэширует NRE
    ///     на весь прогон — инициализируем так же, как это делают существующие тесты.
    /// </summary>
    private static async Task InitCertPemManager()
    {
        await CertPemManager.Instance.Init(new Config { GuiItem = new GUIItem() });
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class StatusHandler(HttpStatusCode statusCode) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(new HttpResponseMessage(statusCode));
        }
    }
}
