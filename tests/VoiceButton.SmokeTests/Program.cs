using System.Diagnostics;
using System.Net;
using NAudio.Wave;
using VoiceButton.Models;
using VoiceButton.Services;

const int pcmCycles = 200;
const int secondsPerCycle = 10;
var pcmDirectory = Path.Combine(Path.GetTempPath(), "VoiceButton", "pcm");
var pcmFilesBefore = ExistingFiles(pcmDirectory);

GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
using var process = Process.GetCurrentProcess();
process.Refresh();
var privateBytesBefore = process.PrivateMemorySize64;

var format = new WaveFormat(16000, 16, 1);
var oneSecond = new byte[format.AverageBytesPerSecond];
var readBuffer = new byte[format.AverageBytesPerSecond];
for (var cycle = 0; cycle < pcmCycles; cycle++)
{
    using var provider = new ProgressiveWaveProvider(format);
    for (var second = 0; second < secondsPerCycle; second++)
    {
        provider.Append(oneSecond, 0, oneSecond.Length);
        var read = provider.Read(readBuffer, 0, readBuffer.Length);
        Require(read == readBuffer.Length, "PCM provider returned an incomplete buffered second.");
    }

    provider.Seek(0.5);
    Require(provider.GetState().Position > TimeSpan.Zero, "PCM seek did not update the position.");
    provider.Complete();
}

GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
process.Refresh();
var privateBytesAfter = process.PrivateMemorySize64;
var memoryGrowth = Math.Max(0, privateBytesAfter - privateBytesBefore);
Require(memoryGrowth < 128L * 1024 * 1024, $"PCM soak grew private memory by {memoryGrowth:N0} bytes.");
Require(ExistingFiles(pcmDirectory).SetEquals(pcmFilesBefore), "PCM temporary files were not removed.");
TestHighPassResponse(format);
TestNoxAddressing();
TestSpeechListSanitization();
TestMicrophoneRetryDetection();
await TestSpeechQuotaAsync();

var testRoot = Path.Combine(Path.GetTempPath(), "VoiceButton", "smoke", Guid.NewGuid().ToString("N"));
try
{
    TestCapturedStream(testRoot);
    TestSpeechCache(testRoot);
}
finally
{
    if (Directory.Exists(testRoot))
    {
        Directory.Delete(testRoot, recursive: true);
    }
}

Console.WriteLine(
    $"PASS: {pcmCycles} PCM sessions, memory growth {memoryGrowth / 1024d / 1024d:F1} MiB, 100 Hz high-pass response, Nox routing, microphone retry detection, list speech, temp cleanup and bounded MP3 cache verified.");

static async Task TestSpeechQuotaAsync()
{
    // This standalone test process uses a dummy token and an in-memory handler only.
    Environment.SetEnvironmentVariable("OPENAI_API_KEY", "synthetic-smoke-test", EnvironmentVariableTarget.Process);
    const string byCode = """{"error":{"code":"insufficient_quota","message":"synthetic-private-detail"}}""";
    const string byType = """{"error":{"type":"insufficient_quota","code":null}}""";
    const string temporary = """{"error":{"code":"rate_limit_exceeded","message":"not insufficient_quota"}}""";
    var handler = new SpeechResponseHandler();
    using var http = new HttpClient(handler);
    var client = new OpenAiSpeechClient(http);
    var retries = 0;

    Task SpeakAsync() => SpeechChunkRetry.RunAsync(1, 2, async _ =>
    {
        await using var audio = await client.CreateSpeechStreamAsync(
            "Synthetic text", new VoiceButtonSettings(), CancellationToken.None);
    }, (_, _) => retries++, CancellationToken.None);

    foreach (var body in new[] { byCode, byType })
    {
        var before = handler.Requests;
        handler.Errors.Enqueue((HttpStatusCode.TooManyRequests, body));
        try
        {
            await SpeakAsync();
            throw new InvalidOperationException("Quota error was swallowed or retried.");
        }
        catch (SpeechQuotaExceededException ex)
        {
            Require(handler.Requests == before + 1 && retries == 0, "Quota denial was retried.");
            Require(!ex.ToString().Contains("synthetic-private-detail"), "Provider detail leaked into quota error.");
        }

        await SpeakAsync();
        Require(handler.Requests == before + 2, "A manual request after quota recovery was blocked.");
    }

    foreach (var response in new[]
    {
        (HttpStatusCode.TooManyRequests, temporary),
        (HttpStatusCode.TooManyRequests, "not JSON"),
        (HttpStatusCode.ServiceUnavailable, byCode)
    })
    {
        var before = handler.Requests;
        handler.Errors.Enqueue(response);
        await SpeakAsync();
        Require(handler.Requests == before + 2, "Transient speech failure did not recover on retry.");
    }

    var attemptsBeforeFailure = handler.Requests;
    for (var i = 0; i < 3; i++)
    {
        handler.Errors.Enqueue((HttpStatusCode.ServiceUnavailable, "unavailable"));
    }

    try
    {
        await SpeakAsync();
        throw new InvalidOperationException("Repeated transient errors did not stop.");
    }
    catch (InvalidOperationException ex) when (ex.InnerException is InvalidOperationException)
    {
        Require(handler.Requests == attemptsBeforeFailure + 3 && handler.Errors.Count == 0,
            "Speech retries exceeded or missed the three-attempt limit.");
    }

    var failuresBeforeCancel = retries;
    var calls = 0;
    try
    {
        await SpeechChunkRetry.RunAsync(1, 1, _ =>
        {
            calls++;
            throw new OperationCanceledException();
        }, (_, _) => retries++, CancellationToken.None);
        throw new InvalidOperationException("Speech cancellation was swallowed.");
    }
    catch (OperationCanceledException)
    {
        Require(calls == 1 && retries == failuresBeforeCancel, "Speech cancellation triggered a retry.");
    }

    Console.WriteLine("PASS: TTS quota by code/type, one attempt, manual recovery, transient retries and cancellation.");
}

