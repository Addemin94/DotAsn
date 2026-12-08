using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
using Asn1.Runtime.Per;
using Asn1.Runtime.Primitives;

namespace Asn1.CodeGen.Pawn;

/// <summary>
/// Emits the unaligned PER (UPER, X.691) encoder and decoder of a value layout. The generated code writes and reads
/// through a stream handle with the natives of <c>dotasn_uper.inc</c>, so the bit packing is the host's.
/// </summary>
internal sealed class PawnUperEmitter(PawnWriter writer)
{
    private const string Ok = "UPER_OK";

    private int _counter;

    private string Local(string stem) => stem + (_counter++).ToString(CultureInfo.InvariantCulture);

    private static string At(string frame, int offset) => offset == 0 ? frame : $"{frame} + {offset.ToString(CultureInfo.InvariantCulture)}";

    private static string Bytes(string frame, int offset) => $"({At(frame, offset)}) * 4";

    private static string Lit(BigInteger value) => PawnGenerator.Literal(value);

    private static string Lit(long value) => PawnGenerator.Literal(value);

    private void Fail(string condition) => writer.Line($"if ({condition}) {{ return false; }}");

    private void Require(string call) => writer.Line($"if (!{call}) {{ return false; }}");

    private void Native(string call) => writer.Line($"if ({call} != {Ok}) {{ return false; }}");

    private void PutBits(string value, int bits)
    {
        if (bits > 0)
        {
            Native($"uper_put_bits(stream, {value}, {bits})");
        }
    }

    private void GetBits(string target, int bits) => Native($"uper_get_bits(stream, {target}, {bits})");

    /// <summary>The value minus a lower bound, in 32-bit arithmetic, which is exact modulo 2^32.</summary>
    private static string Minus(string value, BigInteger lower) =>
        lower.IsZero ? value : lower.Sign < 0 ? $"({value} + {Lit(-lower)})" : $"({value} - {Lit(lower)})";

    private static string Plus(string value, BigInteger lower) =>
        lower.IsZero ? value : lower.Sign < 0 ? $"{value} - {Lit(-lower)}" : $"{value} + {Lit(lower)}";

    // ------------------------------------------------------------------ encoding

    public void EmitEncode(PawnTypeEntry entry)
    {
        writer.Line($"/* Encodes the {entry.Assignment.Name} at value[base] into stream, false if it does not fit or is invalid. */");
        writer.Open($"stock bool:{entry.EncodeName}(stream, const value[], base = 0)");
        Encode(entry.Layout!, "base", 0);
        writer.Line("return true;");
        writer.Close();
    }

    private void Encode(PawnLayout layout, string frame, int offset)
    {
        var cell = $"value[{At(frame, offset)}]";
        switch (layout)
        {
            case ReferenceLayout { Target.Layout: { } target } when IsSimple(target):
                Encode(target, frame, offset);
                break;
            case ReferenceLayout reference:
                Require($"{reference.Target.EncodeName}(stream, value, {At(frame, offset)})");
                break;
            case BooleanLayout:
                PutBits($"({cell} != 0) ? 1 : 0", 1);
                break;
            case IntegerLayout integer:
                EncodeInteger(integer, cell);
                break;
            case EnumeratedLayout enumerated:
                EncodeEnumerated(enumerated, cell);
                break;
            case NullLayout:
                break;
            case StringLayout text:
                EncodeString(text, frame, offset);
                break;
            case SequenceLayout sequence:
                EncodeSequence(sequence, frame, offset);
                break;
            case ChoiceLayout choice:
                {
                    var (order, bits) = ChoiceIndexing(choice);
                    writer.Open($"switch ({cell})");
                    foreach (var alternative in choice.Alternatives)
                    {
                        writer.Open($"case {alternative.Index}:");
                        PutBits(order[alternative].ToString(CultureInfo.InvariantCulture), bits);
                        Encode(alternative.Layout, frame, offset + 1);
                        writer.Close();
                    }

                    writer.Line("default: { return false; }");
                    writer.Close();
                    break;
                }

            case SequenceOfLayout list:
                {
                    var count = Local("count");
                    var index = Local("i");
                    var item = Local("item");
                    writer.Block();
                    writer.Line($"new {count} = {cell};");
                    Fail($"({count} < {list.Minimum}) || ({count} > {list.Maximum})");
                    PutLength(list.PerSizes, count, list.Minimum == list.Maximum);
                    writer.Open($"for (new {index} = 0; {index} < {count}; {index}++)");
                    writer.Line($"new {item} = {At(frame, offset + 1)} + ({index} * {list.Element.Cells});");
                    Encode(list.Element, item, 0);
                    writer.Close();
                    writer.Close();
                    break;
                }
        }
    }

