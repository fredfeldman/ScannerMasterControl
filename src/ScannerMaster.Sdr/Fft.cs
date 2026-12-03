namespace ScannerMaster.Sdr;

/// <summary>
/// Forward complex FFT of any size: radix-2 for powers of two, Bluestein's chirp-z (built on a radix-2
/// FFT of at least 2n-1 points) for the rest. hackrf_sweep's sizes are odd multiples of four (4004 for
/// 5 kHz bins), so both are needed. Not thread-safe: use one per thread.
/// </summary>
public sealed class Fft
{
    private readonly int _n;
    private readonly Radix2? _direct;

    // Bluestein: chirp w[k] = exp(-iπk²/n), and the FFT of the conjugate chirp, zero-padded to m points.
    private readonly Radix2? _conv;
    private readonly double[]? _wRe, _wIm, _bRe, _bIm, _aRe, _aIm;

    public Fft(int n)
    {
        if (n < 1) throw new ArgumentOutOfRangeException(nameof(n));
        _n = n;
        if ((n & (n - 1)) == 0)
        {
            _direct = new Radix2(n);
            _aRe = new double[n];
            _aIm = new double[n];
            return;
        }
        var m = 1;
        while (m < 2 * n - 1) m <<= 1;
        _conv = new Radix2(m);
        _wRe = new double[n];
        _wIm = new double[n];
        for (var k = 0; k < n; k++)
        {
            // k² mod 2n keeps the angle small and exact for large k.
            var angle = Math.PI * ((long)k * k % (2L * n)) / n;
            _wRe[k] = Math.Cos(angle);
            _wIm[k] = -Math.Sin(angle);
        }
        _bRe = new double[m];
        _bIm = new double[m];
        _bRe[0] = _wRe[0];
        _bIm[0] = -_wIm[0];
        for (var k = 1; k < n; k++)
        {
            _bRe[k] = _bRe[m - k] = _wRe[k];
            _bIm[k] = _bIm[m - k] = -_wIm[k];
        }
        _conv.Transform(_bRe, _bIm);
        _aRe = new double[m];
        _aIm = new double[m];
    }

    public int Size => _n;

    /// <summary>In-place forward transform (no scaling): X[k] = Σ x[j]·exp(-2πi·jk/n).</summary>
    public void Forward(float[] re, float[] im)
    {
        if (re.Length < _n || im.Length < _n) throw new ArgumentException("Arrays are shorter than the FFT size.");
        var aRe = _aRe!;
        var aIm = _aIm!;
        if (_direct is not null)
        {
            for (var i = 0; i < _n; i++) { aRe[i] = re[i]; aIm[i] = im[i]; }
            _direct.Transform(aRe, aIm);
            for (var i = 0; i < _n; i++) { re[i] = (float)aRe[i]; im[i] = (float)aIm[i]; }
            return;
        }
        var wRe = _wRe!;
        var wIm = _wIm!;
        Array.Clear(aRe);
        Array.Clear(aIm);
        for (var k = 0; k < _n; k++)
        {
            aRe[k] = re[k] * wRe[k] - im[k] * wIm[k];
            aIm[k] = re[k] * wIm[k] + im[k] * wRe[k];
        }
        _conv!.Transform(aRe, aIm);
        for (var k = 0; k < aRe.Length; k++)
        {
            var r = aRe[k] * _bRe![k] - aIm[k] * _bIm![k];
            var i = aRe[k] * _bIm[k] + aIm[k] * _bRe[k];
            aRe[k] = r;
            aIm[k] = i;
        }
        _conv.Inverse(aRe, aIm);
        for (var k = 0; k < _n; k++)
        {
            re[k] = (float)(aRe[k] * wRe[k] - aIm[k] * wIm[k]);
            im[k] = (float)(aRe[k] * wIm[k] + aIm[k] * wRe[k]);
        }
    }

    /// <summary>Iterative radix-2 FFT: bit reversal, a twiddle-free first pass, then stages with contiguous twiddles.</summary>
    private sealed class Radix2
    {
        private readonly int _n;
        private readonly int[] _swapA, _swapB;
        private readonly double[] _cos, _sin;   // stage by stage: for size s, s/2 twiddles starting at s/2 - 2 (sizes 4, 8, …)

        public Radix2(int n)
        {
            _n = n;
            var bits = 0;
            while ((1 << bits) < n) bits++;
            var a = new List<int>();
            var b = new List<int>();
            for (var i = 0; i < n; i++)
            {
                var r = 0;
                for (var k = 0; k < bits; k++) if ((i & (1 << k)) != 0) r |= 1 << (bits - 1 - k);
                if (r > i)
                {
                    a.Add(i);
                    b.Add(r);
                }
            }
            _swapA = [.. a];
            _swapB = [.. b];
            _cos = new double[Math.Max(1, n)];
            _sin = new double[Math.Max(1, n)];
            for (var size = 4; size <= n; size <<= 1)
            {
                var half = size / 2;
                for (var k = 0; k < half; k++)
                {
                    _cos[half - 2 + k] = Math.Cos(2 * Math.PI * k / size);
                    _sin[half - 2 + k] = -Math.Sin(2 * Math.PI * k / size);
                }
            }
        }

        public void Transform(double[] re, double[] im)
        {
            var n = _n;
            for (var i = 0; i < _swapA.Length; i++)
            {
                int x = _swapA[i], y = _swapB[i];
                (re[x], re[y]) = (re[y], re[x]);
                (im[x], im[y]) = (im[y], im[x]);
            }
            // Size 2: twiddle 1.
            for (var a = 0; a + 1 < n; a += 2)
            {
                double tr = re[a + 1], ti = im[a + 1];
                re[a + 1] = re[a] - tr;
                im[a + 1] = im[a] - ti;
                re[a] += tr;
                im[a] += ti;
            }
            for (var size = 4; size <= n; size <<= 1)
            {
                var half = size / 2;
                var t = half - 2;
                for (var start = 0; start < n; start += size)
                {
                    for (var k = 0; k < half; k++)
                    {
                        var c = _cos[t + k];
                        var s = _sin[t + k];
                        var a = start + k;
                        var b = a + half;
                        var tr = re[b] * c - im[b] * s;
                        var ti = re[b] * s + im[b] * c;
                        re[b] = re[a] - tr;
                        im[b] = im[a] - ti;
                        re[a] += tr;
                        im[a] += ti;
                    }
                }
            }
        }

        /// <summary>Inverse transform, scaled by 1/n.</summary>
        public void Inverse(double[] re, double[] im)
        {
            for (var i = 0; i < _n; i++) im[i] = -im[i];
            Transform(re, im);
            var scale = 1.0 / _n;
            for (var i = 0; i < _n; i++)
            {
                re[i] *= scale;
                im[i] = -im[i] * scale;
            }
        }
    }
}
