using System.Text;
using EvaPulse.Core.Recording;

namespace EvaPulse.Core.Tests;

/// <summary>6.5-m5 — the portable .evapulse format and CSV export: round trip, complete validation, safe text.</summary>
public sealed class PortableSessionTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 16, 0, 0, TimeSpan.Zero);
    private static readonly Guid Id = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Context = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    private static PortableSession Sample(RecordingSessionState state = RecordingSessionState.Finalized) => new(
        new RecordingSessionInfo
        {
            Id = Id, Name = "Hall A — rehearsal", ModuleKind = "pulsator", ModuleInstanceId = Guid.NewGuid(), StartUtc = T0, EndUtc = T0.AddMinutes(30),
            State = state, EndReason = "stopped by the user", InterfaceName = "Ethernet", Context = "Gateway ICMP 192.0.2.1 every 1 s",
        },
        [
            new RecordedMeasurement(Id, "pulsator:a:gateway", "Gateway", Context, 1, T0.AddSeconds(1), "192.0.2.1", "ICMP", "Success", 4.25),
            new RecordedMeasurement(Id, "pulsator:a:gateway", "Gateway", Context, 2, T0.AddSeconds(2), "192.0.2.1", "ICMP", "Timeout", null),
            new RecordedMeasurement(Id, "pulsator:a:gateway", "Gateway", Context, 3, T0.AddTicks(1), "192.0.2.1", "ICMP", "Success", 3.5, PreRoll: true),
        ],
        [new RecordedEvent(Id, T0.AddSeconds(2), "Failure", "Gateway: no answer", "Gateway", "192.0.2.1 · Timeout", "measured ICMP echo", "Ethernet", "ICMP")],
        [new RecordedOutage(Id, T0.AddSeconds(10), T0.AddSeconds(18), "LinkDown", "Restored", null, true, "Ethernet", "Windows interface data")],
        [new RecordingGap(Id, T0.AddSeconds(40), T0.AddSeconds(41), 3, "writer overload")]);

    private static byte[] Bytes(PortableSession session)
    {
        using var stream = new MemoryStream();
        PortableSessionFile.Write(stream, session, "EVA Pulse test", T0.AddHours(1));
        return stream.ToArray();
    }

    private static PortableSession Read(byte[] bytes, PortableSessionFile.Limits? limits = null) => PortableSessionFile.Read(new MemoryStream(bytes), limits);

    /// <summary>Rewrites the data line with a fixed checksum and size (a "valid" file with the given content).</summary>
    private static byte[] Forge(byte[] original, Func<string, string> data, Func<string, string>? manifest = null)
    {
        var text = Encoding.UTF8.GetString(original);
        var split = text.IndexOf('\n', StringComparison.Ordinal);
        var body = Encoding.UTF8.GetBytes(data(text[(split + 1)..]));
        var head = System.Text.RegularExpressions.Regex.Replace(text[..split], "\"dataBytes\":\\d+", $"\"dataBytes\":{body.Length}");
        head = System.Text.RegularExpressions.Regex.Replace(head, "\"dataSha256\":\"[0-9a-f]+\"",
            $"\"dataSha256\":\"{Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(body))}\"");
        head = manifest?.Invoke(head) ?? head;
        return [.. Encoding.UTF8.GetBytes(head + "\n"), .. body];
    }

    [Fact]
    public void A_session_round_trips_exactly()
    {
        var read = Read(Bytes(Sample()));
        Assert.Equal(Id, read.Session.Id);
        Assert.Equal("Hall A — rehearsal", read.Session.Name);
        Assert.Equal(T0.AddMinutes(30), read.Session.EndUtc);
        Assert.Equal(3, read.Measurements.Count);
        Assert.Equal(4.25, read.Measurements[0].RoundTripMs);
        Assert.Null(read.Measurements[1].RoundTripMs); // a failure stays without RTT
        Assert.True(read.Measurements[2].PreRoll);
        Assert.Equal(T0.AddTicks(1), read.Measurements[2].SentUtc); // tick-exact UTC
        Assert.Equal("Restored", Assert.Single(read.Outages).EndKind);
        Assert.Equal(3, Assert.Single(read.Gaps).Items);
        Assert.Equal("measured ICMP echo", Assert.Single(read.Events).Evidence);
    }

    [Fact]
    public void A_recording_session_cannot_be_exported()
    {
        Assert.Throws<PortableSessionException>(() => Bytes(Sample(RecordingSessionState.Recording)));
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("truncated")]
    [InlineData("not-evapulse")]
    [InlineData("future-version")]
    [InlineData("count-mismatch")]
    [InlineData("numeric-outcome")]
    [InlineData("rtt-on-failure")]
    [InlineData("bad-utc")]
    [InlineData("control-chars")]
    [InlineData("duplicate-identity")]
    [InlineData("recording-state")]
    [InlineData("empty")]
    [InlineData("garbage")]
    public void Malformed_files_are_refused_completely(string kind)
    {
        var good = Bytes(Sample());
        byte[] bad = kind switch
        {
            "tampered" => [.. good[..^20], .. Encoding.UTF8.GetBytes(new string('x', 20))],
            "truncated" => good[..^100],
            "not-evapulse" => Forge(good, d => d, m => m.Replace("evapulse-session", "something-else", StringComparison.Ordinal)),
            "future-version" => Forge(good, d => d, m => m.Replace("\"version\":1", "\"version\":2", StringComparison.Ordinal)),
            "count-mismatch" => Forge(good, d => d, m => m.Replace("\"measurements\":3", "\"measurements\":2", StringComparison.Ordinal)),
            "numeric-outcome" => Forge(good, d => d.Replace("\"outcome\":\"Timeout\"", "\"outcome\":\"1\"", StringComparison.Ordinal)),
            "rtt-on-failure" => Forge(good, d => d.Replace("\"outcome\":\"Timeout\"", "\"outcome\":\"Timeout\",\"rttMs\":0", StringComparison.Ordinal)),
            "bad-utc" => Forge(good, d => d.Replace("2026-12-18T16:00:02.0000000Z", "18/12/2026 17:00", StringComparison.Ordinal)),
            "control-chars" => Forge(good, d => d.Replace("Hall A", "Hall\\u0007A", StringComparison.Ordinal)),
            "duplicate-identity" => Forge(good, d => d.Replace("\"sequence\":2", "\"sequence\":1", StringComparison.Ordinal)),
            "recording-state" => Forge(good, d => d.Replace("\"state\":\"Finalized\"", "\"state\":\"Recording\"", StringComparison.Ordinal)),
            "empty" => [],
            _ => Encoding.UTF8.GetBytes("MZ\u0090\u0000 executable-looking garbage\n{}"),
        };
        Assert.Throws<PortableSessionException>(() => Read(bad));
    }

    [Fact]
    public void Size_and_count_limits_are_enforced_before_parsing()
    {
        var good = Bytes(Sample());
        Assert.Throws<PortableSessionException>(() => Read(good, new PortableSessionFile.Limits { MaxBytes = 100 }));
        Assert.Throws<PortableSessionException>(() => Read(good, new PortableSessionFile.Limits { MaxMeasurements = 2 }));
        Assert.Throws<PortableSessionException>(() => Read(good, new PortableSessionFile.Limits { MaxText = 5 }));
    }

    [Fact]
    public void Csv_is_invariant_quoted_and_safe_against_formulas()
    {
        var session = Sample();
        var evil = session.Events[0] with { Text = "=HYPERLINK(\"http://example.invalid\")", Detail = "a,b \"quoted\"\nnext", Probe = "+1", Evidence = "@cmd" };
        using var events = new StringWriter();
        RecordingCsv.WriteEvents(events, [evil]);
        var line = events.ToString().Split("\r\n")[1];
        Assert.Contains("\"'=HYPERLINK(\"\"http://example.invalid\"\")\"", line, StringComparison.Ordinal);
        Assert.Contains("\"a,b \"\"quoted\"\"\nnext\"", line, StringComparison.Ordinal);
        Assert.Contains(",'+1,", line, StringComparison.Ordinal);
        Assert.Contains(",'@cmd,", line, StringComparison.Ordinal);

        using var rows = new StringWriter();
        RecordingCsv.WriteMeasurements(rows, session.Measurements);
        var lines = rows.ToString().Split("\r\n");
        Assert.Equal(RecordingCsv.MeasurementsHeader, lines[0]);
        Assert.StartsWith("2026-12-18T16:00:01.0000000Z,Gateway,192.0.2.1,ICMP,Success,4.25,", lines[1], StringComparison.Ordinal); // "." decimal
        Assert.Contains(",Timeout,,", lines[2], StringComparison.Ordinal); // empty RTT, never 0
        Assert.EndsWith(",true", lines[3], StringComparison.Ordinal);
    }
}