static void TestMicrophoneRetryDetection()
{
    Require(
        !CodexMicrophoneService.IsVoiceInputActiveButtonText("Dictate   button"),
        "Idle Dictate button was mistaken for active voice input.");
    Require(
        CodexMicrophoneService.IsVoiceInputActiveButtonText("Stop dictation   button"),
        "Active Stop dictation button was not recognized.");
    Require(
        !CodexMicrophoneService.IsVoiceInputActiveButtonText("The answer discusses recording settings"),
        "Conversation text must not be mistaken for active voice input.");
}

static void TestNoxAddressing()
{
    Require(
        NoksIntegrationService.TryExtractAddressedMessage("Nox, включи вечерний режим", out var currentName)
        && currentName == "включи вечерний режим",
        "Current Nox address was not recognized.");
    Require(
        NoksIntegrationService.TryExtractAddressedMessage("Noks, проверь календарь", out var englishName)
        && englishName == "проверь календарь",
        "Legacy Noks address was not removed from a routed dictation.");
    Require(
        NoksIntegrationService.TryExtractAddressedMessage("Привет Нокс: напомни позвонить", out var russianName)
        && russianName == "напомни позвонить",
        "Russian Nox address was not recognized.");
    Require(
        NoksIntegrationService.TryExtractAddressedMessage("Hi Knox send the summary", out var asrVariant)
        && asrVariant == "send the summary",
        "Common ASR variant of Nox was not recognized.");
    Require(
        !NoksIntegrationService.TryExtractAddressedMessage("Сегодня обсуждали Noks в Codex", out _),
        "Nox mentioned inside ordinary dictation must not trigger routing.");
}

static void TestSpeechListSanitization()
{
    const string source = """
        Что можно сделать:
        - Первый обычный пункт.
        - Второй обычный пункт.

        ```csharp
        var secretImplementation = BuildInternalValue();
        ```
        """;
    var options = new TtsTextSanitizerOptions(
        HideFilePaths: true,
        HideCodeBlocks: true,
        HideInlineCode: true,
        ShortenLinks: true,
        HideSecrets: true,
        ShortenHashes: true,
        CollapseStackTraces: true,
        RemoveMarkdownNoise: true,
        CollapseTables: true,
        CollapseStructuredData: true,
        ShortenShellCommands: true,
        HideLongNumbers: true);
    var sanitized = TtsTextSanitizer.Sanitize(source, options);

    Require(sanitized.Contains("Первый обычный пункт.", StringComparison.Ordinal), "The first list item was removed from speech.");
    Require(sanitized.Contains("Второй обычный пункт.", StringComparison.Ordinal), "The second list item was removed from speech.");
    Require(!sanitized.Contains("secretImplementation", StringComparison.Ordinal), "A fenced code block leaked into speech.");
}

