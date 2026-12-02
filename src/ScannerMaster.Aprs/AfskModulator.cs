namespace ScannerMaster.Aprs;

/// <summary>Bell 202 AFSK modulator: builds the audio for AX.25 frames (used for tests and the self test).</summary>
public static class AfskModulator
{
    /// <summary>
    /// Audio for one transmission: <paramref name="preambleFlags"/> flags, the frame with FCS and bit
    /// stuffing, NRZI-coded, then two closing flags. Amplitude 0.5.
    /// </summary>
    public static float[] Modulate(byte[] frameWithoutFcs, int sampleRate, int preambleFlags = 24)
    {
        var fcs = Crc16.Compute(frameWithoutFcs);
        var data = frameWithoutFcs.Concat(new[] { (byte)(fcs & 0xFF), (byte)(fcs >> 8) }).ToArray();

        var bits = new List<int>();
        void Flag() { for (var i = 0; i < 8; i++) bits.Add((0x7E >> i) & 1); }
        for (var i = 0; i < preambleFlags; i++) Flag();
        var ones = 0;
        foreach (var b in data)
            for (var i = 0; i < 8; i++)
            {
                var bit = (b >> i) & 1;
                bits.Add(bit);
                ones = bit == 1 ? ones + 1 : 0;
                if (ones == 5) { bits.Add(0); ones = 0; }
            }
        Flag(); Flag();

        // NRZI: 0 = change tone, 1 = keep.
        var samples = new List<float>();
        var tone = true; // mark
        double phase = 0, clock = 0;
        var perBit = sampleRate / 1200.0;
        foreach (var bit in bits)
        {
            if (bit == 0) tone = !tone;
            clock += perBit;
            var n = (int)Math.Round(clock) - samples.Count;
            var step = 2 * Math.PI * (tone ? 1200 : 2200) / sampleRate;
            for (var i = 0; i < n; i++) { samples.Add((float)(0.5 * Math.Sin(phase))); phase += step; }
        }
        return samples.ToArray();
    }
}
