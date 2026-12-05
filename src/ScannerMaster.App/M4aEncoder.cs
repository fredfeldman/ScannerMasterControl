using System.IO;
using NAudio.MediaFoundation;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace ScannerMaster.App;

/// <summary>
/// Turns a call recording (WAV) into AAC in an M4A file with Windows' Media Foundation encoder, for the call
/// upload services that want it. That encoder only takes 44.1 or 48 kHz, so other rates are resampled to 48 kHz.
/// </summary>
public static class M4aEncoder
{
    private static int _started;
    private static readonly SemaphoreSlim OneAtATime = new(1, 1);

    public static async Task<byte[]> EncodeAsync(string wavPath, CancellationToken ct)
    {
        await OneAtATime.WaitAsync(ct);
        try
        {
            return await Task.Run(() => Encode(wavPath), ct);
        }
        finally
        {
            OneAtATime.Release();
        }
    }

    private static byte[] Encode(string wavPath)
    {
        if (Interlocked.Exchange(ref _started, 1) == 0) MediaFoundationApi.Startup();
        var temp = Path.Combine(Path.GetTempPath(), $"smc-upload-{Guid.NewGuid():N}.m4a");
        try
        {
            using var reader = new WaveFileReader(wavPath);
            ISampleProvider samples = reader.ToSampleProvider();
            if (samples.WaveFormat.Channels > 2) throw new InvalidDataException("The recording has more than two channels.");
            if (samples.WaveFormat.SampleRate is not (44_100 or 48_000)) samples = new WdlResamplingSampleProvider(samples, 48_000);
            MediaFoundationEncoder.EncodeToAac(new SampleToWaveProvider16(samples), temp, 64_000);
            return File.ReadAllBytes(temp);
        }
        finally
        {
            try { File.Delete(temp); } catch (IOException) { }
        }
    }
}