    private void EncodeInteger(IntegerLayout integer, string cell)
    {
        var root = integer.PerValues;
        var inRoot = RootCondition(integer, root, cell);
        if (!root.IsExtensible)
        {
            // A constrained whole number's native checks its range itself.
            if ((inRoot is not null) && !(root.LowerBound.HasValue && root.UpperBound.HasValue))
            {
                Fail($"!({inRoot})");
            }

            EncodeIntegerRoot(integer, root, cell);
            return;
        }

        if (inRoot is null)
        {
            PutBits("0", 1);
            EncodeIntegerRoot(integer, root, cell);
            return;
        }

        writer.Open($"if ({inRoot})");
        PutBits("0", 1);
        EncodeIntegerRoot(integer, root, cell);
        writer.Close();
        writer.Open("else");
        PutBits("1", 1);
        Require($"uper_put_unconstrained(stream, {cell}, {Unsigned(integer)})");
        writer.Close();
    }

    private void EncodeIntegerRoot(IntegerLayout integer, EffectiveConstraint root, string cell)
    {
        if (root.LowerBound is { } lower && root.UpperBound is { } upper)
        {
            Native($"uper_put_whole_number(stream, {cell}, {Lit(lower)}, {Lit(upper)})");
        }
        else if (root.LowerBound is { } semi)
        {
            Require($"uper_put_semi(stream, {Minus(cell, semi)})");
        }
        else
        {
            Require($"uper_put_unconstrained(stream, {cell}, {Unsigned(integer)})");
        }
    }

    private void EncodeEnumerated(EnumeratedLayout enumerated, string cell)
    {
        var roots = enumerated.Items.Where(i => !i.IsExtension).OrderBy(i => i.Value).ToList();
        var additions = enumerated.Items.Where(i => i.IsExtension).ToList();
        if (IsIndexed(roots, additions))
        {
            PutBits("0", enumerated.IsExtensible ? 1 : 0);
            Native($"uper_put_whole_number(stream, {cell}, 0, {roots.Count - 1})");
            return;
        }

        var bits = IntegerCodec.BitsForRange(roots.Count) + (enumerated.IsExtensible ? 1 : 0);
        writer.Open($"switch ({cell})");
        for (var index = 0; index < roots.Count; index++)
        {
            writer.Open($"case {Lit(roots[index].Value)}:");
            PutBits(index.ToString(CultureInfo.InvariantCulture), bits);
            writer.Close();
        }

        for (var index = 0; index < additions.Count; index++)
        {
            writer.Open($"case {Lit(additions[index].Value)}:");
            PutBits("1", 1);
            Require($"uper_put_small(stream, {index})");
            writer.Close();
        }

        writer.Line("default: { return false; }");
        writer.Close();
    }

