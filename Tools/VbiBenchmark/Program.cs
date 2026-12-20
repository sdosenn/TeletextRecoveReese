using System.Diagnostics;
using TeletextRecoveReese.Core;

// Measures how well a decoding method reads a raw VBI capture.
//
//   VbiBenchmark decode <capture.vbi> [options] [--out decoded.t42]
//   VbiBenchmark compare <a.t42> <b.t42>
//
// Decode options (defaults match a VGB100 capture): --rate 27000000 --samples 1440
// --field-lines 18 --line-start 0 --line-end 60 --uint16 --format vhscomposite
// --method pattern|mlse --frames N
// For an Oxide RF / vhs-decode VBI-only TBC: --rate 17730000 --samples 1135
// --field-lines 16 --line-start 160 --line-end 190 --uint16
//
// Both decoders only ever emit valid Hamming 8/4 codewords and odd-parity bytes,
// so parity cannot show their errors. Teletext repeats every page, though: the
// quality measure is how often a decoded row byte differs from the most common
// value of that byte over every copy of the same row of the same subpage. Rows
// whose page address was misread land in rarely seen subpages and are counted
// as unplaced. compare builds that consensus from both outputs together.

if (args.Length >= 3 && args[0] == "compare")
{
    byte[] a = File.ReadAllBytes(args[1]), b = File.ReadAllBytes(args[2]);
    var consensus = new Consensus();
    consensus.Add(a);
    consensus.Add(b);
    consensus.Report("A", a);
    consensus.Report("B", b);
    return 0;
}
if (args.Length < 2 || args[0] != "decode")
{
    Console.Error.WriteLine("usage: VbiBenchmark decode <capture.vbi> [options] | compare <a.t42> <b.t42>");
    return 2;
}

string capturePath = args[1];
double rate = 27_000_000;
int samples = 1440, fieldLines = 18, lineStart = 0, lineEnd = 60;
long frames = 0;
bool uint16 = false;
VbiTapeFormat format = VbiTapeFormat.VhsComposite;
VbiDecodingMethod method = VbiDecodingMethod.PatternMatching;
string? outputPath = null;
for (int i = 2; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--rate": rate = double.Parse(args[++i]); break;
        case "--samples": samples = int.Parse(args[++i]); break;
        case "--field-lines": fieldLines = int.Parse(args[++i]); break;
        case "--line-start": lineStart = int.Parse(args[++i]); break;
        case "--line-end": lineEnd = int.Parse(args[++i]); break;
        case "--uint16": uint16 = true; break;
        case "--format": format = Enum.Parse<VbiTapeFormat>(args[++i], ignoreCase: true); break;
        case "--method":
            method = args[++i] == "mlse" ? VbiDecodingMethod.Mlse : VbiDecodingMethod.PatternMatching;
            break;
        case "--frames": frames = long.Parse(args[++i]); break;
        case "--out": outputPath = args[++i]; break;
        default: Console.Error.WriteLine($"unknown option {args[i]}"); return 2;
    }
}

var options = new VbiCaptureOptions(
    "benchmark", rate, samples, lineStart, lineEnd, uint16, fieldLines, 0, fieldLines,
    KeepEmptyPackets: true, TapeFormat: format, DecodingMethod: method);

Stream input = File.OpenRead(capturePath);
if (frames > 0)
{
    long bytes = frames * 2 * fieldLines * samples * (uint16 ? 2 : 1);
    var limited = new MemoryStream();
    input.CopyTo(limited);
    limited.SetLength(Math.Min(bytes, limited.Length));
    input.Dispose();
    limited.Position = 0;
    input = limited;
}

var output = new MemoryStream();
var clock = Stopwatch.StartNew();
VbiDeconvolutionResult result;
using (input)
    result = await VbiDeconvolutionEngine.DeconvolveAsync(input, output, options, null, null, CancellationToken.None);
clock.Stop();

Console.WriteLine($"{Path.GetFileName(capturePath)} · {method} · {(method == VbiDecodingMethod.Mlse ? "" : format + " · ")}{result.OpenClDevice}");
Console.WriteLine($"{result.ProcessedLines:N0} lines in {clock.Elapsed.TotalSeconds:0.0} s "
    + $"({result.ProcessedLines / clock.Elapsed.TotalSeconds:N0} lines/s), "
    + $"{result.TeletextLines:N0} with a clock run-in, {result.PacketsWritten:N0} packets");
