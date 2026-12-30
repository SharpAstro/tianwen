using System.Buffers.Binary;
using System.Text.RegularExpressions;

/// <summary>Makes a shader's source of DrizzleMath.cs, and marks every float operation of a compiled shader as one that must not be merged with another.</summary>
static class ToShader
{
    public static string Translate(string csharp)
    {
        var from = csharp.IndexOf("static class DrizzleMath", StringComparison.Ordinal);
        var body = csharp[(csharp.IndexOf('{', from) + 1)..csharp.LastIndexOf('}')];
        return "int toInt(float x) { return int(x); }\nfloat toFloat(int x) { return float(x); }\n" + Regex.Replace(body, @"\bpublic static ", "");
    }

    /// <summary>OpDecorate %result NoContraction for every float operation (numbers from Khronos's spirv.core.grammar.json 1.6.9).</summary>
    public static uint[] WithoutMerging(uint[] words, out int marked)
    {
        int[] arithmetic = [127 /* FNegate */, 129 /* FAdd */, 131 /* FSub */, 133 /* FMul */, 136 /* FDiv */, 140, 141, 142 /* VectorTimesScalar */, 148 /* Dot */];
        var decorations = new List<uint>();
        int insertAt = -1; marked = 0;
        for (var i = 5; i < words.Length;)
        {
            var (opcode, length) = ((int)(words[i] & 0xFFFF), (int)(words[i] >> 16));
            // The annotations end where the types begin (OpTypeVoid 19 .. OpTypeFunction 33) or a constant or variable comes.
            if (insertAt < 0 && opcode is >= 19 and <= 33) { insertAt = i; }
            if (arithmetic.Contains(opcode)) { decorations.AddRange([(3u << 16) | 71u, words[i + 2], 42u]); marked++; }
            i += length;
        }
        return [.. words[..insertAt], .. decorations, .. words[insertAt..]];
    }
}

static class Rounding
{
    /// <summary>Asks for rounding to the nearest (ties to even) in 32-bit arithmetic: capability RoundingModeRTE (4467), extension SPV_KHR_float_controls, execution mode 4462.</summary>
    public static uint[] ToNearest(uint[] words)
    {
        var result = new List<uint>(words[..5]);
        var (capability, extension, mode) = (false, false, false);
        uint main = 0;
        for (var i = 5; i < words.Length;)
        {
            var (opcode, length) = ((int)(words[i] & 0xFFFF), (int)(words[i] >> 16));
            if (!capability && opcode != 17) { result.AddRange([(2u << 16) | 17u, 4467u]); capability = true; }
            if (!extension && opcode is not (17 or 10)) { result.AddRange(Extension("SPV_KHR_float_controls")); extension = true; }
            if (opcode == 15) { main = words[i + 2]; }
            // After the last execution mode, before the names, the annotations and the types.
            if (!mode && main != 0 && opcode is not (15 or 16)) { result.AddRange([(4u << 16) | 16u, main, 4462u, 32u]); mode = true; }
            result.AddRange(words[i..(i + length)]);
            i += length;
        }
        return [.. result];

        static uint[] Extension(string name)
        {
            var bytes = new byte[(name.Length / 4 + 1) * 4];
            System.Text.Encoding.ASCII.GetBytes(name, bytes);
            var text = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(bytes).ToArray();
            return [((uint)(text.Length + 1) << 16) | 10u, .. text];
        }
    }
}
