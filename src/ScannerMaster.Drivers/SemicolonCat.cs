using System.Globalization;
using System.Text;

namespace ScannerMaster.Drivers;

/// <summary>
/// The ";"-terminated ASCII CAT shared by Kenwood's TS series and Yaesu's newer radios: "FA;" asks,
/// "FA00145125000;" answers, "?;" (Kenwood also "E;"/"O;") is an error, and set commands have no reply.
/// </summary>
internal sealed class SemicolonCat(PortReader port)
{
    public static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(600);

    /// <summary>Sends "cmd;" and returns the reply that starts with the command's two letters, without ";"; null for an error reply.</summary>
    public async Task<string?> QueryAsync(string command, CancellationToken ct, TimeSpan? timeout = null)
    {
        port.Discard();
        await port.WriteAsync(Encoding.ASCII.GetBytes(command + ";"), ct).ConfigureAwait(false);
        var head = command.Length >= 2 ? command[..2] : command;
        var deadline = DateTime.UtcNow + (timeout ?? Timeout);
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero) throw new TimeoutException($"{port.Description}: no reply to {head}.");
            var reply = Encoding.ASCII.GetString(await port.ReadFrameAsync((byte)';', left, ct).ConfigureAwait(false)).Trim().TrimEnd(';').Trim();
            if (reply is "?" or "E" or "O") return null;
            if (reply.StartsWith(head, StringComparison.Ordinal)) return reply;
            // Anything else is an auto-information report or a stray reply: keep reading.
        }
    }

    /// <summary>Sends a command that has no reply.</summary>
    public Task SendAsync(string command, CancellationToken ct) => port.WriteAsync(Encoding.ASCII.GetBytes(command + ";"), ct);

    /// <summary>A numeric level after the command ("AG0128" for "AG0" → 128), or null.</summary>
    public async Task<int?> LevelAsync(string command, CancellationToken ct)
    {
        var r = await QueryAsync(command, ct).ConfigureAwait(false);
        return r is not null && r.Length > command.Length && int.TryParse(r[command.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : null;
    }

    /// <summary>Sets a 3-digit level and reads it back; true if the radio still answers the command.</summary>
    public async Task<bool> SetLevelAsync(string command, int value, CancellationToken ct)
    {
        await SendAsync($"{command}{value:D3}", ct).ConfigureAwait(false);
        return await LevelAsync(command, ct).ConfigureAwait(false) is not null;
    }

    /// <summary>Turns auto-information off; returns the setting to restore on disconnect, or null.</summary>
    public async Task<string?> AutoInfoOffAsync(CancellationToken ct)
    {
        try
        {
            if (await QueryAsync("AI", ct).ConfigureAwait(false) is { Length: >= 3 } ai && ai[2] != '0')
            {
                await SendAsync("AI0", ct).ConfigureAwait(false);
                return ai;
            }
        }
        catch (TimeoutException) { }
        return null;
    }

    /// <summary>Best effort, on disconnect.</summary>
    public async Task RestoreAsync(string? saved)
    {
        if (saved is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
            await SendAsync(saved, cts.Token).ConfigureAwait(false);
        }
        catch { /* the port may already be gone */ }
    }
}
