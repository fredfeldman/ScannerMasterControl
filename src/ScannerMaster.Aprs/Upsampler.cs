namespace ScannerMaster.Aprs;

/// <summary>
/// Streaming integer upsampler (zero-stuff + windowed-sinc low-pass, polyphase). Demodulating 8 kHz audio
/// at 16-24 kHz gives the bit clock and correlators finer steps, which decodes noticeably more packets.
/// </summary>
internal sealed class Upsampler
{
    private readonly int _factor;
    private readonly float[][] _phases;   // _phases[p][k]: tap for output phase p, input history k
    private readonly float[] _history;
    private int _pos;

    public Upsampler(int factor, int tapsPerPhase = 16)
    {
        _factor = factor;
        var taps = tapsPerPhase * factor;
        var h = new double[taps];
        var c = (taps - 1) / 2.0;
        for (var n = 0; n < taps; n++)
        {
            var t = (n - c) / factor;
            var sinc = t == 0 ? 1 : Math.Sin(Math.PI * t) / (Math.PI * t);
            h[n] = sinc * (0.54 - 0.46 * Math.Cos(2 * Math.PI * n / (taps - 1)));
        }
        _phases = new float[factor][];
        for (var p = 0; p < factor; p++)
        {
            _phases[p] = new float[tapsPerPhase];
            for (var k = 0; k < tapsPerPhase; k++) _phases[p][k] = (float)h[p + k * factor];
        }
        _history = new float[tapsPerPhase];
    }

    /// <summary>Writes <c>input.Length * factor</c> samples to <paramref name="output"/>.</summary>
    public void Process(ReadOnlySpan<float> input, Span<float> output)
    {
        var len = _history.Length;
        var o = 0;
        foreach (var x in input)
        {
            _history[_pos] = x;
            for (var p = 0; p < _factor; p++)
            {
                var taps = _phases[p];
                float acc = 0;
                var j = _pos;
                for (var k = 0; k < len; k++)
                {
                    acc += taps[k] * _history[j];
                    if (--j < 0) j = len - 1;
                }
                output[o++] = acc;
            }
            if (++_pos == len) _pos = 0;
        }
    }
}
