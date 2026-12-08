using System.Buffers.Binary;
using EvaPulse.Core.Dns;

namespace EvaPulse.Core.Tests.Dns;

/// <summary>DNS query encoding and response validation (RFC 1035).</summary>
public class DnsMessageTests
{
    private const ushort Id = 0xBEEF;

    /// <summary>Builds a response to our query: same question, given flags and RCODE.</summary>
    internal static byte[] Response(ushort id, string name, int rcode = 0, bool truncated = false, int answers = 1, ushort type = DnsMessage.TypeA)
    {
        var query = DnsMessage.BuildQuery(id, name, type);
        var response = (byte[])query.Clone();
        response[2] = (byte)(0x80 | 0x01 | (truncated ? 0x02 : 0)); // QR=1, RD=1, TC
        response[3] = (byte)(0x80 | rcode);                          // RA=1, RCODE
        BinaryPrimitives.WriteUInt16BigEndian(response.AsSpan(6), (ushort)answers);
        return response;
    }

    [Fact]
    public void Query_HasTheExpectedWireFormat()
    {
        var query = DnsMessage.BuildQuery(Id, "example.com");

        Assert.Equal(
            new byte[]
            {
                0xBE, 0xEF, 0x01, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, // header: ID, RD, QDCOUNT=1
                7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e',
                3, (byte)'c', (byte)'o', (byte)'m', 0,
                0x00, 0x01, 0x00, 0x01, // QTYPE A, QCLASS IN
            },
            query);
    }

    [Fact]
    public void Query_AcceptsTrailingDotAndInternationalNames()
    {
        Assert.Equal(DnsMessage.BuildQuery(Id, "example.com"), DnsMessage.BuildQuery(Id, "example.com."));

        var idn = DnsMessage.BuildQuery(Id, "bücher.example");
        Assert.Contains((byte)'x', idn); // "xn--bcher-kva": punycode, ASCII only
        Assert.All(idn.Skip(12), b => Assert.True(b < 0x80));
    }

    [Theory]
    [InlineData("")]
    [InlineData("a..b")]
    [InlineData("this-label-is-way-too-long-because-it-has-more-than-sixty-three-characters.com")]
    public void Query_RejectsInvalidNames(string name)
    {
        Assert.ThrowsAny<ArgumentException>(() => DnsMessage.BuildQuery(Id, name));
    }

    [Theory]
    [InlineData(0, "NOERROR")]
    [InlineData(2, "SERVFAIL")]
    [InlineData(3, "NXDOMAIN")]
    [InlineData(5, "REFUSED")]
    public void ValidResponse_ReportsItsRcode(int rcode, string rcodeName)
    {
        var result = DnsMessage.Parse(Response(Id, "example.com", rcode), Id, "example.com");

        Assert.Equal(DnsParseStatus.Valid, result.Status);
        Assert.Equal(rcode, result.ResponseCode);
        Assert.Equal(rcodeName, DnsMessage.RcodeName(rcode));
    }

    [Fact]
    public void Truncation_IsReported()
    {
        var result = DnsMessage.Parse(Response(Id, "example.com", truncated: true), Id, "example.com");

        Assert.Equal(DnsParseStatus.Valid, result.Status);
        Assert.True(result.Truncated);
    }

    [Fact]
    public void WrongTransactionId_IsNotOurAnswer()
    {
        Assert.Equal(DnsParseStatus.IdMismatch, DnsMessage.Parse(Response(0x1234, "example.com"), Id, "example.com").Status);
    }

    [Fact]
    public void DifferentQuestion_IsNotOurAnswer()
    {
        Assert.Equal(DnsParseStatus.QuestionMismatch, DnsMessage.Parse(Response(Id, "example.org"), Id, "example.com").Status);
        Assert.Equal(DnsParseStatus.QuestionMismatch,
            DnsMessage.Parse(Response(Id, "example.com", type: DnsMessage.TypeAaaa), Id, "example.com").Status);
    }

    [Fact]
    public void NameComparison_IgnoresCase()
    {
        Assert.Equal(DnsParseStatus.Valid, DnsMessage.Parse(Response(Id, "ExAmPlE.CoM"), Id, "example.com").Status);
    }

    [Fact]
    public void QueriesAndShortPackets_AreNotResponses()
    {
        Assert.Equal(DnsParseStatus.NotAResponse, DnsMessage.Parse(DnsMessage.BuildQuery(Id, "example.com"), Id, "example.com").Status);
        Assert.Equal(DnsParseStatus.NotAResponse, DnsMessage.Parse(new byte[5], Id, "example.com").Status);
    }

    [Fact]
    public void TruncatedQuestion_IsMalformed()
    {
        var response = Response(Id, "example.com");

        var result = DnsMessage.Parse(response.AsSpan(0, 20), Id, "example.com");

        Assert.Equal(DnsParseStatus.Malformed, result.Status);
    }

    [Fact]
    public void CompressionPointers_AreFollowed_AndLoopsRejected()
    {
        // Question name given as a pointer to a name stored at offset 12 is unusual but legal.
        var message = new List<byte>(Response(Id, "example.com"));
        var name = new byte[] { 7, (byte)'e', (byte)'x', (byte)'a', (byte)'m', (byte)'p', (byte)'l', (byte)'e', 3, (byte)'c', (byte)'o', (byte)'m', 0 };
        var offset = 12;
        Assert.True(DnsMessage.TryReadName(message.ToArray(), ref offset, out var read));
        Assert.Equal("example.com", read);
        Assert.Equal(12 + name.Length, offset);

        var pointerMessage = new byte[] { 3, (byte)'c', (byte)'o', (byte)'m', 0, 0xC0, 0x00 };
        var pointerOffset = 5;
        Assert.True(DnsMessage.TryReadName(pointerMessage, ref pointerOffset, out var viaPointer));
        Assert.Equal("com", viaPointer);
        Assert.Equal(7, pointerOffset);

        var loop = new byte[] { 0xC0, 0x00 };
        var loopOffset = 0;
        Assert.False(DnsMessage.TryReadName(loop, ref loopOffset, out _));
    }

    [Fact]
    public void ErrorWithoutQuestion_IsAccepted_ButNoErrorWithoutQuestionIsNot()
    {
        var refused = new byte[12];
        BinaryPrimitives.WriteUInt16BigEndian(refused, Id);
        refused[2] = 0x81;
        refused[3] = 0x85; // REFUSED, QDCOUNT 0
        var empty = (byte[])refused.Clone();
        empty[3] = 0x80; // NOERROR, QDCOUNT 0

        Assert.Equal(DnsParseStatus.Valid, DnsMessage.Parse(refused, Id, "example.com").Status);
        Assert.Equal(DnsParseStatus.Malformed, DnsMessage.Parse(empty, Id, "example.com").Status);
    }
}
