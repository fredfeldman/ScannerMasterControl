using System.Reflection;
using System.Runtime.InteropServices;
using ScannerMaster.Sdr;
using ScannerMaster.Sdr.HackRf;

namespace Uniden.Tests;

public class HackRfTests
{
    [Theory]
    [InlineData(8)]
    [InlineData(12)]
    [InlineData(20)]
    [InlineData(1024)]
    [InlineData(4004)]
    public void Fft_matches_a_plain_dft(int n)
    {
        var random = new Random(n);
        var re = Enumerable.Range(0, n).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var im = Enumerable.Range(0, n).Select(_ => (float)(random.NextDouble() * 2 - 1)).ToArray();
        var (xr, xi) = ((float[])re.Clone(), (float[])im.Clone());
        new Fft(n).Forward(xr, xi);
        // Check a spread of bins (all of them for small sizes).
        var bins = n <= 64 ? Enumerable.Range(0, n) : new[] { 0, 1, 7, n / 3, n / 2, n - 1 };
        foreach (var k in bins)
        {
            double sr = 0, si = 0;
            for (var j = 0; j < n; j++)
            {
                var a = -2 * Math.PI * ((long)j * k % n) / n;
                sr += re[j] * Math.Cos(a) - im[j] * Math.Sin(a);
                si += re[j] * Math.Sin(a) + im[j] * Math.Cos(a);
            }
            Assert.True(Math.Abs(xr[k] - sr) < 1e-3 * Math.Sqrt(n) && Math.Abs(xi[k] - si) < 1e-3 * Math.Sqrt(n), $"n={n} k={k}: {xr[k]},{xi[k]} vs {sr},{si}");
        }
    }

    [Fact]
    public void Fft_sizes_and_sweep_plan_follow_hackrf_sweep()
    {
        Assert.Equal(4004, HackRfSweepDecoder.FftSizeFor(5_000));
        Assert.Equal(20, HackRfSweepDecoder.FftSizeFor(1_000_000));
        Assert.Equal(4, HackRfSweepDecoder.FftSizeFor(5_000_000));
        Assert.Equal(8180, HackRfSweepDecoder.FftSizeFor(2_445));
        Assert.Equal(8180, HackRfSweepDecoder.FftSizeFor(1_000));          // clamped like -w 2445
        Assert.Equal(new ushort[] { 150, 170 }, HackRfSweepDecoder.PlanRange(150_500_000, 160_000_000));
        Assert.Equal(new ushort[] { 136, 176 }, HackRfSweepDecoder.PlanRange(136_000_000, 174_000_000));
        Assert.Equal(new ushort[] { 462, 482 }, HackRfSweepDecoder.PlanRange(462_000_000, 468_000_000));
    }

    /// <summary>
    /// One sweep-mode block as the HackRF sends it: 0x7F 0x7F, the frequency (u64 LE), then I/Q bytes, with
    /// the receiver tuned to frequency + 7.5 MHz and the given tones (absolute Hz) on air.
    /// </summary>
    private static byte[] Block(long hz, params long[] tonesHz)
    {
        var block = new byte[HackRfSweepDecoder.BytesPerBlock];
        block[0] = block[1] = 0x7F;
        BitConverter.GetBytes((ulong)hz).CopyTo(block, 2);
        var lo = hz + HackRfSweepDecoder.OffsetHz;
        var random = new Random((int)(hz / 1000));
        for (var n = 0; (10 + 2 * n + 1) < block.Length; n++)
        {
            double i = (random.NextDouble() - 0.5) * 2, q = (random.NextDouble() - 0.5) * 2;   // a little noise
            foreach (var tone in tonesHz)
            {
                var phase = 2 * Math.PI * (tone - lo) * n / HackRfSweepDecoder.SampleRate;
                i += 40 * Math.Cos(phase);
                q += 40 * Math.Sin(phase);
            }
            block[10 + 2 * n] = (byte)(sbyte)Math.Clamp(Math.Round(i), -127, 127);
            block[10 + 2 * n + 1] = (byte)(sbyte)Math.Clamp(Math.Round(q), -127, 127);
        }
        return block;
    }

