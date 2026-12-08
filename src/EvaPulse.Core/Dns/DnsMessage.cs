using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace EvaPulse.Core.Dns;

/// <summary>What a received datagram turned out to be.</summary>
public enum DnsParseStatus
{
    /// <summary>A valid answer to our query (any RCODE).</summary>
    Valid,

    /// <summary>Too short, or a query rather than a response. Ignore it and keep waiting.</summary>
    NotAResponse,

    /// <summary>Transaction ID differs: not an answer to our query (late, stray or spoofed). Ignore it.</summary>
    IdMismatch,

    /// <summary>Same ID but a different question: not an answer to our query. Ignore it.</summary>
    QuestionMismatch,

    /// <summary>Our ID and question, but the rest cannot be parsed: the server answered badly.</summary>
    Malformed,
}

/// <summary>Result of parsing a DNS response.</summary>
/// <param name="Status">Whether this is a valid answer to our query.</param>
/// <param name="ResponseCode">RCODE (0 NOERROR, 2 SERVFAIL, 3 NXDOMAIN, 5 REFUSED...), when the header was readable.</param>
/// <param name="Truncated">TC bit: the answer did not fit in UDP; retry over TCP.</param>
/// <param name="AnswerCount">Number of answer records announced.</param>
public readonly record struct DnsParseResult(DnsParseStatus Status, int? ResponseCode, bool Truncated, int AnswerCount);

/// <summary>
/// Minimal DNS message codec (RFC 1035): builds one standard query and validates the response's
/// identity and structure. No dependency, no I/O — fully unit-testable.
/// </summary>
public static class DnsMessage
{
    public const ushort TypeA = 1;
    public const ushort TypeAaaa = 28;
    public const ushort ClassIn = 1;
    public const int HeaderLength = 12;

    public const int RcodeNoError = 0;
    public const int RcodeServerFailure = 2;
    public const int RcodeNameError = 3;
    public const int RcodeRefused = 5;

    private static readonly IdnMapping Idn = new();

