using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Nib.Core.Writing;

/// <summary>
/// The letter model: three layers of weights that tell which character some strokes are. Trained by tests/Nib.LetterTrainer.
/// The first class stands for "no single character", such as two letters at once or half of one.
/// </summary>
public sealed unsafe class LetterNet
{
    public const string Characters = "\0!\"$%'(),-.0123456789:;<>?@ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz+=/|[]≤≥∈";
    private static readonly Lazy<LetterNet> s_shared = new(Load);
    public static LetterNet Shared => s_shared.Value;

    /// <summary>Each layer: inputs (a multiple of 8), outputs, weights by output, then one bias per output.</summary>
    public sealed class Layer(int inputs, int outputs)
    {
        public readonly int Inputs = inputs, Outputs = outputs;
        public readonly float[] Weights = new float[inputs * outputs], Bias = new float[outputs];
    }

    public readonly Layer[] Layers;
    /// <summary>The width of the last layer before the characters: letters that look alike have similar numbers there.</summary>
    public int Inner => Layers[^1].Inputs;

    public LetterNet(params Layer[] layers) => Layers = layers;

    public static int IndexOf(char c) => Characters.IndexOf(c, 1);

    /// <summary>The logarithm of the probability of every character, and the numbers before the last layer.</summary>
    public void Read(ReadOnlySpan<float> image, Span<float> logs, Span<float> inner)
    {
        Span<float> a = stackalloc float[512], b = stackalloc float[512];
        Dense(Layers[0], image, a, true);
        for (int l = 1; l < Layers.Length - 1; l++)
        {
            Dense(Layers[l], a[..Layers[l].Inputs], b, true);
            var t = a; a = b; b = t;
        }
        a[..Inner].CopyTo(inner);
        Dense(Layers[^1], a[..Inner], logs, false);
        float most = float.MinValue, sum = 0;
        for (int i = 0; i < Characters.Length; i++) most = MathF.Max(most, logs[i]);
        for (int i = 0; i < Characters.Length; i++) sum += MathF.Exp(logs[i] - most);
        float all = most + MathF.Log(sum);
        for (int i = 0; i < Characters.Length; i++) logs[i] -= all;
    }

    private static void Dense(Layer l, ReadOnlySpan<float> x, Span<float> y, bool positive)
    {
        if (x.Length != l.Inputs || y.Length < l.Outputs) throw new ArgumentException("size");
        if (!Native.NibNative.HasDense) { DenseManaged(l.Weights, l.Bias, x, y, positive); return; }
        fixed (float* w = l.Weights, b = l.Bias, px = x, py = y)
            Native.NibNative.nib_dense(w, b, px, l.Inputs, py, l.Outputs, positive ? (byte)1 : (byte)0);
    }

    /// <summary>Eight sums side by side, like the Rust library, so both give exactly the same numbers.</summary>
    internal static void DenseManaged(float[] weights, float[] bias, ReadOnlySpan<float> x, Span<float> y, bool positive)
    {
        int n = x.Length;
        for (int o = 0; o < bias.Length; o++)
        {
            var w = weights.AsSpan(o * n, n);
            var s = System.Runtime.Intrinsics.Vector256<float>.Zero;
            for (int i = 0; i < n; i += 8)
                s += System.Runtime.Intrinsics.Vector256.Create(x.Slice(i, 8)) * System.Runtime.Intrinsics.Vector256.Create((ReadOnlySpan<float>)w.Slice(i, 8));
            float v = bias[o];
            for (int k = 0; k < 8; k++) v += s[k];
            y[o] = positive && !(v > 0) ? 0 : v;
        }
    }

    // ---- the file: one signed byte per weight and a scale per output ----

    private static LetterNet Load()
    {
        using var s = typeof(LetterNet).Assembly.GetManifestResourceStream("letters.bin") ?? throw new FileNotFoundException("letters.bin");
        var data = new byte[s.Length];
        s.ReadExactly(data);
        return Read(data);
    }

    public static LetterNet Read(ReadOnlySpan<byte> d)
    {
        int count = d[0], at = 4;
        var layers = new Layer[count];
        for (int l = 0; l < count; l++)
        {
            var layer = layers[l] = new Layer(BitConverter.ToInt16(d[at..]), BitConverter.ToInt16(d[(at + 2)..]));
            at += 4;
            for (int o = 0; o < layer.Outputs; o++)
            {
                layer.Bias[o] = BitConverter.ToSingle(d[at..]);
                float scale = BitConverter.ToSingle(d[(at + 4)..]);
                at += 8;
                for (int i = 0; i < layer.Inputs; i++) layer.Weights[o * layer.Inputs + i] = (sbyte)d[at++] * scale;
            }
        }
        return new LetterNet(layers);
    }

    public byte[] Write()
    {
        var d = new List<byte> { (byte)Layers.Length, 0, 0, 0 };
        foreach (var l in Layers)
        {
            d.AddRange(BitConverter.GetBytes((short)l.Inputs));
            d.AddRange(BitConverter.GetBytes((short)l.Outputs));
            for (int o = 0; o < l.Outputs; o++)
            {
                var w = l.Weights.AsSpan(o * l.Inputs, l.Inputs);
                float most = 1e-9f;
                foreach (float v in w) most = MathF.Max(most, MathF.Abs(v));
                d.AddRange(BitConverter.GetBytes(l.Bias[o]));
                d.AddRange(BitConverter.GetBytes(most / 127));
                foreach (float v in w) d.Add((byte)(sbyte)MathF.Round(v / most * 127));
            }
        }
        return d.ToArray();
    }
}
