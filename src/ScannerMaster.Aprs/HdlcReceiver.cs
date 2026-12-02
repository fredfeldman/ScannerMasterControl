namespace ScannerMaster.Aprs;

/// <summary>
/// Turns a stream of NRZI-decoded bits into HDLC frames: finds 0x7E flags, removes stuffed zeros,
/// and passes on frames whose FCS is correct (FCS removed).
/// </summary>
internal sealed class HdlcReceiver
{
    private const int MinFrame = 17;   // two addresses (14) + control (1) + FCS (2)
    private const int MaxFrame = 400;

    private readonly Action<byte[]> _onFrame;
    private readonly List<byte> _frame = new(MaxFrame);
    private int _pattern;     // last 8 bits, newest in bit 7
    private int _byte;
    private int _bitCount;
    private bool _inFrame;

    public HdlcReceiver(Action<byte[]> onFrame) => _onFrame = onFrame;

    public void Bit(int bit)
    {
        _pattern = (_pattern >> 1) | (bit << 7);

        if (_pattern == 0x7E)
        {
            // The flag's first 7 bits went into the accumulator; a whole frame leaves exactly 7 spare bits.
            if (_inFrame && _bitCount == 7 && _frame.Count >= MinFrame)
            {
                var f = _frame.ToArray();
                if (Crc16.Check(f)) _onFrame(f[..^2]);
            }
            _frame.Clear();
            _byte = 0;
            _bitCount = 0;
            _inFrame = true;
            return;
        }
        if ((_pattern & 0xFE) == 0xFE) { _inFrame = false; return; } // seven 1s: abort / idle
        if (!_inFrame) return;
        if ((_pattern & 0xFC) == 0x7C) return;                       // a 0 after five 1s was stuffed

        _byte = (_byte >> 1) | (bit << 7);
        if (++_bitCount == 8)
        {
            if (_frame.Count >= MaxFrame) { _inFrame = false; return; }
            _frame.Add((byte)_byte);
            _bitCount = 0;
        }
    }
}
