using System.Buffers.Binary;
using System.Globalization;
using System.Text.Json;
using Google.Protobuf;
using Onnx;

namespace CrossPost.Core;

// Fixed timm vit_so400m_patch14_siglip_384 topology. The only external data is the
// local safetensors payload. Neither Python code nor a user-supplied graph is loaded.
internal sealed class JtpGraph
{
    internal const int Size = 384, Labels = 9083;
    private const int Width = 1152, Heads = 16, HeadWidth = Width / Heads, Patches = 27 * 27, Hidden = 4304;
    private readonly GraphProto _graph = new() { Name = "JTP_PILOT2" };
    private readonly JsonElement _tensors;
    private readonly long _start;
    private readonly long _length;
    private int _sequence;

    private JtpGraph(JsonElement tensors, long start, long length)
    {
        _tensors = tensors;
        _start = start;
        _length = length;
    }

    internal static byte[] Build(Stream source)
    {
        Span<byte> prefix = stackalloc byte[8];
        source.ReadExactly(prefix);
        var length = BinaryPrimitives.ReadInt64LittleEndian(prefix);
        if (length is <= 0 or > 1024 * 1024) throw new InvalidDataException("Повреждён заголовок весов JTP.");
        var header = new byte[length];
        source.ReadExactly(header);
        using var json = JsonDocument.Parse(header);
        var graph = new JtpGraph(json.RootElement, source.Position, source.Length);
        return graph.Create();
    }

    private string Weight(string name, params long[] dims)
    {
        if (!_tensors.TryGetProperty(name, out var entry) || entry.GetProperty("dtype").GetString() != "F32" ||
            !entry.GetProperty("shape").EnumerateArray().Select(n => n.GetInt64()).SequenceEqual(dims))
            throw new InvalidDataException($"Не подходит тензор JTP {name}.");
        var range = entry.GetProperty("data_offsets");
        var offset = range[0].GetInt64();
        var size = dims.Aggregate(4L, (n, d) => n * d);
        if (offset < 0 || offset > _length - _start - size || range[1].GetInt64() != offset + size)
            throw new InvalidDataException($"Повреждены данные JTP {name}.");
        _graph.Initializer.Add(new TensorProto
        {
            Name = name, Dims = { dims }, DataType = (int)TensorProto.Types.DataType.Float,
            DataLocation = TensorProto.Types.DataLocation.External,
            ExternalData =
            {
                new StringStringEntryProto { Key = "location", Value = ManagedTagger.Weights },
                new StringStringEntryProto { Key = "offset", Value = (_start + offset).ToString(CultureInfo.InvariantCulture) },
                new StringStringEntryProto { Key = "length", Value = size.ToString(CultureInfo.InvariantCulture) }
            }
        });
        return name;
    }

    internal static ValueInfoProto Value(string name, params long[] dims)
    {
        var tensor = new TypeProto.Types.Tensor { ElemType = (int)TensorProto.Types.DataType.Float, Shape = new() };
        foreach (var dim in dims) tensor.Shape.Dim.Add(new TensorShapeProto.Types.Dimension { DimValue = dim });
        return new() { Name = name, Type = new TypeProto { TensorType = tensor } };
    }

    private static AttributeProto Int(string name, long n) => new() { Name = name, Type = AttributeProto.Types.AttributeType.Int, I = n };
    private static AttributeProto Ints(string name, params long[] ns) => new() { Name = name, Type = AttributeProto.Types.AttributeType.Ints, Ints = { ns } };
    private string Op(string op, string[] inputs, params AttributeProto[] attributes)
    {
        var id = op + ++_sequence;
        _graph.Node.Add(new NodeProto { OpType = op, Name = id, Input = { inputs }, Output = { id }, Attribute = { attributes } });
        return id;
    }

    private string Reshape(string x, params long[] dims)
    {
        var id = "dims" + ++_sequence;
        _graph.Initializer.Add(new TensorProto { Name = id, DataType = (int)TensorProto.Types.DataType.Int64, Dims = { dims.Length }, Int64Data = { dims } });
        return Op("Reshape", [x, id]);
    }

