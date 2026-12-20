using System.Numerics;

namespace TeletextRecoveReese.Core;

/// <summary>
/// Maximum-likelihood sequence estimation of one Teletext packet. A worn tape
/// smears every bit into its neighbours; instead of looking each bit up alone,
/// the line's own channel is estimated as a model (every sample is a black level
/// plus weights of the bit, its neighbours and their products), and the Viterbi
/// algorithm finds the bit sequence that model explains best.
/// The model is first fitted to the clock run-in and framing code, which are
/// known, then fitted again to the whole decided packet. Bytes protected by
/// Hamming 8/4 or odd parity are finally decided among valid values only.
/// </summary>
public static class MlseTeletextDecoder
{
    public const int SamplesPerBit = 8;
    public const int PacketBits = 16 + 8 + 42 * 8;
    /// <summary>Waveform samples the decoder reads, from the start of the clock run-in.</summary>
    public const int WaveformLength = PacketBits * SamplesPerBit;

    // The model covers each bit with the Before bits sent ahead of it and the
    // After bits sent behind it. Wider windows measured worse on worn VHS: a
    // single line has too few bits to fit the extra weights.
    private const int Before = 2;
    private const int After = 1;
    private const int Window = Before + 1 + After;
    private const int Patterns = 1 << Window;
    private const int States = 1 << (Window - 1);
    // A constant, one weight per bit, and the product of each neighbouring pair,
    // for a tape that does not rise and fall alike.
    private const int Features = 1 + Window + (Window - 1);
    private const int KnownBits = 24;
    private const int Refits = 4;
    // Ridge weight keeping a fit near the previous one where the known bits
    // alone cannot separate the neighbour weights (the clock run-in alternates).
    private const double Regularization = 4.0;
    // Points read in each bit, out of its eight resampled samples.
    private static readonly int[] Phases = [1, 3, 5, 7];
    private static readonly byte[] KnownPrefix = [0x55, 0x55, 0x27];
    private static readonly byte[] HammingCodewords =
        Enumerable.Range(0, 16).Select(Hamming.Encode84).ToArray();
    private static readonly byte[] ParityBytes =
        Enumerable.Range(0, 256).Where(value => BitOperations.PopCount((uint)value) % 2 == 1)
            .Select(value => (byte)value).ToArray();

    private enum ByteCode { None, Hamming, Parity }

    /// <summary>
    /// Decodes the 42 packet bytes after the framing code. waveform holds eight
    /// samples per bit from the first clock run-in bit; NaN marks samples that
    /// were not captured.
    /// </summary>
    public static byte[] Decode(ReadOnlySpan<float> waveform)
    {
        if (waveform.Length < WaveformLength) throw new ArgumentException("The waveform is too short.", nameof(waveform));
        var observations = new float[PacketBits, Phases.Length];
        for (int bit = 0; bit < PacketBits; bit++)
            for (int phase = 0; phase < Phases.Length; phase++)
                observations[bit, phase] = waveform[bit * SamplesPerBit + Phases[phase]];

        var bits = new byte[PacketBits];
        for (int bit = 0; bit < KnownBits; bit++)
            bits[bit] = (byte)((KnownPrefix[bit / 8] >> (bit % 8)) & 1);

        double[,] model = InitialModel(observations, bits);
        model = Fit(observations, bits, KnownBits, model);
        double[,] expected = Expected(model);
        for (int refit = 0; refit <= Refits; refit++)
        {
            Viterbi(observations, expected, bits);
            if (refit == Refits) break;
            model = Fit(observations, bits, PacketBits, model);
            expected = Expected(model);
        }

        var packet = new byte[42];
        for (int index = 0; index < packet.Length; index++) packet[index] = ReadByte(bits, index);
        RedecideCodedBytes(observations, expected, bits, packet);
        return packet;
    }

    /// <summary>The model's inputs for a window of bits.</summary>
    private static void FeaturesOf(int pattern, Span<double> features)
    {
        features[0] = 1;
        for (int offset = 0; offset < Window; offset++) features[1 + offset] = (pattern >> offset) & 1;
        for (int offset = 0; offset + 1 < Window; offset++)
            features[1 + Window + offset] = (pattern >> offset) & (pattern >> (offset + 1)) & 1;
    }

    private static byte ReadByte(byte[] bits, int index)
    {
        int value = 0;
        for (int bit = 0; bit < 8; bit++) value |= bits[KnownBits + index * 8 + bit] << bit;
        return (byte)value;
    }

    private static void WriteByte(byte[] bits, int index, byte value)
    {
        for (int bit = 0; bit < 8; bit++) bits[KnownBits + index * 8 + bit] = (byte)((value >> bit) & 1);
    }

