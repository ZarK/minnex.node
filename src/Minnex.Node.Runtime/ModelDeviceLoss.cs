namespace Minnex.Node.Runtime;

/// <summary>
/// Tells a lost graphics device from the failures of one item. When the WebGPU device is lost, every session on it fails
/// to read its results back ("BufferManager::Download ... Failed to download data"), and goes on failing until the
/// session is made again. That is a failure of the device, never of the photo that was in the run.
/// </summary>
public static class ModelDeviceLoss
{
    /// <summary>The texts that tell a lost device in an error message.</summary>
    public static IReadOnlyList<string> Markers { get; } = new[]
    {
        "BufferManager::Download",
        "MapAsyncStatus",
        "Failed to download data",
        "device was lost",
        "device lost",
        "DXGI_ERROR_DEVICE_REMOVED",
        "DXGI_ERROR_DEVICE_RESET",
    };

    /// <summary>Where the lanes and the runtime say what they do about a lost device: the engine's log.</summary>
    public static Action<string> Log { get; set; } = Console.WriteLine;

    /// <summary>Whether <paramref name="exception"/>, or an exception inside it, says that the graphics device was lost.</summary>
    public static bool Is(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (Is(current.Message))
            {
                return true;
            }

            if (current is AggregateException aggregate && aggregate.InnerExceptions.Any(inner => Is((Exception?)inner)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Whether a recorded error message says that the graphics device was lost.</summary>
    public static bool Is(string? message) =>
            !string.IsNullOrEmpty(message) && Markers.Any(marker => message.Contains(marker, StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The graphics device was lost and a session made again on it was lost too. The work may run on the CPU
/// (<see cref="ModelRuntime.RunAsync{T}"/> does), and the items it failed are not failures of their own.
/// </summary>
public sealed class ModelDeviceLostException : ModelSessionException
{
    public ModelDeviceLostException(string message, Exception innerException)
            : base(message, innerException)
    {
    }
}