    private void EncodeString(StringLayout text, string frame, int offset)
    {
        var bytes = Bytes(frame, offset + text.DataOffset);
        writer.Block();
        var length = Local("length");
        writer.Line($"new {length} = {(text.IsFixed ? Lit(text.Maximum) : $"value[{At(frame, offset)}]")};");
        if (!text.IsFixed)
        {
            Fail($"({length} < {text.Minimum}) || ({length} > {text.Maximum})");
        }

        switch (text.Kind)
        {
            case StringKind.Utf8Characters:
                Require($"uper_put_length(stream, {length})");
                Native($"uper_put_octets(stream, value, {bytes}, {length})");
                break;
            case StringKind.Octets:
                PutLength(text.PerSizes, length, text.IsFixed);
                Native($"uper_put_octets(stream, value, {bytes}, {length})");
                break;
            case StringKind.Bits:
                PutLength(text.PerSizes, length, text.IsFixed);
                Require($"uper_put_layout_bits(stream, value, {bytes}, {length})");
                break;
            case StringKind.KnownMultiplierCharacters:
                {
                    PutLength(text.PerSizes, length, text.IsFixed);
                    var alphabet = text.Alphabet!;
                    var index = Local("i");
                    var character = Local("character");
                    writer.Open($"for (new {index} = 0; {index} < {length}; {index}++)");
                    writer.Line($"new {character} = uper_layout_byte(value, {bytes} + {index});");
                    if (alphabet.Direct)
                    {
                        Fail($"!({Membership(alphabet, character)})");
                        PutBits(character, alphabet.Bits);
                    }
                    else
                    {
                        var code = Local("code");
                        writer.Line($"new {code} = -1;");
                        for (var i = 0; i < alphabet.Intervals.Count; i++)
                        {
                            var (min, max) = alphabet.Intervals[i];
                            var test = min == max ? $"{character} == {Lit(min)}" : $"({character} >= {Lit(min)}) && ({character} <= {Lit(max)})";
                            writer.Line($"{(i == 0 ? "if" : "else if")} ({test}) {{ {code} = {Plus(character, alphabet.Offsets[i] - min)}; }}");
                        }

                        Fail($"{code} < 0");
                        PutBits(code, alphabet.Bits);
                    }

                    writer.Close();
                    break;
                }
        }

        writer.Close();
    }

    private void EncodeSequence(SequenceLayout sequence, string frame, int offset)
    {
        var bits = sequence.PreambleBits;
        if (bits > 0)
        {
            var preamble = Local("preamble");
            writer.Block();
            writer.Line($"new {preamble} = 0;");
            var bit = sequence.IsExtensible ? 1 : 0;
            foreach (var field in sequence.Fields.Where(f => f.HasPresenceCell))
            {
                writer.Line($"if ({Sent(field, frame, offset)}) {{ {preamble} |= {Mask(bits, bit++)}; }}");
            }

            PutBits(preamble, bits);
            writer.Close();
        }

        foreach (var field in sequence.Fields)
        {
            if (field.HasPresenceCell)
            {
                writer.Open($"if ({Sent(field, frame, offset)})");
                Encode(field.Layout, frame, offset + field.ValueOffset);
                writer.Close();
            }
            else
            {
                Encode(field.Layout, frame, offset + field.ValueOffset);
            }
        }
    }

    /// <summary>A DEFAULT component whose value is the default is left out, as CANONICAL-PER requires.</summary>
    private static string Sent(SequenceField field, string frame, int offset)
    {
        var present = $"(value[{At(frame, offset + field.PresenceOffset)}] != 0)";
        return field is { Presence: FieldPresence.Default, DefaultValue: { } fallback }
            ? $"{present} && (value[{At(frame, offset + field.ValueOffset)}] != {Lit(fallback)})"
            : present;
    }

    /// <summary>The preamble bit of a component, the first one sent being the most significant.</summary>
    private static string Mask(int bits, int bit) => Lit(1L << (bits - 1 - bit));

    /// <summary>Writes a length or count with its PER-visible size constraint (X.691 11.9).</summary>
    private void PutLength(EffectiveConstraint sizes, string length, bool isFixed)
    {
        if (sizes.UpperBound is not { } upper || upper >= 65536)
        {
            if (sizes.IsExtensible)
            {
                PutBits("0", 1);
            }

            Require($"uper_put_length(stream, {length})");
            return;
        }

        var lower = sizes.LowerBound ?? BigInteger.Zero;
        if (!sizes.IsExtensible)
        {
            if (!isFixed || lower != upper)
            {
                Native($"uper_put_whole_number(stream, {length}, {Lit(lower)}, {Lit(upper)})");
            }

            return;
        }

        writer.Open($"if (({length} >= {Lit(lower)}) && ({length} <= {Lit(upper)}))");
        PutBits("0", 1);
        Native($"uper_put_whole_number(stream, {length}, {Lit(lower)}, {Lit(upper)})");
        writer.Close();
        writer.Open("else");
        PutBits("1", 1);
        Require($"uper_put_length(stream, {length})");
        writer.Close();
    }

