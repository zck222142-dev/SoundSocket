using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;

namespace SoundSocket.Dsp;

/// <summary>
/// Our own small player for noise-removal AI models saved as ONNX files (the common format that
/// PyTorch and others export). It understands the simple "one frame in, one frame of gains out"
/// kind of model: dense layers, GRU memory layers and the usual activations. That covers Microsoft's
/// NSNet2 and is what our own Socket.AI model will be built from too.
/// </summary>
public sealed class MaskNet
{
    private readonly List<Layer> _layers;

    public int InputSize { get; }
    public int OutputSize { get; }
    /// <summary>Numbers in the model (for "how big is it").</summary>
    public long Parameters { get; }

    private MaskNet(List<Layer> layers, int inputSize)
    {
        _layers = layers;
        InputSize = inputSize;
        int size = inputSize;
        foreach (var l in layers) size = l.OutSize(size);
        OutputSize = size;
        Parameters = layers.Sum(l => l.Parameters);
    }

    /// <summary>The memory a model keeps between frames (one per pedal, so pedals don't mix up voices).</summary>
    public sealed class State
    {
        internal readonly float[][] Hidden;
        internal readonly float[][] Scratch; // per-layer working space (GRU gates), so pedals never share it
        internal readonly float[] A, B;
        internal State(MaskNet net)
        {
            Hidden = net._layers.Select(l => l is Gru g ? new float[g.H] : []).ToArray();
            Scratch = net._layers.Select(l => l is Gru g ? new float[6 * g.H] : []).ToArray();
            int max = Math.Max(net.InputSize, net._layers.Max(l => l.Width));
            A = new float[max]; B = new float[max];
        }
        public void Reset() { foreach (var h in Hidden) Array.Clear(h); }
    }

    public State CreateState() => new(this);

    /// <summary>One frame through the model. <paramref name="output"/> gets <see cref="OutputSize"/> values.</summary>
    public void Run(State st, ReadOnlySpan<float> input, Span<float> output)
    {
        var cur = st.A; var next = st.B;
        input.CopyTo(cur);
        int size = InputSize;
        for (int i = 0; i < _layers.Count; i++)
        {
            var l = _layers[i];
            if (l is Activation or Clip) { l.Run(cur.AsSpan(0, size), cur, null, null); continue; } // in place
            l.Run(cur.AsSpan(0, size), next, st.Hidden[i], st.Scratch[i]);
            size = l.OutSize(size);
            (cur, next) = (next, cur);
        }
        cur.AsSpan(0, size).CopyTo(output);
    }

    // ---------------- layers ----------------

    private abstract class Layer
    {
        public virtual int OutSize(int inSize) => inSize;
        public virtual int Width => 0;
        public virtual long Parameters => 0;
        public abstract void Run(ReadOnlySpan<float> x, float[] y, float[]? hidden, float[]? scratch);
    }

    /// <summary>y = W·x + b. Weights stored one output row after another, so each output is one dot product.</summary>
    private sealed class Dense(float[] rows, float[] bias, int inSize) : Layer
    {
        public readonly int In = inSize, Out = bias.Length;
        public override int OutSize(int inSize) => Out;
        public override int Width => Out;
        public override long Parameters => rows.Length + bias.Length;
        public override void Run(ReadOnlySpan<float> x, float[] y, float[]? hidden, float[]? scratch)
        {
            var w = rows.AsSpan();
            for (int o = 0; o < Out; o++) y[o] = Dot(w.Slice(o * In, In), x) + bias[o];
        }
    }

    /// <summary>
    /// A GRU memory layer (ONNX gate order: update z, reset r, new h), with "linear before reset".
    /// h' = (1 - z) * n + z * h
    /// </summary>
    private sealed class Gru(float[] w, float[] r, float[] wb, float[] rb, int inSize, int h, bool linearBeforeReset) : Layer
    {
        public readonly int H = h;
        public override int OutSize(int inSize) => H;
        public override int Width => 3 * H;
        public override long Parameters => w.Length + r.Length + wb.Length + rb.Length;
        public override void Run(ReadOnlySpan<float> x, float[] y, float[]? hidden, float[]? scratch)
        {
            var hs = hidden!;
            var _gx = scratch.AsSpan(0, 3 * H); var _gh = scratch.AsSpan(3 * H, 3 * H);
            var ws = w.AsSpan(); var rs = r.AsSpan();
            for (int g = 0; g < 3 * H; g++)
            {
                _gx[g] = Dot(ws.Slice(g * inSize, inSize), x) + wb[g];
                _gh[g] = Dot(rs.Slice(g * H, H), hs) + rb[g];
            }
            if (!linearBeforeReset) throw new NotSupportedException("GRU without linear_before_reset");
            for (int i = 0; i < H; i++)
            {
                float z = Sigmoid(_gx[i] + _gh[i]);
                float rr = Sigmoid(_gx[H + i] + _gh[H + i]);
                float n = MathF.Tanh(_gx[2 * H + i] + rr * _gh[2 * H + i]);
                y[i] = (1 - z) * n + z * hs[i];
            }
            Array.Copy(y, hs, H);
        }
    }