    private static int Bit(byte[] bits, int index) => index >= 0 && index < PacketBits ? bits[index] : 0;

    private static int WindowPattern(byte[] bits, int bit)
    {
        int pattern = 0;
        for (int offset = 0; offset < Window; offset++) pattern |= Bit(bits, bit - Before + offset) << offset;
        return pattern;
    }

    /// <summary>Starting point: black and peak levels of the clock run-in, no smearing.</summary>
    private static double[,] InitialModel(float[,] observations, byte[] bits)
    {
        double low = 0, high = 0;
        int lows = 0, highs = 0;
        for (int bit = 0; bit < KnownBits; bit++)
            for (int phase = 0; phase < Phases.Length; phase++)
            {
                float value = observations[bit, phase];
                if (float.IsNaN(value)) continue;
                if (bits[bit] == 1) { high += value; highs++; }
                else { low += value; lows++; }
            }
        low = lows > 0 ? low / lows : 0;
        high = highs > 0 ? high / highs : low + 1;
        var model = new double[Phases.Length, Features];
        for (int phase = 0; phase < Phases.Length; phase++)
        {
            model[phase, 0] = low;
            model[phase, 1 + Before] = high - low;
        }
        return model;
    }

    /// <summary>
    /// Least squares fit per phase of the black level and the Window bit weights,
    /// over the bits whose whole window is decided, pulled towards the prior.
    /// </summary>
    private static double[,] Fit(float[,] observations, byte[] bits, int decidedBits, double[,] prior)
    {
        const int unknowns = Features;
        var model = new double[Phases.Length, unknowns];
        Span<double> row = stackalloc double[unknowns];
        for (int phase = 0; phase < Phases.Length; phase++)
        {
            var normal = new double[unknowns, unknowns + 1];
            for (int bit = 0; bit + After < decidedBits; bit++)
            {
                float value = observations[bit, phase];
                if (float.IsNaN(value)) continue;
                FeaturesOf(WindowPattern(bits, bit), row);
                for (int i = 0; i < unknowns; i++)
                {
                    for (int j = 0; j < unknowns; j++) normal[i, j] += row[i] * row[j];
                    normal[i, unknowns] += row[i] * value;
                }
            }
            for (int i = 0; i < unknowns; i++)
            {
                normal[i, i] += Regularization;
                normal[i, unknowns] += Regularization * prior[phase, i];
            }
            double[] solution = Solve(normal, unknowns);
            for (int i = 0; i < unknowns; i++) model[phase, i] = solution[i];
        }
        return model;
    }

    private static double[] Solve(double[,] augmented, int size)
    {
        for (int column = 0; column < size; column++)
        {
            int pivot = column;
            for (int r = column + 1; r < size; r++)
                if (Math.Abs(augmented[r, column]) > Math.Abs(augmented[pivot, column])) pivot = r;
            if (pivot != column)
                for (int c = column; c <= size; c++)
                    (augmented[column, c], augmented[pivot, c]) = (augmented[pivot, c], augmented[column, c]);
            double diagonal = augmented[column, column];
            for (int r = column + 1; r < size; r++)
            {
                double factor = augmented[r, column] / diagonal;
                if (factor == 0) continue;
                for (int c = column; c <= size; c++) augmented[r, c] -= factor * augmented[column, c];
            }
        }
        var solution = new double[size];
        for (int r = size - 1; r >= 0; r--)
        {
            double sum = augmented[r, size];
            for (int c = r + 1; c < size; c++) sum -= augmented[r, c] * solution[c];
            solution[r] = sum / augmented[r, r];
        }
        return solution;
    }

    /// <summary>The value the model expects at each phase for every window of bits.</summary>
    private static double[,] Expected(double[,] model)
    {
        var expected = new double[Patterns, Phases.Length];
        Span<double> features = stackalloc double[Features];
        for (int pattern = 0; pattern < Patterns; pattern++)
        {
            FeaturesOf(pattern, features);
            for (int phase = 0; phase < Phases.Length; phase++)
            {
                double value = 0;
                for (int i = 0; i < Features; i++) value += model[phase, i] * features[i];
                expected[pattern, phase] = value;
            }
        }
        return expected;
    }

    private static double Cost(float[,] observations, double[,] expected, int bit, int pattern)
    {
        double cost = 0;
        for (int phase = 0; phase < Phases.Length; phase++)
        {
            float value = observations[bit, phase];
            if (float.IsNaN(value)) continue;
            double difference = value - expected[pattern, phase];
            cost += difference * difference;
        }
        return cost;
    }

