namespace Uniden.Transport;

/// <summary>
/// A byte pipe to a scanner. Implementations do no framing; see <see cref="UnidenFramer"/>.
/// </summary>
public interface ITransport : IAsyncDisposable
{
    /// <summary>Human-readable endpoint, e.g. "COM5" or "udp://192.168.1.50:50536".</summary>
    string Description { get; }

    Task OpenAsync(CancellationToken ct);

    Task WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct);

    /// <summary>Reads the next chunk of bytes. Returns 0 when the transport has closed.</summary>
    ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct);
}
