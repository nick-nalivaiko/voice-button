namespace VoiceButton.Services;

internal static class SpeechChunkRetry
{
    public const int MaxAttempts = 3;

    public static async Task RunAsync(
        int chunkNumber,
        int chunkCount,
        Func<int, Task> play,
        Action<int, Exception> reportFailure,
        CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await play(attempt);
                return;
            }
            catch (Exception ex) when (ex is not (OperationCanceledException or SpeechQuotaExceededException))
            {
                reportFailure(attempt, ex);
                if (attempt == MaxAttempts)
                {
                    throw new InvalidOperationException(
                        $"Не удалось озвучить часть {chunkNumber} из {chunkCount} после {MaxAttempts} попыток.",
                        ex);
                }

                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken);
            }
        }
    }
}