    /// <summary>
    /// Decides the unknown bits. Step t adds bit t; the state is the last
    /// Window - 1 bits, so the step completes the window of bit t - After.
    /// </summary>
    private static void Viterbi(float[,] observations, double[,] expected, byte[] bits)
    {
        int steps = PacketBits + After;
        var metric = new double[States];
        var next = new double[States];
        var dropped = new byte[steps, States];
        Array.Fill(metric, double.PositiveInfinity);
        metric[0] = 0; // the line is blank before the clock run-in
        for (int step = 0; step < steps; step++)
        {
            Array.Fill(next, double.PositiveInfinity);
            int observed = step - After;
            int forced = step < KnownBits ? bits[step] : step >= PacketBits ? 0 : -1;
            for (int state = 0; state < States; state++)
            {
                if (double.IsPositiveInfinity(metric[state])) continue;
                for (int bit = 0; bit <= 1; bit++)
                {
                    if (forced >= 0 && bit != forced) continue;
                    int pattern = state | (bit << (Window - 1));
                    double cost = metric[state]
                        + (observed >= 0 ? Cost(observations, expected, observed, pattern) : 0);
                    int target = pattern >> 1;
                    if (cost < next[target])
                    {
                        next[target] = cost;
                        dropped[step, target] = (byte)(pattern & 1);
                    }
                }
            }
            (metric, next) = (next, metric);
        }

        int best = 0;
        for (int state = 1; state < States; state++) if (metric[state] < metric[best]) best = state;
        for (int step = steps - 1; step >= 0; step--)
        {
            if (step < PacketBits) bits[step] = (byte)((best >> (Window - 2)) & 1);
            best = ((best << 1) | dropped[step, best]) & (States - 1);
        }
    }

    private static ByteCode[] CodesFor(byte[] packet)
    {
        var codes = new ByteCode[42];
        codes[0] = codes[1] = ByteCode.Hamming;
        var low = Hamming.Decode84(packet[0]);
        var high = Hamming.Decode84(packet[1]);
        int address = low.Value | (high.Value << 4);
        int magazine = address & 7, row = address >> 3;
        int designation = Hamming.Decode84(packet[2]).Value;
        if (row == 0)
        {
            for (int i = 2; i < 10; i++) codes[i] = ByteCode.Hamming;
            for (int i = 10; i < 42; i++) codes[i] = ByteCode.Parity;
        }
        else if (row <= 25)
        {
            for (int i = 2; i < 42; i++) codes[i] = ByteCode.Parity;
        }
        else if (row == 27 && designation < 4)
        {
            for (int i = 2; i < 40; i++) codes[i] = ByteCode.Hamming;
        }
        else if (row == 30 && magazine == 0)
        {
            for (int i = 2; i < 9; i++) codes[i] = ByteCode.Hamming;
            if (designation is 2 or 3) for (int i = 9; i < 22; i++) codes[i] = ByteCode.Hamming;
            for (int i = 22; i < 42; i++) codes[i] = ByteCode.Parity;
        }
        else
        {
            // X/26, X/28, X/29, X/27/4+ and the rest carry Hamming 24/18
            // triplets, left as the sequence decision read them.
            codes[2] = ByteCode.Hamming;
        }
        return codes;
    }

    /// <summary>
    /// Replaces each coded byte with the valid value whose bits the model
    /// explains best, with the neighbouring decided bits kept. The address bytes
    /// go first, since they say which bytes carry which code.
    /// </summary>
    private static void RedecideCodedBytes(float[,] observations, double[,] expected, byte[] bits, byte[] packet)
    {
        Redecide(0, ByteCode.Hamming);
        Redecide(1, ByteCode.Hamming);
        Redecide(2, ByteCode.Hamming);
        ByteCode[] codes = CodesFor(packet);
        // Byte 2 was re-read as Hamming only to know the packet type; a row
        // packet carries a parity character there, re-read again here.
        for (int index = 2; index < packet.Length; index++)
            if (codes[index] != ByteCode.None) Redecide(index, codes[index]);

        void Redecide(int index, ByteCode code)
        {
            byte[] candidates = code == ByteCode.Hamming ? HammingCodewords : ParityBytes;
            int first = KnownBits + index * 8 - After;
            int last = KnownBits + index * 8 + 7 + Before;
            byte best = packet[index];
            double bestCost = double.PositiveInfinity;
            foreach (byte candidate in candidates)
            {
                WriteByte(bits, index, candidate);
                double cost = 0;
                for (int bit = Math.Max(first, 0); bit <= last && bit < PacketBits; bit++)
                    cost += Cost(observations, expected, bit, WindowPattern(bits, bit));
                if (cost < bestCost) { bestCost = cost; best = candidate; }
            }
            WriteByte(bits, index, best);
            packet[index] = best;
        }
    }
}