    /// <summary>
    /// Builds a standard recursive query (RD = 1) for <paramref name="name"/>.
    /// International names are converted to their ASCII (punycode) form.
    /// </summary>
    public static byte[] BuildQuery(ushort id, string name, ushort type = TypeA)
    {
        var labels = ToLabels(name);
        var length = HeaderLength + labels.Sum(l => l.Length + 1) + 1 + 4;
        var buffer = new byte[length];

        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(0), id);
        buffer[2] = 0x01; // QR=0, OPCODE=0 (query), AA=0, TC=0, RD=1
        buffer[3] = 0x00; // RA=0, Z=0, RCODE=0
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(4), 1); // QDCOUNT

        var offset = HeaderLength;
        foreach (var label in labels)
        {
            buffer[offset++] = (byte)label.Length;
            label.CopyTo(buffer, offset);
            offset += label.Length;
        }

        buffer[offset++] = 0; // root
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset), type);
        BinaryPrimitives.WriteUInt16BigEndian(buffer.AsSpan(offset + 2), ClassIn);
        return buffer;
    }

    /// <summary>
    /// Validates that <paramref name="response"/> answers our query (same ID, QR = 1, standard opcode,
    /// same question) and extracts RCODE, truncation and answer count.
    /// </summary>
    public static DnsParseResult Parse(ReadOnlySpan<byte> response, ushort expectedId, string expectedName, ushort expectedType = TypeA)
    {
        if (response.Length < HeaderLength)
        {
            return new(DnsParseStatus.NotAResponse, null, false, 0);
        }

        var id = BinaryPrimitives.ReadUInt16BigEndian(response);
        var flags = BinaryPrimitives.ReadUInt16BigEndian(response[2..]);
        var isResponse = (flags & 0x8000) != 0;
        var opcode = (flags >> 11) & 0xF;
        var truncated = (flags & 0x0200) != 0;
        var rcode = flags & 0xF;
        var questions = BinaryPrimitives.ReadUInt16BigEndian(response[4..]);
        var answers = BinaryPrimitives.ReadUInt16BigEndian(response[6..]);

        if (!isResponse)
        {
            return new(DnsParseStatus.NotAResponse, null, false, 0);
        }

        if (id != expectedId)
        {
            return new(DnsParseStatus.IdMismatch, null, false, 0);
        }

        if (opcode != 0)
        {
            return new(DnsParseStatus.Malformed, rcode, truncated, answers);
        }

        if (questions == 0)
        {
            // Some servers omit the question in error answers (e.g. FORMERR / some REFUSED).
            // The ID matched; accept the RCODE but only when it is an error.
            return rcode != RcodeNoError
                ? new(DnsParseStatus.Valid, rcode, truncated, answers)
                : new(DnsParseStatus.Malformed, rcode, truncated, answers);
        }

        var offset = HeaderLength;
        if (!TryReadName(response, ref offset, out var name)
            || offset + 4 > response.Length)
        {
            return new(DnsParseStatus.Malformed, rcode, truncated, answers);
        }

        var qtype = BinaryPrimitives.ReadUInt16BigEndian(response[offset..]);
        var qclass = BinaryPrimitives.ReadUInt16BigEndian(response[(offset + 2)..]);
        var expected = string.Join('.', ToLabels(expectedName).Select(l => Encoding.ASCII.GetString(l)));

        if (!string.Equals(name, expected, StringComparison.OrdinalIgnoreCase) || qtype != expectedType || qclass != ClassIn)
        {
            return new(DnsParseStatus.QuestionMismatch, null, false, 0);
        }

        return new(DnsParseStatus.Valid, rcode, truncated, answers);
    }

    /// <summary>Reads a (possibly compressed) domain name. Returns false on any structural problem.</summary>
    internal static bool TryReadName(ReadOnlySpan<byte> message, ref int offset, out string name)
    {
        var labels = new List<string>();
        var position = offset;
        var jumped = false;
        var jumps = 0;
        var totalLength = 0;
        name = string.Empty;

        while (true)
        {
            if (position >= message.Length)
            {
                return false;
            }

            var length = message[position];
            if ((length & 0xC0) == 0xC0)
            {
                // Compression pointer.
                if (position + 1 >= message.Length || ++jumps > 16)
                {
                    return false; // truncated pointer or loop
                }

                var target = ((length & 0x3F) << 8) | message[position + 1];
                if (!jumped)
                {
                    offset = position + 2;
                    jumped = true;
                }

                if (target >= message.Length)
                {
                    return false;
                }

                position = target;
                continue;
            }

            if ((length & 0xC0) != 0)
            {
                return false; // reserved label types
            }

            position++;
            if (length == 0)
            {
                break;
            }

            if (position + length > message.Length)
            {
                return false;
            }

            totalLength += length + 1;
            if (totalLength > 255)
            {
                return false;
            }

            labels.Add(Encoding.ASCII.GetString(message.Slice(position, length)));
            position += length;
        }

        if (!jumped)
        {
            offset = position;
        }

        name = string.Join('.', labels);
        return true;
    }

    /// <summary>Validates and splits a host name into ASCII labels.</summary>
    internal static List<byte[]> ToLabels(string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        var trimmed = name.Trim().TrimEnd('.');
        string ascii;
        try
        {
            ascii = Idn.GetAscii(trimmed);
        }
        catch (ArgumentException ex)
        {
            throw new ArgumentException($"'{name}' is not a valid host name.", nameof(name), ex);
        }

        if (ascii.Length is 0 or > 253)
        {
            throw new ArgumentException($"'{name}' is not a valid host name length.", nameof(name));
        }

        var labels = new List<byte[]>();
        foreach (var label in ascii.Split('.'))
        {
            if (label.Length is 0 or > 63)
            {
                throw new ArgumentException($"'{name}' has an empty or too long label.", nameof(name));
            }

            labels.Add(Encoding.ASCII.GetBytes(label));
        }

        return labels;
    }

    /// <summary>RCODE meaning for logs and UI.</summary>
    public static string RcodeName(int rcode) => rcode switch
    {
        0 => "NOERROR",
        1 => "FORMERR",
        2 => "SERVFAIL",
        3 => "NXDOMAIN",
        4 => "NOTIMP",
        5 => "REFUSED",
        _ => "RCODE " + rcode.ToString(CultureInfo.InvariantCulture),
    };
}