    private static int Peak(SpectrumRow row) => Array.IndexOf(row.Db, row.Db.Max());

    [Fact]
    public void Decoder_turns_blocks_into_the_two_quarter_band_rows()
    {
        var decoder = new HackRfSweepDecoder(5_000, firstMHz: 150);
        Assert.Equal(4004, decoder.FftSize);
        var time = new DateTime(2026, 12, 3, 12, 0, 0);

        // Blocks before the sweep's first frequency are dropped, as hackrf_sweep does.
        Assert.Empty(decoder.Decode(Block(155_000_000, 157_000_000), time));

        var transfer = Block(150_000_000, 152_012_500, 162_300_000).Concat(Block(155_000_000, 155_340_000)).ToArray();
        var rows = decoder.Decode(transfer, time);
        Assert.Equal(4, rows.Count);
        Assert.Equal(new long[] { 150_000_000, 160_000_000, 155_000_000, 165_000_000 }, rows.Select(r => r.StartHz));
        Assert.All(rows, r =>
        {
            Assert.Equal(1001, r.Db.Length);
            Assert.Equal(5_000_000, r.EndHz - r.StartHz, 2.0);
            Assert.Equal(time, r.Time);
        });

        // Each tone peaks in the bin that holds it, well above the noise.
        foreach (var (row, tone) in new[] { (rows[0], 152_012_500L), (rows[1], 162_300_000L), (rows[2], 155_340_000L) })
        {
            var p = Peak(row);
            Assert.InRange(row.CenterOf(p), tone - row.BinHz, tone + row.BinHz);
            Assert.True(row.Db[p] - row.Db.Order().ElementAt(row.Db.Length / 2) > 30, $"{tone}: peak {row.Db[p]}");
        }
        Assert.True(rows[3].Db.Max() - rows[3].Db.Order().ElementAt(500) < 20, "the empty row has no strong signal");

        // A new pass over the first frequency counts a sweep.
        Assert.Equal(0, decoder.Sweeps);
        decoder.Decode(Block(150_000_000), time);
        Assert.Equal(1, decoder.Sweeps);
    }

    [Fact]
    public void Decoded_hackrf_blocks_feed_the_signal_finder()
    {
        var sweep = new SweepSettings(150_000_000, 160_000_000, 5_000);
        var finder = new SignalFinder(sweep);
        var decoder = new HackRfSweepDecoder(sweep.BinHz, HackRfSweepDecoder.PlanRange(sweep.StartHz, sweep.StopHz)[0]);
        var start = new DateTime(2026, 12, 3, 12, 0, 0);
        for (var s = 0; s < 4; s++)
        {
            var t = start.AddSeconds(s);
            var transfer = Block(150_000_000, 154_430_000).Concat(Block(155_000_000, 155_340_000)).ToArray();
            foreach (var row in decoder.Decode(transfer, t)) finder.Process(row);
        }
        var found = finder.Snapshot();
        Assert.Contains(found, c => c.ChannelHz == 154_430_000);
        Assert.Contains(found, c => c.ChannelHz == 155_340_000);
        Assert.All(found, c => Assert.True(c.ChannelHz is 154_430_000 or 155_340_000, $"unexpected {c.ChannelHz}"));
    }