    // ------------------------------------------------------------------ decoding

    public void EmitDecode(PawnTypeEntry entry)
    {
        writer.Line($"/* Decodes a {entry.Assignment.Name} from stream into value[base], false if the input is not valid UPER. */");
        writer.Open($"stock bool:{entry.DecodeName}(stream, value[], base = 0)");
        Decode(entry.Layout!, "base", 0);
        writer.Line("return true;");
        writer.Close();
    }

    private void Decode(PawnLayout layout, string frame, int offset)
    {
        var cell = $"value[{At(frame, offset)}]";
        switch (layout)
        {
            case ReferenceLayout { Target.Layout: { } target } when IsSimple(target):
                Decode(target, frame, offset);
                break;
            case ReferenceLayout reference:
                Require($"{reference.Target.DecodeName}(stream, value, {At(frame, offset)})");
                break;
            case BooleanLayout:
                GetBits(cell, 1);
                break;
            case IntegerLayout integer:
                DecodeInteger(integer, cell);
                break;
            case EnumeratedLayout enumerated:
                DecodeEnumerated(enumerated, cell);
                break;
            case NullLayout:
                break;
            case StringLayout text:
                DecodeString(text, frame, offset);
                break;
            case SequenceLayout sequence:
                DecodeSequence(sequence, frame, offset);
                break;
            case ChoiceLayout choice:
                {
                    var (order, bits) = ChoiceIndexing(choice);
                    var index = Local("index");
                    writer.Block();
                    writer.Line($"new {index} = 0;");
                    if (bits > 0)
                    {
                        GetBits(index, bits);
                    }

                    // An extension alternative has the top bit set, so no root case matches it.
                    writer.Open($"switch ({index})");
                    foreach (var alternative in choice.Alternatives)
                    {
                        writer.Open($"case {order[alternative].ToString(CultureInfo.InvariantCulture)}:");
                        writer.Line($"{cell} = {alternative.Index};");
                        Decode(alternative.Layout, frame, offset + 1);
                        writer.Close();
                    }

                    writer.Line("default: { return false; }");
                    writer.Close();
                    writer.Close();
                    break;
                }

            case SequenceOfLayout list:
                {
                    var count = Local("count");
                    var index = Local("i");
                    var item = Local("item");
                    writer.Block();
                    writer.Line($"new {count} = {Lit(list.Minimum)};");
                    GetLength(list.PerSizes, count, list.Minimum == list.Maximum);
                    Fail($"({count} < {list.Minimum}) || ({count} > {list.Maximum})");
                    writer.Line($"{cell} = {count};");
                    writer.Open($"for (new {index} = 0; {index} < {count}; {index}++)");
                    writer.Line($"new {item} = {At(frame, offset + 1)} + ({index} * {list.Element.Cells});");
                    Decode(list.Element, item, 0);
                    writer.Close();
                    writer.Close();
                    break;
                }
        }
    }

    private void DecodeInteger(IntegerLayout integer, string cell)
    {
        var root = integer.PerValues;
        if (!root.IsExtensible)
        {
            DecodeIntegerRoot(integer, root, cell);
            return;
        }

        var extended = Local("extended");
        writer.Block();
        writer.Line($"new {extended};");
        GetBits(extended, 1);
        writer.Open($"if ({extended} == 0)");
        DecodeIntegerRoot(integer, root, cell);
        writer.Close();
        writer.Open("else");
        Require($"uper_get_unconstrained(stream, {cell}, {Unsigned(integer)})");
        writer.Close();
        writer.Close();
    }