    private sealed class Activation(string kind) : Layer
    {
        public readonly string Kind = kind;
        public override void Run(ReadOnlySpan<float> x, float[] y, float[]? hidden, float[]? scratch)
        {
            int n = x.Length;
            switch (Kind)
            {
                case "Relu": for (int i = 0; i < n; i++) if (y[i] < 0) y[i] = 0; break;
                case "Sigmoid": for (int i = 0; i < n; i++) y[i] = Sigmoid(y[i]); break;
                case "Tanh": for (int i = 0; i < n; i++) y[i] = MathF.Tanh(y[i]); break;
            }
        }
    }

    private sealed class Clip(float min, float max) : Layer
    {
        public override void Run(ReadOnlySpan<float> x, float[] y, float[]? hidden, float[]? scratch)
        {
            for (int i = 0; i < x.Length; i++) y[i] = Math.Clamp(y[i], min, max);
        }
    }

    private static float Sigmoid(float v) => 1f / (1f + MathF.Exp(-v));

    /// <summary>Dot product using the CPU's wide (SIMD) maths.</summary>
    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        int n = a.Length, i = 0;
        float sum = 0;
        if (Vector.IsHardwareAccelerated && n >= Vector<float>.Count * 2)
        {
            var va = MemoryMarshal.Cast<float, Vector<float>>(a);
            var vb = MemoryMarshal.Cast<float, Vector<float>>(b[..n]);
            Vector<float> s0 = Vector<float>.Zero, s1 = Vector<float>.Zero;
            int k = 0;
            for (; k + 1 < va.Length; k += 2) { s0 += va[k] * vb[k]; s1 += va[k + 1] * vb[k + 1]; }
            if (k < va.Length) s0 += va[k] * vb[k];
            sum = Vector.Dot(s0 + s1, Vector<float>.One);
            i = va.Length * Vector<float>.Count;
        }
        for (; i < n; i++) sum += a[i] * b[i];
        return sum;
    }

    // ---------------- loading ----------------

    public static MaskNet Load(string path) => Load(File.ReadAllBytes(path));

    /// <summary>
    /// Reads an ONNX file and turns its graph into our layer list. Shape bookkeeping nodes
    /// (Shape, Gather, Concat, …) are skipped; anything else on the audio path that we don't know is an error.
    /// </summary>
    public static MaskNet Load(byte[] file)
    {
        var model = Onnx.Read(file);
        var w = model.Weights;
        var layers = new List<Layer>();
        string cur = model.Input;
        int size = model.InputSize > 0 ? model.InputSize : -1;
        int startSize = -1;
        Onnx.Node? pendingMatMul = null; float[]? pendingRows = null; int pendingIn = 0, pendingOut = 0;

        void Need(bool ok, string what) { if (!ok) throw new InvalidDataException($"Unsupported model: {what}"); }

        foreach (var n in model.Nodes)
        {
            bool onPath = n.Inputs.Contains(cur);
            if (!onPath) continue;
            switch (n.Op)
            {
                case "Shape": break; // only reads the size
                case "Transpose": case "Squeeze": case "Unsqueeze": case "Identity": case "Reshape":
                    cur = n.Outputs[0]; break;
                case "MatMul":
                {
                    var wn = n.Inputs.First(i => i != cur);
                    Need(w.TryGetValue(wn, out var t) && t.Dims.Length == 2, "MatMul weights");
                    pendingIn = (int)t!.Dims[0]; pendingOut = (int)t.Dims[1];
                    if (startSize < 0) startSize = pendingIn;
                    // ONNX stores [in, out]; we want one row per output.
                    pendingRows = new float[pendingIn * pendingOut];
                    for (int i = 0; i < pendingIn; i++)
                        for (int o = 0; o < pendingOut; o++) pendingRows[o * pendingIn + i] = t.Data[i * pendingOut + o];
                    pendingMatMul = n; cur = n.Outputs[0];
                    break;
                }
                case "Add":
                {
                    Need(pendingMatMul != null, "Add without MatMul");
                    var bn = n.Inputs.First(i => i != cur);
                    Need(w.TryGetValue(bn, out var b) && b.Data.Length == pendingOut, "bias");
                    layers.Add(new Dense(pendingRows!, b!.Data, pendingIn));
                    pendingMatMul = null; cur = n.Outputs[0];
                    break;
                }
                case "Relu": case "Sigmoid": case "Tanh":
                    FlushDense(); layers.Add(new Activation(n.Op)); cur = n.Outputs[0]; break;
                case "Clip":
                {
                    FlushDense();
                    float min = n.Inputs.Count > 1 && w.TryGetValue(n.Inputs[1], out var mn) ? mn.Data[0] : float.MinValue;
                    float max = n.Inputs.Count > 2 && w.TryGetValue(n.Inputs[2], out var mx) ? mx.Data[0] : float.MaxValue;
                    layers.Add(new Clip(min, max)); cur = n.Outputs[0];
                    break;
                }
                case "GRU":
                {
                    FlushDense();
                    Need(n.Inputs.Count >= 4 && w.ContainsKey(n.Inputs[1]) && w.ContainsKey(n.Inputs[2]) && w.ContainsKey(n.Inputs[3]), "GRU weights");
                    Need(!n.Attrs.TryGetValue("direction", out var dir) || dir is "forward", "two-way GRU");
                    var W = w[n.Inputs[1]]; var R = w[n.Inputs[2]]; var B = w[n.Inputs[3]];
                    int h = (int)R.Dims[2], inSize = (int)W.Dims[2];
                    Need(W.Dims[0] == 1 && W.Dims[1] == 3 * h, "GRU shape");
                    if (startSize < 0) startSize = inSize;
                    bool lbr = n.Attrs.TryGetValue("linear_before_reset", out var v) && v is long l && l != 0;
                    layers.Add(new Gru(W.Data, R.Data, B.Data[..(3 * h)], B.Data[(3 * h)..], inSize, h, lbr));
                    cur = n.Outputs[0];
                    break;
                }
                default:
                    throw new InvalidDataException($"Unsupported model: '{n.Op}' layer");
            }
        }
        FlushDense();
        Need(cur == model.Output, "the output isn't reached");
        Need(layers.Count > 0, "no layers");
        return new MaskNet(layers, size > 0 ? size : startSize);

        void FlushDense()
        {
            if (pendingMatMul == null) return;
            layers.Add(new Dense(pendingRows!, new float[pendingOut], pendingIn));
            pendingMatMul = null;
        }
    }

    /// <summary>Just enough of the ONNX file format (protobuf) to read a model's layers and weights.</summary>
    internal static class Onnx
    {
        public sealed record Tensor(long[] Dims, float[] Data);
        public sealed record Node(string Op, List<string> Inputs, List<string> Outputs, Dictionary<string, object?> Attrs);
        public sealed record Model(List<Node> Nodes, Dictionary<string, Tensor> Weights, string Input, string Output, int InputSize);

        public static Model Read(byte[] file)
        {
            var graph = Fields(file).FirstOrDefault(f => f.Num == 7).Bytes ?? throw new InvalidDataException("Not an ONNX model.");
            var nodes = new List<Node>(); var weights = new Dictionary<string, Tensor>();
            string input = "", output = ""; int inputSize = -1;
            var initNames = new HashSet<string>();
            var inputs = new List<(string Name, int LastDim)>();
            foreach (var f in Fields(graph))
            {
                switch (f.Num)
                {
                    case 1: nodes.Add(ReadNode(f.Bytes!)); break;
                    case 5: { var (name, t) = ReadTensor(f.Bytes!); weights[name] = t; initNames.Add(name); break; }
                    case 11: inputs.Add(ReadValueInfo(f.Bytes!)); break;
                    case 12: if (output == "") output = ReadValueInfo(f.Bytes!).Name; break;
                }
            }
            // Constant nodes hold small numbers too (rarely needed on the audio path).
            foreach (var n in nodes)
                if (n.Op == "Constant" && n.Attrs.TryGetValue("value", out var v) && v is Tensor t) weights[n.Outputs[0]] = t;
            // Older files list the weights as inputs too: the real input is the one that isn't a weight.
            foreach (var (name, last) in inputs)
                if (!initNames.Contains(name)) { input = name; inputSize = last; break; }
            if (input == "") throw new InvalidDataException("Couldn't find the model's input.");
            return new Model(nodes, weights, input, output, inputSize);
        }

        private static Node ReadNode(byte[] b)
        {
            var ins = new List<string>(); var outs = new List<string>(); string op = ""; var attrs = new Dictionary<string, object?>();
            foreach (var f in Fields(b))
                switch (f.Num)
                {
                    case 1: ins.Add(Str(f.Bytes!)); break;
                    case 2: outs.Add(Str(f.Bytes!)); break;
                    case 4: op = Str(f.Bytes!); break;
                    case 5: { var (k, v) = ReadAttr(f.Bytes!); attrs[k] = v; break; }
                }
            return new Node(op, ins, outs, attrs);
        }

        private static (string, object?) ReadAttr(byte[] b)
        {
            string name = ""; object? val = null;
            foreach (var f in Fields(b))
                switch (f.Num)
                {
                    case 1: name = Str(f.Bytes!); break;
                    case 2: val = BitConverter.ToSingle(f.Fixed!, 0); break;      // float
                    case 3: val = (long)f.Value; break;                              // int
                    case 4: val = Str(f.Bytes!); break;                              // string
                    case 5: val = ReadTensor(f.Bytes!).Item2; break;                 // tensor
                }
            return (name, val);
        }

        private static (string Name, int LastDim) ReadValueInfo(byte[] b)
        {
            string name = ""; int last = -1;
            foreach (var f in Fields(b))
            {
                if (f.Num == 1) name = Str(f.Bytes!);
                else if (f.Num == 2) // TypeProto → tensor_type(1) → shape(2) → dim(1) → dim_value(1)
                {
                    var tt = Fields(f.Bytes!).FirstOrDefault(x => x.Num == 1).Bytes;
                    var shape = tt == null ? null : Fields(tt).FirstOrDefault(x => x.Num == 2).Bytes;
                    if (shape != null)
                        foreach (var d in Fields(shape).Where(x => x.Num == 1))
                        {
                            var dv = Fields(d.Bytes!).FirstOrDefault(x => x.Num == 1);
                            last = dv.Num == 1 ? (int)dv.Value : -1;
                        }
                }
            }
            return (name, last);
        }

        private static (string, Tensor) ReadTensor(byte[] b)
        {
            var dims = new List<long>(); int type = 1; string name = ""; byte[]? raw = null;
            var floats = new List<float>(); var longs = new List<long>();
            foreach (var f in Fields(b))
                switch (f.Num)
                {
                    case 1: if (f.Bytes != null) dims.AddRange(Varints(f.Bytes)); else dims.Add((long)f.Value); break;
                    case 2: type = (int)f.Value; break;
                    case 4: if (f.Bytes != null) floats.AddRange(MemoryMarshal.Cast<byte, float>(f.Bytes).ToArray()); else floats.Add(BitConverter.ToSingle(f.Fixed!, 0)); break;
                    case 7: if (f.Bytes != null) longs.AddRange(Varints(f.Bytes)); else longs.Add((long)f.Value); break;
                    case 8: name = Str(f.Bytes!); break;
                    case 9: raw = f.Bytes; break;
                }
            float[] data = type switch
            {
                1 => raw != null ? MemoryMarshal.Cast<byte, float>(raw).ToArray() : floats.ToArray(),         // float32
                7 => raw != null ? MemoryMarshal.Cast<byte, long>(raw).ToArray().Select(v => (float)v).ToArray() : longs.Select(v => (float)v).ToArray(), // int64
                6 => raw != null ? MemoryMarshal.Cast<byte, int>(raw).ToArray().Select(v => (float)v).ToArray() : longs.Select(v => (float)v).ToArray(),  // int32
                _ => [],
            };
            return (name, new Tensor(dims.ToArray(), data));
        }

        private static string Str(byte[] b) => Encoding.UTF8.GetString(b);

        private readonly record struct Field(int Num, ulong Value, byte[]? Bytes, byte[]? Fixed);

        private static List<Field> Fields(byte[] b)
        {
            var list = new List<Field>();
            int i = 0;
            while (i < b.Length)
            {
                ulong key = Varint(b, ref i);
                int num = (int)(key >> 3), wt = (int)(key & 7);
                switch (wt)
                {
                    case 0: list.Add(new Field(num, Varint(b, ref i), null, null)); break;
                    case 1: list.Add(new Field(num, 0, null, b[i..(i + 8)])); i += 8; break;
                    case 5: list.Add(new Field(num, 0, null, b[i..(i + 4)])); i += 4; break;
                    case 2:
                    {
                        int len = checked((int)Varint(b, ref i));
                        list.Add(new Field(num, 0, b[i..(i + len)], null)); i += len; break;
                    }
                    default: throw new InvalidDataException("Broken model file.");
                }
            }
            return list;
        }

        private static ulong Varint(byte[] b, ref int i)
        {
            ulong r = 0; int s = 0;
            while (true)
            {
                byte c = b[i++];
                r |= (ulong)(c & 0x7f) << s;
                if (c < 0x80) return r;
                s += 7;
                if (s > 63) throw new InvalidDataException("Broken model file.");
            }
        }

        private static IEnumerable<long> Varints(byte[] b)
        {
            int i = 0;
            while (i < b.Length) yield return (long)Varint(b, ref i);
        }
    }
}
