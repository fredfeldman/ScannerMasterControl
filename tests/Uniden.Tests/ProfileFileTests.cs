using ScannerMaster.App;

namespace Uniden.Tests;

public sealed class ProfileFileTests : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"smc-{Guid.NewGuid():N}{ProfileFile.Extension}");

    [Fact]
    public void Round_trip_gives_new_ids_and_unique_names()
    {
        ScannerSettings[] mine =
        [
            new() { Id = "aaa", Name = "SDS200", SerialPort = "COM6", Host = "192.0.2.10", AudioSource = "network", RecordCalls = true },
            new() { Id = "bbb", Name = "Truck SDS100", UseNetwork = false, SerialPort = "COM9", PushIntervalMs = 250, MonitorAudio = true },
        ];
        ProfileFile.Save(_path, mine);

        var text = File.ReadAllText(_path);
        Assert.Contains("ScannerMasterControl.Profiles", text);
        Assert.DoesNotContain("\"aaa\"", text); // ids are not exported

        var imported = ProfileFile.Load(_path, existingNames: ["SDS200"]);

        Assert.Equal(["SDS200 (2)", "Truck SDS100"], imported.Select(s => s.Name));
        Assert.All(imported, s => Assert.Equal(10, s.Id.Length));
        Assert.NotEqual(imported[0].Id, imported[1].Id);
        Assert.Equal(("COM6", "192.0.2.10", "network", true), (imported[0].SerialPort, imported[0].Host, imported[0].AudioSource, imported[0].RecordCalls));
        Assert.Equal((250, true), (imported[1].PushIntervalMs, imported[1].MonitorAudio));
    }

    [Theory]
    [InlineData("{ \"Scanners\": [] }")]          // no format marker
    [InlineData("not json at all")]
    [InlineData("{ \"Format\": \"Other\" }")]
    public void Rejects_other_files(string content)
    {
        File.WriteAllText(_path, content);
        Assert.Throws<FormatException>(() => ProfileFile.Load(_path, []));
    }

    public void Dispose() => File.Delete(_path);
}
