using System.Threading.Channels;
using ScannerMaster.Aprs;
using ScannerMaster.Core;
using Uniden.Audio;

namespace ScannerMaster.App;

/// <summary>
/// Feeds an audio source into an <see cref="AprsDecoder"/> on a background task, so decoding never
/// holds up the audio thread (recording and listening). <see cref="Decoded"/> is raised on that task.
/// </summary>
public sealed class AprsAudioTap : IDisposable
{
    private readonly IAudioSource _source;
    private readonly Channel<byte[]> _queue = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(200) { FullMode = BoundedChannelFullMode.DropOldest, SingleReader = true });
    private readonly Task _worker;

    public event Action<AprsDecoded>? Decoded;

    public AprsAudioTap(IAudioSource source)
    {
        _source = source;
        var decoder = new AprsDecoder(source.Format.SampleRate);
        decoder.Decoded += d => Decoded?.Invoke(d);
        var channels = source.Format.Channels;
        _worker = Task.Run(async () =>
        {
            await foreach (var chunk in _queue.Reader.ReadAllAsync())
            {
                try { decoder.ProcessPcm16(chunk, channels); }
                catch (Exception ex) { AppLog.Error("APRS decoder", ex); }
            }
        });
        _source.DataAvailable += OnData;
    }

    private void OnData(ReadOnlyMemory<byte> pcm) => _queue.Writer.TryWrite(pcm.ToArray());

    public void Dispose()
    {
        _source.DataAvailable -= OnData;
        _queue.Writer.TryComplete();
        _worker.Wait(TimeSpan.FromSeconds(2));
    }
}