    private void DecodeIntegerRoot(IntegerLayout integer, EffectiveConstraint root, string cell)
    {
        if (root.LowerBound is { } lower && root.UpperBound is { } upper)
        {
            Native($"uper_get_whole_number(stream, {cell}, {Lit(lower)}, {Lit(upper)})");
        }
        else if (root.LowerBound is { } semi)
        {
            Require($"uper_get_semi(stream, {cell})");
            var largest = (integer.IsSigned ? int.MaxValue : uint.MaxValue) - semi;
            if (largest < uint.MaxValue)
            {
                Fail($"!uper_unsigned_less_or_equal({cell}, {Lit(largest)})");
            }

            if (!semi.IsZero)
            {
                writer.Line($"{cell} = {Plus(cell, semi)};");
            }
        }
        else
        {
            Require($"uper_get_unconstrained(stream, {cell}, {Unsigned(integer)})");
        }
    }

    private void DecodeEnumerated(EnumeratedLayout enumerated, string cell)
    {
        var roots = enumerated.Items.Where(i => !i.IsExtension).OrderBy(i => i.Value).ToList();
        var additions = enumerated.Items.Where(i => i.IsExtension).ToList();
        if (IsIndexed(roots, additions))
        {
            if (enumerated.IsExtensible)
            {
                var flag = Local("extended");
                writer.Block();
                writer.Line($"new {flag};");
                GetBits(flag, 1);
                Fail($"{flag} != 0");
                writer.Close();
            }

            Native($"uper_get_whole_number(stream, {cell}, 0, {roots.Count - 1})");
            return;
        }

        var bits = IntegerCodec.BitsForRange(roots.Count);
        var index = Local("index");
        writer.Block();
        writer.Line($"new {index} = 0;");
        if (enumerated.IsExtensible)
        {
            var extended = Local("extended");
            writer.Line($"new {extended};");
            GetBits(extended, 1);
            writer.Open($"if ({extended} != 0)");
            Require($"uper_get_small(stream, {index})");
            writer.Open($"switch ({index})");
            for (var i = 0; i < additions.Count; i++)
            {
                writer.Line($"case {i}: {{ {cell} = {Lit(additions[i].Value)}; }}");
            }

            writer.Line("default: { return false; }");
            writer.Close();
            writer.Close();
            writer.Open("else");
            DecodeEnumeratedRoot(roots, bits, index, cell);
            writer.Close();
        }
        else
        {
            DecodeEnumeratedRoot(roots, bits, index, cell);
        }

        writer.Close();
    }

    private void DecodeEnumeratedRoot(List<EnumeratedItem> roots, int bits, string index, string cell)
    {
        if (bits > 0)
        {
            GetBits(index, bits);
        }

        writer.Open($"switch ({index})");
        for (var i = 0; i < roots.Count; i++)
        {
            writer.Line($"case {i}: {{ {cell} = {Lit(roots[i].Value)}; }}");
        }

        writer.Line("default: { return false; }");
        writer.Close();
    }

    private void DecodeString(StringLayout text, string frame, int offset)
    {
        var bytes = Bytes(frame, offset + text.DataOffset);
        writer.Block();
        var length = Local("length");
        writer.Line($"new {length} = {Lit(text.Maximum)};");
        switch (text.Kind)
        {
            case StringKind.Utf8Characters:
                Require($"uper_get_length(stream, {length})");
                break;
            default:
                GetLength(text.PerSizes, length, text.IsFixed);
                break;
        }

        if (!text.IsFixed)
        {
            Fail($"({length} < {text.Minimum}) || ({length} > {text.Maximum})");
            writer.Line($"value[{At(frame, offset)}] = {length};");
        }
        else if (ReadsLength(text))
        {
            // A fixed layout holds only its fixed size, whatever length an extension or an unbounded size encodes.
            Fail($"{length} != {Lit(text.Maximum)}");
        }

        switch (text.Kind)
        {
            case StringKind.Utf8Characters or StringKind.Octets:
                Native($"uper_get_octets(stream, value, {bytes}, {length})");
                break;
            case StringKind.Bits:
                Require($"uper_get_layout_bits(stream, value, {bytes}, {length})");
                break;
            case StringKind.KnownMultiplierCharacters:
                {
                    var alphabet = text.Alphabet!;
                    var index = Local("i");
                    var code = Local("code");
                    writer.Open($"for (new {index} = 0; {index} < {length}; {index}++)");
                    writer.Line($"new {code} = 0;");
                    if (alphabet.Bits > 0)
                    {
                        GetBits(code, alphabet.Bits);
                    }

                    if (alphabet.Direct)
                    {
                        Fail($"!({Membership(alphabet, code)})");
                        writer.Line($"uper_set_layout_byte(value, {bytes} + {index}, {code});");
                    }
                    else
                    {
                        var character = Local("character");
                        writer.Line($"new {character} = -1;");
                        for (var i = 0; i < alphabet.Intervals.Count; i++)
                        {
                            var (min, max) = alphabet.Intervals[i];
                            var first = alphabet.Offsets[i];
                            var last = first + (max - min);
                            writer.Line($"{(i == 0 ? "if" : "else if")} (({code} >= {Lit(first)}) && ({code} <= {Lit(last)})) {{ {character} = {Plus(code, min - first)}; }}");
                        }

                        Fail($"{character} < 0");
                        writer.Line($"uper_set_layout_byte(value, {bytes} + {index}, {character});");
                    }

                    writer.Close();
                    break;
                }
        }

        writer.Close();
    }

