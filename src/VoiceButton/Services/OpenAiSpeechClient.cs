using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using VoiceButton.Models;

namespace VoiceButton.Services;

public sealed class OpenAiSpeechClient(HttpClient httpClient)
{
    public static bool HasUsableApiKey()
    {
        return GetApiKey() is not null;
    }

    public static string? GetApiKey()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        return key.Contains("PASTE_YOUR_OPENAI_API_KEY_HERE", StringComparison.OrdinalIgnoreCase)
            ? null
            : key.Trim();
    }

    public async Task<ApiKeyValidationResult> ValidateApiKeyAsync(CancellationToken cancellationToken)
    {
        var apiKey = GetApiKey();
        if (apiKey is null)
        {
            return new ApiKeyValidationResult(false, "OPENAI_API_KEY не задан.");
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.openai.com/v1/models");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

        using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (response.IsSuccessStatusCode)
        {
            return new ApiKeyValidationResult(true, "OpenAI API key принят сервером.");
        }

        return new ApiKeyValidationResult(false, $"OpenAI вернул {(int)response.StatusCode}: {TrimError(body)}");
    }

    public async Task<OpenAiSpeechStream> CreateSpeechStreamAsync(
        string text,
        VoiceButtonSettings settings,
        CancellationToken cancellationToken,
        string? instructionsOverride = null)
    {
        var apiKey = GetApiKey()
            ?? throw new InvalidOperationException("OPENAI_API_KEY не задан. Вставь ключ в разделе Озвучка.");

        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.openai.com/v1/audio/speech");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        request.Content = JsonContent.Create(new SpeechRequest(
            settings.Model,
            text,
            settings.Voice,
            SupportsInstructions(settings.Model) ? instructionsOverride ?? settings.Instructions : null,
            settings.ResponseFormat,
            settings.Speed,
            "audio"));

        var response = await httpClient.SendAsync(
            request,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);

        if (!response.IsSuccessStatusCode)
        {
            try
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && IsInsufficientQuota(body))
                {
                    throw new SpeechQuotaExceededException();
                }

                throw new InvalidOperationException($"OpenAI TTS вернул {(int)response.StatusCode}: {TrimError(body)}");
            }
            finally
            {
                response.Dispose();
            }
        }

        try
        {
            var audioStream = await response.Content.ReadAsStreamAsync(cancellationToken);
            return new OpenAiSpeechStream(response, audioStream);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    private static bool IsInsufficientQuota(string body)
    {
        // Other 429s can be temporary. Do not infer quota from free-form error messages.
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty("error", out var error)
                && error.ValueKind == JsonValueKind.Object
                && (IsQuotaField(error, "code") || IsQuotaField(error, "type"));
        }
        catch (JsonException)
        {
            return false;
        }

        static bool IsQuotaField(JsonElement error, string field) =>
            error.TryGetProperty(field, out var value)
            && value.ValueKind == JsonValueKind.String
            && value.ValueEquals("insufficient_quota");
    }

    private static bool SupportsInstructions(string model)
    {
        return model.StartsWith("gpt-4o-mini-tts", StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimError(string body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return "без текста ошибки";
        }

        body = body.ReplaceLineEndings(" ").Trim();
        return body.Length <= 320 ? body : body[..320] + "...";
    }

    private sealed record SpeechRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("voice")] string Voice,
        [property: JsonPropertyName("instructions")]
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Instructions,
        [property: JsonPropertyName("response_format")] string ResponseFormat,
        [property: JsonPropertyName("speed")] double Speed,
        [property: JsonPropertyName("stream_format")] string StreamFormat);
}

internal sealed class SpeechQuotaExceededException()
    : InvalidOperationException("OpenAI TTS HTTP 429 (insufficient_quota).")
{
}

public sealed class OpenAiSpeechStream(HttpResponseMessage response, Stream audioStream) : IAsyncDisposable
{
    private HttpResponseMessage? _response = response;

    public Stream AudioStream { get; } = audioStream;

    public async ValueTask DisposeAsync()
    {
        var ownedResponse = Interlocked.Exchange(ref _response, null);
        if (ownedResponse is null)
        {
            return;
        }

        try
        {
            await AudioStream.DisposeAsync();
        }
        finally
        {
            ownedResponse.Dispose();
        }
    }
}

public sealed record ApiKeyValidationResult(bool IsValid, string Detail);