byte[] decoded = output.ToArray();
var own = new Consensus();
own.Add(decoded);
own.Report("result", decoded);
if (outputPath is not null) File.WriteAllBytes(outputPath, decoded);
return 0;

public enum PacketKind { Empty, BadAddress, Header, Row, Other }

/// <summary>Most common value of every byte of every row, per subpage.</summary>
public sealed class Consensus
{
    private const int MinimumCopies = 3;
    private readonly Dictionary<(int Magazine, int Page, int Subcode, int Row), int[][]> _counts = new();

    public static IEnumerable<((int Magazine, int Page, int Subcode, int Row) Key, byte[] Packet, PacketKind Kind)> Rows(byte[] t42)
    {
        // Rows belong to the last header of their magazine (serial and parallel mode alike).
        var current = new (int Page, int Subcode)?[9];
        for (int offset = 0; offset + 42 <= t42.Length; offset += 42)
        {
            byte[] packet = t42[offset..(offset + 42)];
            if (!packet.AsSpan().ContainsAnyExcept((byte)0)) continue;
            var low = Hamming.Decode84(packet[0]);
            var high = Hamming.Decode84(packet[1]);
            if (low.UncorrectableError || high.UncorrectableError)
            {
                yield return (default, packet, PacketKind.BadAddress);
                continue;
            }
            int address = low.Value | (high.Value << 4);
            int magazine = (address & 7) == 0 ? 8 : address & 7;
            int row = address >> 3;
            if (row == 0)
            {
                int units = Hamming.Decode84(packet[2]).Value, tens = Hamming.Decode84(packet[3]).Value;
                int subcode = Hamming.Decode84(packet[4]).Value
                    | (Hamming.Decode84(packet[5]).Value & 7) << 4
                    | Hamming.Decode84(packet[6]).Value << 8
                    | (Hamming.Decode84(packet[7]).Value & 3) << 12;
                current[magazine] = ((tens << 4) | units, subcode);
                yield return ((magazine, (tens << 4) | units, subcode, 0), packet, PacketKind.Header);
                continue;
            }
            if (row > 24 || current[magazine] is not { } page)
            {
                yield return (default, packet, PacketKind.Other);
                continue;
            }
            yield return ((magazine, page.Page, page.Subcode, row), packet, PacketKind.Row);
        }
    }

    public void Add(byte[] t42)
    {
        foreach (var (key, packet, kind) in Rows(t42))
        {
            if (kind is not (PacketKind.Row or PacketKind.Header)) continue;
            if (!_counts.TryGetValue(key, out int[][]? counts))
                _counts[key] = counts = Enumerable.Range(0, 42).Select(_ => new int[128]).ToArray();
            for (int i = 0; i < 42; i++) counts[i][packet[i] & 0x7F]++;
        }
    }

    public void Report(string name, byte[] t42)
    {
        long packets = 0, badAddress = 0, other = 0, placed = 0, unplaced = 0, cleanRows = 0, bytes = 0, wrongBytes = 0;
        foreach (var (key, packet, kind) in Rows(t42))
        {
            packets++;
            if (kind == PacketKind.BadAddress) { badAddress++; continue; }
            if (kind == PacketKind.Other) { other++; continue; }
            int[][] counts = _counts[key];
            if (counts[0].Sum() < MinimumCopies) { unplaced++; continue; }
            placed++;
            // A header's clock changes every second, so only its page number area counts.
            int first = 2, last = kind == PacketKind.Header ? 10 : 42;
            int wrong = 0;
            for (int i = first; i < last; i++)
            {
                int[] values = counts[i];
                int majority = Array.IndexOf(values, values.Max());
                if ((packet[i] & 0x7F) != majority) wrong++;
            }
            bytes += last - first;
            wrongBytes += wrong;
            if (wrong == 0) cleanRows++;
        }
        Console.WriteLine($"{name}: {packets:N0} packets · unreadable address {badAddress:N0} · X/25-31 or before a header {other:N0}");
        Console.WriteLine($"  placed rows {placed:N0}, agreeing fully {cleanRows:N0} ({100.0 * cleanRows / Math.Max(placed, 1):0.00}%), "
            + $"bytes off the consensus {wrongBytes:N0} of {bytes:N0} ({100.0 * wrongBytes / Math.Max(bytes, 1):0.000}%) · "
            + $"unplaced (rare subpage, likely misread address) {unplaced:N0}");
    }
}