    private void DecodeSequence(SequenceLayout sequence, string frame, int offset)
    {
        var bits = sequence.PreambleBits;
        string? preamble = null;
        if (bits > 0)
        {
            preamble = Local("preamble");
            writer.Line($"new {preamble};");
            GetBits(preamble, bits);
            var bit = sequence.IsExtensible ? 1 : 0;
            foreach (var field in sequence.Fields.Where(f => f.HasPresenceCell))
            {
                writer.Line($"value[{At(frame, offset + field.PresenceOffset)}] = (({preamble} & {Mask(bits, bit++)}) != 0) ? 1 : 0;");
            }
        }

        foreach (var field in sequence.Fields)
        {
            if (!field.HasPresenceCell)
            {
                Decode(field.Layout, frame, offset + field.ValueOffset);
                continue;
            }

            writer.Open($"if (value[{At(frame, offset + field.PresenceOffset)}] != 0)");
            Decode(field.Layout, frame, offset + field.ValueOffset);
            writer.Close();
            if (field is { Presence: FieldPresence.Default, DefaultValue: { } fallback })
            {
                writer.Open("else");
                writer.Line($"value[{At(frame, offset + field.ValueOffset)}] = {Lit(fallback)};");
                writer.Close();
            }
        }

        if (sequence.IsExtensible && preamble is not null)
        {
            writer.Open($"if (({preamble} & {Mask(bits, 0)}) != 0)");
            Require("uper_skip_extensions(stream)");
            writer.Close();
        }
    }

    /// <summary>Reads a length or count with its PER-visible size constraint into an initialised variable.</summary>
    /// <summary>Whether the decoder reads a length from the stream, rather than taking the fixed size, as GetLength does.</summary>
    private static bool ReadsLength(StringLayout text) =>
        (text.Kind == StringKind.Utf8Characters)
        || text.PerSizes.IsExtensible
        || (text.PerSizes.UpperBound is not { } upper)
        || (upper >= 65536)
        || ((text.PerSizes.LowerBound ?? BigInteger.Zero) != upper);

    private void GetLength(EffectiveConstraint sizes, string length, bool isFixed)
    {
        if (sizes.UpperBound is not { } upper || upper >= 65536)
        {
            if (sizes.IsExtensible)
            {
                var flag = Local("extended");
                writer.Line($"new {flag};");
                GetBits(flag, 1);
            }

            Require($"uper_get_length(stream, {length})");
            return;
        }

        var lower = sizes.LowerBound ?? BigInteger.Zero;
        if (sizes.IsExtensible)
        {
            var extended = Local("extended");
            writer.Line($"new {extended};");
            GetBits(extended, 1);
            writer.Open($"if ({extended} != 0)");
            Require($"uper_get_length(stream, {length})");
            writer.Close();
            writer.Open("else");
            Native($"uper_get_whole_number(stream, {length}, {Lit(lower)}, {Lit(upper)})");
            writer.Close();
            return;
        }

        if (!isFixed || lower != upper)
        {
            Native($"uper_get_whole_number(stream, {length}, {Lit(lower)}, {Lit(upper)})");
        }
    }

    // ------------------------------------------------------------------ shared