    [Fact]
    public void Native_layer_declares_no_transmit_function()
    {
        // Receive only: every native entry point in the SDR library must be on this list, and none may transmit.
        string[] allowed =
        [
            "hackrf_init", "hackrf_exit", "hackrf_device_list", "hackrf_device_list_free", "hackrf_open_by_serial", "hackrf_close",
            "hackrf_usb_api_version_read", "hackrf_usb_board_id_name", "hackrf_set_sample_rate_manual", "hackrf_set_baseband_filter_bandwidth",
            "hackrf_set_lna_gain", "hackrf_set_vga_gain", "hackrf_set_amp_enable", "hackrf_init_sweep", "hackrf_start_rx_sweep",
            "hackrf_stop_rx", "hackrf_is_streaming", "hackrf_error_name",
            "hackrf_set_freq", "hackrf_start_rx",   // Classify's capture: tunes and receives (hackrf_start_tx stays out)
            "bladerf_get_device_list", "bladerf_free_device_list", "bladerf_open", "bladerf_close", "bladerf_get_board_name",
            "bladerf_is_fpga_configured", "bladerf_get_frequency_range", "bladerf_set_sample_rate", "bladerf_set_bandwidth",
            "bladerf_set_gain_mode", "bladerf_set_gain", "bladerf_set_frequency", "bladerf_get_quick_tune", "bladerf_schedule_retune",
            "bladerf_sync_config", "bladerf_enable_module", "bladerf_sync_rx", "bladerf_get_timestamp", "bladerf_strerror",
            // librtlsdr (RTL-SDR dongles have no transmitter at all, but the list stays explicit).
            "rtlsdr_get_device_count", "rtlsdr_get_device_usb_strings", "rtlsdr_get_index_by_serial", "rtlsdr_open", "rtlsdr_close",
            "rtlsdr_set_sample_rate", "rtlsdr_set_center_freq", "rtlsdr_set_freq_correction", "rtlsdr_set_direct_sampling",
            "rtlsdr_get_tuner_gains", "rtlsdr_set_tuner_gain_mode", "rtlsdr_set_tuner_gain", "rtlsdr_reset_buffer",
            "rtlsdr_read_sync", "rtlsdr_read_async", "rtlsdr_cancel_async",
        ];
        var entryPoints = typeof(SignalFinder).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(m => m.GetCustomAttribute<DllImportAttribute>() is { } d ? d.EntryPoint ?? m.Name : null)
            .OfType<string>()
            .ToList();
        Assert.NotEmpty(entryPoints);
        Assert.All(entryPoints, e =>
        {
            Assert.Contains(e, allowed);
            Assert.DoesNotMatch("(?i)(_tx|tx_|transmit|txvga)", e);
        });
    }

    [Fact]
    public async Task A_missing_libhackrf_gives_install_advice()
    {
        var empty = Directory.CreateTempSubdirectory("smc-nohackrf-");
        try
        {
            IReadOnlyList<HackRfDeviceInfo> devices;
            try
            {
                devices = HackRfSweepSource.ListDevices(empty.FullName);
            }
            catch (FileNotFoundException ex)
            {
                // The usual case on a PC without HackRF software.
                Assert.Contains("hackrf.dll", ex.Message);
                var error = await Assert.ThrowsAsync<FileNotFoundException>(async () =>
                {
                    await foreach (var _ in new HackRfSweepSource(folder: empty.FullName).ReadAsync(new SweepSettings(150_000_000, 160_000_000, 5_000), CancellationToken.None)) { }
                });
                Assert.Contains("Install the HackRF tools", error.Message);
                return;
            }
            // libhackrf is installed here: listing must work (with or without a HackRF plugged in).
            Assert.All(devices, d => Assert.False(string.IsNullOrEmpty(d.Serial)));
        }
        finally
        {
            empty.Delete();
        }
    }

    [Fact]
    public void The_tools_folder_can_be_the_top_of_a_conda_install()
    {
        var top = Directory.CreateTempSubdirectory("smc-conda-");
        try
        {
            var bin = Directory.CreateDirectory(Path.Combine(top.FullName, "Library", "bin"));
            var folders = SdrSoftware.Folders(top.FullName).ToList();
            Assert.Equal(top.FullName, folders[0]);
            Assert.Equal(bin.FullName, folders[1]);
            Assert.DoesNotContain(Path.Combine(top.FullName, "bin"), folders);   // only folders that exist
        }
        finally
        {
            top.Delete(recursive: true);
        }
    }

    [Fact]
    public void Device_names_use_the_short_serial()
    {
        var d = new HackRfDeviceInfo("0000000000000000457863c82b4f1a3f", "HackRF One");
        Assert.Equal("457863c82b4f1a3f", d.ShortSerial);
        Assert.Equal("HackRF One 457863c82b4f1a3f", d.ToString());
    }
}
