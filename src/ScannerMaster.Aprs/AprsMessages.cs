namespace ScannerMaster.Aprs;

/// <summary>APRS messages addressed to the user.</summary>
public static class AprsMessages
{
    /// <summary>
    /// Whether <paramref name="p"/> is a message for <paramref name="myCallsign"/>: addressed to that callsign with any
    /// SSID (N0CALL, N0CALL-7, N0CALL-9 are all the same person). Acknowledgements and rejects ("ack12") don't count.
    /// </summary>
    public static bool IsFor(AprsPacket p, string? myCallsign)
    {
        if (p.Type != AprsType.Message || string.IsNullOrWhiteSpace(myCallsign)) return false;
        if (!string.Equals(Base(p.Addressee), Base(myCallsign), StringComparison.OrdinalIgnoreCase)) return false;
        return !IsAck(p.MessageText);
    }

    /// <summary>"ack12" / "rej12": a reply to a message, not one to read.</summary>
    public static bool IsAck(string text)
    {
        var t = text.Trim();
        return t.Length is > 3 and <= 9 && (t.StartsWith("ack", StringComparison.Ordinal) || t.StartsWith("rej", StringComparison.Ordinal))
               && !t[3..].Contains(' ');
    }

    /// <summary>The callsign without its SSID, upper case.</summary>
    public static string Base(string callsign)
    {
        var c = callsign.Trim().ToUpperInvariant();
        var dash = c.IndexOf('-');
        return dash > 0 ? c[..dash] : c;
    }
}