    /// <summary>CHOICE alternatives are numbered in canonical tag order (X.691 23.2), with an extension bit first.</summary>
    private static (Dictionary<ChoiceAlternative, int> Order, int Bits) ChoiceIndexing(ChoiceLayout choice)
    {
        var order = new Dictionary<ChoiceAlternative, int>(ReferenceEqualityComparer.Instance);
        var index = 0;
        foreach (var alternative in choice.Alternatives.OrderBy(a => a.TagOctet))
        {
            order[alternative] = index++;
        }

        return (order, IntegerCodec.BitsForRange(choice.Alternatives.Count) + (choice.IsExtensible ? 1 : 0));
    }

    /// <summary>Types whose code is a call or two, inlined where they are used instead of called.</summary>
    private static bool IsSimple(PawnLayout layout) => layout is IntegerLayout or EnumeratedLayout or BooleanLayout or NullLayout;

    // ------------------------------------------------------------------ size

    /// <summary>The bits of an unconstrained length determinant for a length, null from 16384 on, which is fragmented.</summary>
    private static long? LengthDeterminantBits(long length) => length < 128 ? 8 : length < 16384 ? 16 : null;

    /// <summary>The most bits a semi-constrained whole number takes: a length and up to four octets.</summary>
    private const long SemiConstrainedMaxBits = 8 + 32;

    /// <summary>The most bits an unconstrained whole number takes, with a leading zero octet for an unsigned cell above cellmax.</summary>
    private static long UnconstrainedMaxBits(IntegerLayout integer) => integer.IsSigned ? 8 + 32 : 8 + 8 + 32;

    /// <summary>The most bits a normally small non-negative whole number takes for a number.</summary>
    private static long SmallMaxBits(long number) => number < 64 ? 7 : 1 + SemiConstrainedMaxBits;

    /// <summary>
    /// The most bits the generated encoder writes for a value of a layout, from the same rules it encodes by,
    /// or null when a part of the layout has no bound the generated code can reach, such as a fragmented length.
    /// </summary>
    internal static long? MaxBits(PawnLayout layout) =>
        s_maxBits.GetValue(layout, l => new StrongBox<long?>(ComputeMaxBits(l))).Value;

    // Shared types are reached again from every type that uses them, so each layout is measured once.
    private static readonly ConditionalWeakTable<PawnLayout, StrongBox<long?>> s_maxBits = new();

    private static long? ComputeMaxBits(PawnLayout layout) => layout switch
    {
        ReferenceLayout { Target.Layout: { } target } => MaxBits(target),
        BooleanLayout => 1,
        NullLayout => 0,
        IntegerLayout integer => IntegerMaxBits(integer),
        EnumeratedLayout enumerated => EnumeratedMaxBits(enumerated),
        StringLayout text => StringMaxBits(text),
        SequenceLayout sequence => Sum(sequence.PreambleBits, sequence.Fields.Select(f => MaxBits(f.Layout))),
        ChoiceLayout choice => ChoiceMaxBits(choice),
        SequenceOfLayout list => ListMaxBits(list),
        _ => null,
    };

    private static long? Sum(long first, IEnumerable<long?> parts)
    {
        var total = first;
        foreach (var part in parts)
        {
            if (part is not { } bits)
            {
                return null;
            }

            total += bits;
        }

        return total;
    }

    private static long IntegerMaxBits(IntegerLayout integer)
    {
        var root = integer.PerValues;
        long rootBits = root.LowerBound is { } lower && root.UpperBound is { } upper
            ? IntegerCodec.BitsForRange(upper - lower + 1)
            : root.LowerBound is not null ? SemiConstrainedMaxBits : UnconstrainedMaxBits(integer);
        return root.IsExtensible ? 1 + Math.Max(rootBits, UnconstrainedMaxBits(integer)) : rootBits;
    }

    private static long EnumeratedMaxBits(EnumeratedLayout enumerated)
    {
        var roots = enumerated.Items.Where(i => !i.IsExtension).ToList();
        var additions = enumerated.Items.Where(i => i.IsExtension).ToList();
        var rootBits = IntegerCodec.BitsForRange(roots.Count) + (enumerated.IsExtensible ? 1 : 0);
        return additions.Count == 0 ? rootBits : Math.Max(rootBits, 1 + SmallMaxBits(additions.Count - 1));
    }