    private string[] Split(string x, int count)
    {
        var outputs = Enumerable.Range(0, count).Select(_ => "part" + ++_sequence).ToArray();
        _graph.Node.Add(new NodeProto { OpType = "Split", Input = { x }, Output = { outputs }, Attribute = { Int("axis", 1), Int("num_outputs", count) } });
        return outputs;
    }

    private string Linear(string x, string name, int output = Width, int input = Width) =>
        Op("Gemm", [x, Weight(name + ".weight", output, input), Weight(name + ".bias", output)], Int("transB", 1));

    private string Norm(string x, string name) =>
        Op("LayerNormalization", [x, Weight(name + ".weight", Width), Weight(name + ".bias", Width)],
            new AttributeProto { Name = "epsilon", Type = AttributeProto.Types.AttributeType.Float, F = 1e-6f });

    private string FeedForward(string x, string name)
    {
        x = Op("Gelu", [Linear(x, name + ".fc1", Hidden)]);
        return Linear(x, name + ".fc2", Width, Hidden);
    }

    private string Attention(string query, string key, string value, int rows, string name)
    {
        var q = Op("Transpose", [Reshape(query, rows, Heads, HeadWidth)], Ints("perm", 1, 0, 2));
        var k = Op("Transpose", [Reshape(key, Patches, Heads, HeadWidth)], Ints("perm", 1, 2, 0));
        var v = Op("Transpose", [Reshape(value, Patches, Heads, HeadWidth)], Ints("perm", 1, 0, 2));
        var weights = Op("Softmax", [Op("Mul", [Op("MatMul", [q, k]), "scale"])]);
        var pooled = Op("Transpose", [Op("MatMul", [weights, v])], Ints("perm", 1, 0, 2));
        return Linear(Reshape(pooled, rows, Width), name + ".proj");
    }

    private byte[] Create()
    {
        _graph.Input.Add(Value("image", 1, 3, Size, Size));
        _graph.Initializer.Add(new TensorProto { Name = "scale", DataType = (int)TensorProto.Types.DataType.Float, FloatData = { 1f / MathF.Sqrt(HeadWidth) } });
        var patches = Op("Conv", ["image", Weight("patch_embed.proj.weight", Width, 3, 14, 14), Weight("patch_embed.proj.bias", Width)], Ints("strides", 14, 14));
        var x = Op("Transpose", [Reshape(patches, Width, Patches)], Ints("perm", 1, 0));
        x = Op("Add", [x, Reshape(Weight("pos_embed", 1, Patches, Width), Patches, Width)]);
        for (var i = 0; i < 27; i++)
        {
            var block = $"blocks.{i}";
            var qkv = Split(Linear(Norm(x, block + ".norm1"), block + ".attn.qkv", 3 * Width), 3);
            x = Op("Add", [x, Attention(qkv[0], qkv[1], qkv[2], Patches, block + ".attn")]);
            x = Op("Add", [x, FeedForward(Norm(x, block + ".norm2"), block + ".mlp")]);
        }

        // AttentionPoolLatent uses a learned query instead of a class token.
        var q = Linear(Reshape(Weight("attn_pool.latent", 1, 1, Width), 1, Width), "attn_pool.q");
        var kv = Split(Linear(Norm(x, "norm"), "attn_pool.kv", 2 * Width), 2);
        x = Attention(q, kv[0], kv[1], 1, "attn_pool");
        x = Op("Add", [x, FeedForward(Norm(x, "attn_pool.norm"), "attn_pool.mlp")]);
        var head = Split(Op("Sigmoid", [Linear(x, "head.linear", 2 * Labels)]), 2);
        _graph.Output.Add(Value(Op("Mul", head), 1, Labels));
        return new ModelProto { IrVersion = 9, OpsetImport = { new OperatorSetIdProto { Version = 20 } }, Graph = _graph }.ToByteArray();
    }
}