static void TestCapturedStream(string root)
{
    var payload = new byte[1024 * 1024];
    Random.Shared.NextBytes(payload);
    var temporaryPath = Path.Combine(root, "capture", "audio.mp3.part");
    var finalPath = Path.Combine(root, "capture", "audio.mp3");
    using var input = new MemoryStream(payload, writable: false);
    using (var capture = new CapturingReadStream(input, temporaryPath))
    {
        var buffer = new byte[8192];
        while (capture.Read(buffer, 0, buffer.Length) > 0)
        {
        }

        Require(capture.IsComplete, "Captured stream did not observe end-of-stream.");
        capture.CommitTo(finalPath);
    }

    Require(File.Exists(finalPath), "Captured MP3 was not committed.");
    Require(new FileInfo(finalPath).Length == payload.Length, "Captured MP3 length changed.");
    Require(!File.Exists(temporaryPath), "Captured MP3 temporary file remained after commit.");
}

static void TestSpeechCache(string root)
{
    var cacheRoot = Path.Combine(root, "cache");
    var cache = new SpeechAudioCache(
        cacheRoot,
        maxEntries: 5,
        maxBytes: 8L * 1024 * 1024,
        maxAge: TimeSpan.FromDays(3));
    var payload = new byte[2 * 1024 * 1024];
    string? newestKey = null;
    for (var index = 0; index < 8; index++)
    {
        newestKey = cache.CreateKey($"text-{index}", "test-configuration");
        cache.BeginEntry(newestKey);
        var target = cache.GetChunkTarget(newestKey, 0);
        File.WriteAllBytes(target.FinalPath, payload);
        cache.CompleteEntry(newestKey, 1);
    }

    var directories = Directory.GetDirectories(cacheRoot);
    var totalBytes = Directory.GetFiles(cacheRoot, "*.mp3", SearchOption.AllDirectories)
        .Sum(path => new FileInfo(path).Length);
    Require(directories.Length <= 5, "Speech cache exceeded the entry limit.");
    Require(totalBytes <= 8L * 1024 * 1024, "Speech cache exceeded the byte limit.");
    Require(newestKey is not null && Directory.Exists(Path.Combine(cacheRoot, newestKey)), "Newest completed cache entry was evicted.");
    Require(cache.TryGetEntry(newestKey!, 1, out var paths) && paths.Count == 1, "Newest cache entry cannot be replayed.");
}

static void TestHighPassResponse(WaveFormat format)
{
    var lowFrequencyRms = MeasureFilteredRms(format, 40);
    var voiceFrequencyRms = MeasureFilteredRms(format, 1000);
    Require(
        lowFrequencyRms < voiceFrequencyRms * 0.22,
        $"100 Hz Linkwitz-Riley filter attenuation is too weak: 40 Hz={lowFrequencyRms:F4}, 1 kHz={voiceFrequencyRms:F4}.");
}

static double MeasureFilteredRms(WaveFormat format, double frequency)
{
    const int durationSeconds = 3;
    var sampleCount = format.SampleRate * durationSeconds;
    var source = new byte[sampleCount * sizeof(short)];
    for (var index = 0; index < sampleCount; index++)
    {
        var value = (short)(Math.Sin(2 * Math.PI * frequency * index / format.SampleRate) * short.MaxValue * 0.5);
        BitConverter.TryWriteBytes(source.AsSpan(index * sizeof(short), sizeof(short)), value);
    }

    using var provider = new ProgressiveWaveProvider(format);
    provider.Append(source, 0, source.Length);
    provider.Complete();
    var output = new byte[source.Length];
    var totalRead = 0;
    while (totalRead < output.Length)
    {
        var read = provider.Read(output, totalRead, output.Length - totalRead);
        if (read == 0)
        {
            break;
        }

        totalRead += read;
    }

    var skipSamples = format.SampleRate / 2;
    double squareSum = 0;
    var measuredSamples = 0;
    for (var index = skipSamples; index < totalRead / sizeof(short); index++)
    {
        var sample = BitConverter.ToInt16(output, index * sizeof(short)) / 32768d;
        squareSum += sample * sample;
        measuredSamples++;
    }

    return Math.Sqrt(squareSum / measuredSamples);
}

static HashSet<string> ExistingFiles(string path)
{
    return Directory.Exists(path)
        ? Directory.GetFiles(path).ToHashSet(StringComparer.OrdinalIgnoreCase)
        : new HashSet<string>(StringComparer.OrdinalIgnoreCase);
}

static void Require(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

sealed class SpeechResponseHandler : HttpMessageHandler
{
    public Queue<(HttpStatusCode Status, string Body)> Errors { get; } = new();
    public int Requests { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Requests++;
        return Task.FromResult(Errors.TryDequeue(out var error)
            ? new HttpResponseMessage(error.Status) { Content = new StringContent(error.Body) }
            : new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3]) });
    }
}