    /// <summary>The most bits of a length or count written with its PER-visible size constraint, as <see cref="PutLength"/> writes it.</summary>
    private static long? LengthMaxBits(EffectiveConstraint sizes, long maximum, bool isFixed)
    {
        var determinant = LengthDeterminantBits(maximum);
        if (sizes.UpperBound is not { } upper || upper >= 65536)
        {
            return determinant + (sizes.IsExtensible ? 1 : 0);
        }

        var lower = sizes.LowerBound ?? BigInteger.Zero;
        long rangeBits = isFixed && lower == upper ? 0 : IntegerCodec.BitsForRange(upper - lower + 1);
        if (!sizes.IsExtensible)
        {
            return rangeBits;
        }

        return determinant is { } outside ? 1 + Math.Max(rangeBits, outside) : null;
    }

    private static long? StringMaxBits(StringLayout text) => text.Kind switch
    {
        StringKind.Utf8Characters => LengthDeterminantBits(text.Maximum) + (8 * text.Maximum),
        StringKind.Octets => LengthMaxBits(text.PerSizes, text.Maximum, text.IsFixed) + (8 * text.Maximum),
        StringKind.Bits => LengthMaxBits(text.PerSizes, text.Maximum, text.IsFixed) + text.Maximum,
        StringKind.KnownMultiplierCharacters => LengthMaxBits(text.PerSizes, text.Maximum, text.IsFixed) + (text.Maximum * text.Alphabet!.Bits),
        _ => null,
    };

    private static long? ChoiceMaxBits(ChoiceLayout choice)
    {
        var (_, indexBits) = ChoiceIndexing(choice);
        long largest = 0;
        foreach (var alternative in choice.Alternatives)
        {
            if (MaxBits(alternative.Layout) is not { } bits)
            {
                return null;
            }

            largest = Math.Max(largest, bits);
        }

        return indexBits + largest;
    }

    private static long? ListMaxBits(SequenceOfLayout list) =>
        LengthMaxBits(list.PerSizes, list.Maximum, list.Minimum == list.Maximum) + (list.Maximum * MaxBits(list.Element));

    /// <summary>
    /// An enumeration whose root values are 0 to n - 1 and which has no extension additions: its index is its value,
    /// so it is a constrained whole number.
    /// </summary>
    private static bool IsIndexed(List<EnumeratedItem> roots, List<EnumeratedItem> additions) =>
        additions.Count == 0 && roots.Select((item, index) => item.Value == index).All(same => same);

    private static string Unsigned(IntegerLayout integer) => integer.IsSigned ? "false" : "true";

    /// <summary>The test that a cell lies in an extension root, null when every cell value does.</summary>
    private static string? RootCondition(IntegerLayout integer, EffectiveConstraint root, string cell)
    {
        var conditions = new List<string>();
        if (integer.IsSigned)
        {
            if (root.LowerBound is { } lower && lower > int.MinValue)
            {
                conditions.Add($"({cell} >= {Lit(lower)})");
            }

            if (root.UpperBound is { } upper && upper < int.MaxValue)
            {
                conditions.Add($"({cell} <= {Lit(upper)})");
            }
        }
        else
        {
            if (root.LowerBound is { } lower && lower > 0)
            {
                conditions.Add($"uper_unsigned_less_or_equal({Lit(lower)}, {cell})");
            }

            if (root.UpperBound is { } upper && upper < uint.MaxValue)
            {
                conditions.Add($"uper_unsigned_less_or_equal({cell}, {Lit(upper)})");
            }
        }

        return conditions.Count == 0 ? null : string.Join(" && ", conditions);
    }

    private static string Membership(PawnAlphabet alphabet, string character) =>
        string.Join(" || ", alphabet.Intervals.Select(i => i.Min == i.Max
            ? $"({character} == {Lit(i.Min)})"
            : $"(({character} >= {Lit(i.Min)}) && ({character} <= {Lit(i.Max)}))"));
}
