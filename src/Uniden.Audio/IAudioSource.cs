using NAudio.Wave;

namespace Uniden.Audio;

/// <summary>A live stream of 16-bit PCM audio from a scanner.</summary>
public interface IAudioSource : IAsyncDisposable
{
    string Description { get; }

    /// <summary>16-bit PCM format of <see cref="DataAvailable"/>. Valid after <see cref="StartAsync"/> returns.</summary>
    WaveFormat Format { get; }

    bool IsRunning { get; }

    /// <summary>Raised on a background thread with PCM bytes in <see cref="Format"/>. The buffer is only valid during the call.</summary>
    event Action<ReadOnlyMemory<byte>>? DataAvailable;

    /// <summary>Raised when the stream stops on its own: error (non-null) or server/device closed.</summary>
    event Action<Exception?>? Stopped;

    Task StartAsync(CancellationToken ct);

    Task StopAsync();
}
