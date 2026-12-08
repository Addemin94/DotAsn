using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text;
using Asn1.Constraints;
using Asn1.Diagnostics;
using Asn1.Runtime;
using Asn1.Runtime.Per;
using Asn1.Semantics;

namespace Asn1.CodeGen.Pawn;

/// <summary>The encoding rules the generated encoders and decoders use.</summary>
public enum PawnEncoding
{
    /// <summary>Canonical OER (X.696), over packed byte arrays, with the core written in Pawn.</summary>
    Coer,

    /// <summary>Unaligned PER (X.691), over stream handles, with the bit packing done by the host's natives.</summary>
    Uper,
}

/// <summary>Options for <see cref="PawnGenerator"/>.</summary>
public sealed record PawnGeneratorOptions
{
    /// <summary>The encoding rules of the generated code.</summary>
    public PawnEncoding Encoding { get; init; } = PawnEncoding.Coer;

    /// <summary>Restrict generation to these modules and the modules they use types from (null: all).</summary>
    public IReadOnlySet<string>? Modules { get; init; }

    /// <summary>Also emit <see cref="PawnGenerator.ManifestFileName"/>, a JSON description of every value layout.</summary>
    public bool GenerateLayoutManifest { get; init; } = true;

    /// <summary>
    /// The longest name a generated symbol may have. Pawn's compiler and runtime share one limit, <c>sNAMEMAX</c>,
    /// which is <see cref="PawnGenerator.DefaultMaxNameLength"/> unless the toolchain was built with another.
    /// </summary>
    public int MaxNameLength { get; init; } = PawnGenerator.DefaultMaxNameLength;

    /// <summary>
    /// Shorten a name longer than <see cref="MaxNameLength"/>: a type's prefix to its capital initials,
    /// another name to its start and a hash, each reported as ASN7001.
    /// False reports every such name as the error ASN7004 instead, so the schema's author chooses the shorter name.
    /// </summary>
    public bool ShortenNames { get; init; }

    /// <summary>
    /// Also write the core library, <see cref="PawnGenerator.CoreFileName"/> or <see cref="PawnGenerator.UperCoreFileName"/>.
    /// False when the host already provides it on the include path, for example as the declaration of its natives.
    /// The generated modules include it either way.
    /// </summary>
    public bool IncludeCore { get; init; } = true;
}

/// <summary>A generated file.</summary>
/// <param name="Path">Relative output path.</param>
/// <param name="Content">File content.</param>
public sealed record PawnFile(string Path, string Content);

/// <summary>The result of Pawn generation.</summary>
/// <param name="Files">The OER core, one include file per ASN.1 module and the optional layout manifest.</param>
/// <param name="Diagnostics">Renames and unsupported constructs.</param>
public sealed record PawnGenerationResult(ImmutableArray<PawnFile> Files, ImmutableArray<Diagnostic> Diagnostics);

/// <summary>
/// Generates Pawn for scripts on small devices: for every supported type a value layout in a cell array, described by
/// constants, and a canonical OER (COER) encoder and decoder over a packed byte array.
/// </summary>
/// <remarks>
/// Pawn has no structures, so a value lives in a cell array at named cell offsets. Optional and DEFAULT components have
/// a presence cell, strings and SEQUENCE OF a length or count cell, CHOICE an index cell. Strings are stored as packed
/// bytes, four to a cell with the first in the most significant byte. The supported subset is what fits 32-bit cells
/// and a fixed layout: bounded strings and SEQUENCE OF, integers within 32 bits, root components and alternatives.
/// </remarks>
public sealed class PawnGenerator
{
    /// <summary>The generator version recorded in generated files.</summary>
    public static readonly string Version = typeof(PawnGenerator).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    /// <summary>The OER core every generated COER file includes.</summary>
    public const string CoreFileName = "dotasn_oer.inc";

    /// <summary>The UPER native API and helpers every generated UPER file includes.</summary>
    public const string UperCoreFileName = "dotasn_uper.inc";

    /// <summary>The JSON description of the generated value layouts.</summary>
    public const string ManifestFileName = "dotasn-pawn-layout.json";

    /// <summary>Pawn truncates symbols to this many characters.</summary>
    /// <summary>The name limit of a stock Pawn toolchain, its <c>sNAMEMAX</c>.</summary>
    public const int DefaultMaxNameLength = 31;

    /// <summary>The shortest name limit, which leaves a shortened name room for a separator, a hash and a number.</summary>
    public const int MinMaxNameLength = 8;

    private static readonly HashSet<string> s_reserved = new(StringComparer.Ordinal)
    {
        "assert", "break", "case", "const", "continue", "default", "defined", "do", "else", "enum", "exit", "for",
        "forward", "goto", "if", "native", "new", "operator", "public", "return", "sizeof", "sleep", "state", "static",
        "stock", "switch", "tagof", "while", "true", "false", "cellmin", "cellmax",
    };

    // The functions of Pawn's standard core.inc, which most hosts include, so a generated symbol never redefines one.
    private static readonly HashSet<string> s_coreFunctions = new(StringComparer.Ordinal)
    {
        "clamp", "deleteproperty", "existproperty", "funcidx", "getarg", "getproperty", "heapspace", "max", "min",
        "numargs", "random", "setarg", "setproperty", "swapchars", "tolower", "toupper",
    };

    private readonly Asn1Compilation _compilation;
    private readonly PawnGeneratorOptions _options;
    private readonly List<Diagnostic> _diagnostics = [];
    private readonly HashSet<string> _names = new(StringComparer.Ordinal);
    private readonly Dictionary<TypeAssignmentSymbol, PawnTypeEntry?> _entries = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<TypeAssignmentSymbol> _building = new(ReferenceEqualityComparer.Instance);

    private PawnGenerator(Asn1Compilation compilation, PawnGeneratorOptions options)
    {
        _compilation = compilation;
        _options = options;
    }

    /// <summary>Generates Pawn for a compilation (which should be free of errors).</summary>
    /// <param name="compilation">The compilation to generate from.</param>
    /// <param name="options">Generation options.</param>
    /// <returns>The generated files and diagnostics.</returns>
    public static PawnGenerationResult Generate(Asn1Compilation compilation, PawnGeneratorOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        options ??= new PawnGeneratorOptions();
        ArgumentOutOfRangeException.ThrowIfLessThan(options.MaxNameLength, MinMaxNameLength, nameof(options));
        var g = new PawnGenerator(compilation, options);
        var selected = compilation.Modules.Where(m => g._options.Modules is null || g._options.Modules.Contains(m.Name)).ToHashSet();

        // A selected module includes the file of every module it uses a type from, so those are generated too.
        var pending = new Queue<ModuleSymbol>(selected);
        while (pending.TryDequeue(out var module))
        {
            foreach (var assignment in module.TypeAssignments)
            {
                g.Entry(assignment);
            }

            foreach (var referenced in g.ReferencedModules(module))
            {
                if (selected.Add(referenced))
                {
                    pending.Enqueue(referenced);
                }
            }
        }

        var modules = compilation.Modules.Where(selected.Contains).ToList();

        var files = new List<PawnFile>();
        if (g._options.IncludeCore)
        {
            var core = g._options.Encoding == PawnEncoding.Uper ? UperCoreFileName : CoreFileName;
            files.Add(new PawnFile(core, Core(g._options.Encoding)));
        }

        files.AddRange(modules.Select(g.EmitModule));
        if (g._options.GenerateLayoutManifest)
        {
            files.Add(new PawnFile(ManifestFileName, PawnManifest.Write(modules, g._entries, Version, g._options.Encoding)));
        }

        return new PawnGenerationResult([.. files], [.. DiagnosticOrdering.Sort(g._diagnostics)]);
    }

    /// <summary>The core library of an encoding, the same for every generation.</summary>
    /// <param name="encoding">The encoding rules.</param>
    /// <returns>The content of <see cref="CoreFileName"/> or <see cref="UperCoreFileName"/>.</returns>
    public static string Core(PawnEncoding encoding = PawnEncoding.Coer)
    {
        var name = encoding == PawnEncoding.Uper ? UperCoreFileName : CoreFileName;
        using var stream = typeof(PawnGenerator).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"missing resource {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    internal static string FileName(ModuleSymbol module) => Sanitize(module.Name) + ".inc";

    // ------------------------------------------------------------------ naming

    private static string Sanitize(string name)
    {
        var builder = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            builder.Append(char.IsAsciiLetterOrDigit(c) ? c : '_');
        }

        return builder.ToString();
    }

    /// <summary>A unique Pawn symbol, shortened with a hash of the full name when Pawn would truncate it.</summary>
    /// <summary>
    /// A free name for a generated symbol, made unique with a number, and shortened when shortening is allowed.
    /// A rename is reported.
    /// </summary>
    private string Allocate(string preferred, SourceLocation location) => Allocate(preferred, location, reportRename: true);

    /// <summary>As <see cref="Allocate(string, SourceLocation)"/>, the rename reported only when <paramref name="reportRename"/> is true.</summary>
    private string Allocate(string preferred, SourceLocation location, bool reportRename)
    {
        var name = Sanitize(preferred);
        var isKeyword = s_reserved.Contains(name);
        var isCoreFunction = s_coreFunctions.Contains(name);
        if (isKeyword || isCoreFunction)
        {
            name += "_";
        }

        var maxLength = _options.MaxNameLength;
        if ((name.Length > maxLength) && _options.ShortenNames)
        {
            var hash = Fnv1a(name).ToString("x4", CultureInfo.InvariantCulture)[..4];
            name = name[..(maxLength - 5)] + "_" + hash;
        }

        var candidate = name;
        for (var i = 2; !_names.Add(candidate); i++)
        {
            var suffix = i.ToString(CultureInfo.InvariantCulture);
            var keepsLength = (name.Length + suffix.Length <= maxLength) || !_options.ShortenNames;
            candidate = (keepsLength ? name : name[..(maxLength - suffix.Length)]) + suffix;
        }

        if (candidate.Length > maxLength)
        {
            _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.NameTooLong, location, candidate, candidate.Length, maxLength));
        }
        else if (reportRename && (candidate != Sanitize(preferred)))
        {
            var reason = (candidate != name) ? "another generated symbol has its name"
                : isKeyword ? "it is a Pawn keyword"
                : isCoreFunction ? "it is a function of Pawn's core library"
                : $"Pawn keeps {maxLength} characters of a symbol";
            _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.IdentifierRenamed, location, preferred, candidate, reason));
        }

        return candidate;
    }

    private static uint Fnv1a(string text)
    {
        var hash = 2166136261u;
        foreach (var c in text)
        {
            hash = (hash ^ c) * 16777619u;
        }

        return (hash >> 16) ^ (hash & 0xFFFF);
    }

    // ------------------------------------------------------------------ layouts

    private sealed class UnsupportedException(string reason) : Exception(reason);

    private PawnTypeEntry? Entry(TypeAssignmentSymbol assignment)
    {
        if (_entries.TryGetValue(assignment, out var known))
        {
            return known;
        }

        if (!_building.Add(assignment))
        {
            throw new UnsupportedException($"'{assignment.Name}' is recursive, which has no fixed layout");
        }

        PawnTypeEntry? entry = null;
        try
        {
            if (assignment.Type is null || assignment.IsValueSet)
            {
                return null;
            }

            var layout = Build(assignment.Type, topLevel: true);
            var shortened = Prefix(assignment.Name, layout);
            var prefix = Allocate(shortened, assignment.Location, reportRename: false);
            if (prefix != Sanitize(assignment.Name))
            {
                var reason = (shortened != Sanitize(assignment.Name))
                    ? $"a shorter prefix keeps the type's constants within Pawn's {_options.MaxNameLength} characters"
                    : "another generated symbol has its name";
                _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.IdentifierRenamed, assignment.Location, assignment.Name, prefix, reason));
            }

            var candidate = new PawnTypeEntry(assignment, prefix) { Layout = layout };
            candidate.EncodeName = Allocate(prefix + "_encode", assignment.Location);
            candidate.DecodeName = Allocate(prefix + "_decode", assignment.Location);
            candidate.CellsName = Allocate(prefix + "_CELLS", assignment.Location);
            entry = candidate;
        }
        catch (UnsupportedException e)
        {
            _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.GenerationUnsupported, assignment.Location, assignment.QualifiedName, e.Message));
        }
        finally
        {
            _building.Remove(assignment);
        }

        _entries[assignment] = entry;
        return entry;
    }

    /// <summary>
    /// The type's name, or, when shortening is allowed, its capital initials once its longest constant would exceed
    /// the name limit. Without shortening, each name that would exceed it is reported where it is allocated.
    /// </summary>
    private string Prefix(string name, PawnLayout layout)
    {
        var sanitized = Sanitize(name);
        var suffixes = PawnConstantsEmitter.Collect(layout).Select(c => c.Suffix.Length).Append("_encode".Length);
        if (_options.Encoding == PawnEncoding.Uper)
        {
            suffixes = suffixes.Append("_MAX_SIZE_B".Length);
        }

        var longest = suffixes.Max();
        if ((sanitized.Length + longest <= _options.MaxNameLength) || !_options.ShortenNames)
        {
            return sanitized;
        }

        var initials = new string([.. sanitized.Where((c, i) => i == 0 || char.IsAsciiLetterUpper(c) || char.IsAsciiDigit(c))]);
        return initials.Length >= 2 ? initials : sanitized[..Math.Max(2, _options.MaxNameLength - longest)];
    }

    private PawnLayout Build(AsnType type, bool topLevel = false)
    {
        if (!topLevel && type.Reference is { } reference && type.OwnConstraints.IsEmpty && reference.Type is not null)
        {
            var target = Entry(reference) ?? throw new UnsupportedException($"it uses '{reference.Name}', which is not generated");
            return new ReferenceLayout(target);
        }

        return type.Kind switch
        {
            TypeKind.Boolean => new BooleanLayout(),
            TypeKind.Integer => BuildInteger(type),
            TypeKind.Enumerated => BuildEnumerated(type),
            TypeKind.Null => new NullLayout(),
            TypeKind.OctetString => BuildString(type, StringKind.Octets),
            TypeKind.BitString => BuildString(type, StringKind.Bits),
            TypeKind.CharacterString => BuildCharacterString(type),
            TypeKind.Sequence => BuildSequence(type),
            TypeKind.Choice => BuildChoice(type),
            TypeKind.SequenceOf => BuildSequenceOf(type),
            var kind => throw new UnsupportedException($"{kind} is not supported in Pawn"),
        };
    }

    /// <summary>
    /// Whether a range fits a 32-bit cell: a range with a negative or no lower bound as signed values,
    /// any other as unsigned ones.
    /// </summary>
    private static bool FitsCell(BigInteger? lower, BigInteger? upper) =>
        (lower is { } l && l.Sign >= 0)
            ? upper is null || upper <= uint.MaxValue
            : (lower is null || lower >= int.MinValue) && (upper is null || upper <= int.MaxValue);

    private IntegerLayout BuildInteger(AsnType type)
    {
        var values = NonExtensibleConstraints.Integer(type.Constraints);
        var perValues = PerVisibleConstraints.Integer(type.Constraints);
        var lower = values.LowerBound;
        var upper = values.UpperBound;
        IntegerLayout layout;
        if (lower is { } l && l.Sign >= 0)
        {
            var octets = upper is not { } u ? 0 : u <= byte.MaxValue ? 1 : u <= ushort.MaxValue ? 2 : u <= uint.MaxValue ? 4 : u <= ulong.MaxValue ? 8 : 0;
            layout = new IntegerLayout(octets > 0 ? IntegerForm.UnsignedFixed : IntegerForm.UnsignedVariable, octets, lower, upper)
            {
                PerValues = perValues,
            };
        }
        else
        {
            var octets = lower is { } sl && upper is { } su
                ? (sl >= sbyte.MinValue && su <= sbyte.MaxValue ? 1 : sl >= short.MinValue && su <= short.MaxValue ? 2 : sl >= int.MinValue && su <= int.MaxValue ? 4 : sl >= long.MinValue && su <= long.MaxValue ? 8 : 0)
                : 0;
            layout = new IntegerLayout(octets > 0 ? IntegerForm.SignedFixed : IntegerForm.SignedVariable, octets, lower, upper)
            {
                PerValues = perValues,
            };
        }

        if (layout.Octets == 8 || !FitsCell(lower, upper))
        {
            throw new UnsupportedException($"the INTEGER range {values} does not fit a 32-bit cell");
        }

        // UPER encodes the PER-visible root, which an extensible constraint can widen past what OER sees.
        if (_options.Encoding == PawnEncoding.Uper && !FitsCell(perValues.LowerBound, perValues.UpperBound))
        {
            throw new UnsupportedException($"the INTEGER root {perValues.Root} does not fit a 32-bit cell");
        }

        return layout;
    }

    private static EnumeratedLayout BuildEnumerated(AsnType type)
    {
        var items = new List<EnumeratedItem>();
        foreach (var item in type.EnumItems)
        {
            if (item.Value < int.MinValue || item.Value > int.MaxValue)
            {
                throw new UnsupportedException($"the ENUMERATED value {item.Value} does not fit a 32-bit cell");
            }

            items.Add(new EnumeratedItem(item.Name, (long)item.Value, item.IsExtension));
        }

        return new EnumeratedLayout(items, type.IsExtensible);
    }

    private static (long Minimum, long Maximum, bool IsFixed) Sizes(AsnType type)
    {
        var sizes = NonExtensibleConstraints.Size(type.Constraints);
        if (sizes.UpperBound is not { } upper)
        {
            throw new UnsupportedException("a size without an upper bound has no fixed layout");
        }

        if (upper > 65535)
        {
            throw new UnsupportedException($"a size of up to {upper} is too large for a script's memory");
        }

        var lower = sizes.LowerBound ?? BigInteger.Zero;
        return ((long)lower, (long)upper, lower == upper);
    }

    private static StringLayout BuildString(AsnType type, StringKind kind)
    {
        if (type.ContainedType is not null)
        {
            throw new UnsupportedException("contents constraints are not supported in Pawn");
        }

        var (minimum, maximum, isFixed) = Sizes(type);
        return new StringLayout(kind, minimum, maximum, isFixed) { PerSizes = PerVisibleConstraints.Size(type.Constraints) };
    }

    private static StringLayout BuildCharacterString(AsnType type)
    {
        switch (type.StringKind)
        {
            case CharacterStringKind.IA5 or CharacterStringKind.Visible or CharacterStringKind.Numeric or CharacterStringKind.Printable:
                {
                    var (minimum, maximum, isFixed) = Sizes(type);
                    return new StringLayout(StringKind.KnownMultiplierCharacters, minimum, maximum, isFixed)
                    {
                        PerSizes = PerVisibleConstraints.Size(type.Constraints),
                        Alphabet = Alphabet(type),
                    };
                }

            case CharacterStringKind.Utf8:
                {
                    var (_, maximum, _) = Sizes(type);
                    return new StringLayout(StringKind.Utf8Characters, 0, maximum * 4, isFixed: false);
                }

            default:
                throw new UnsupportedException($"{type.StringKind} strings are not supported in Pawn");
        }
    }

    /// <summary>The effective permitted alphabet of a known-multiplier string (X.691 30.5): repertoire and PER-visible FROM.</summary>
    private static PawnAlphabet Alphabet(AsnType type)
    {
        var repertoire = IntegerSet.Empty;
        foreach (var code in CharacterRepertoire.SmallAlphabet(type.StringKind) ?? [])
        {
            repertoire = repertoire.Union(IntegerSet.Single(code));
        }

        var visible = PerVisibleConstraints.Alphabet(type.Constraints);
        var characters = visible is null ? repertoire : visible.Intersect(repertoire);
        return new PawnAlphabet([.. characters.Intervals.Select(i => ((long)i.Min!.Value, (long)i.Max!.Value))]);
    }

    private SequenceLayout BuildSequence(AsnType type)
    {
        var roots = type.Components.Where(c => c.ExtensionAdditionIndex < 0 && !c.IsInRootPart2)
            .Concat(type.Components.Where(c => c.ExtensionAdditionIndex < 0 && c.IsInRootPart2));
        var fields = new List<SequenceField>();
        var offset = 0;
        foreach (var component in roots)
        {
            var presence = component.Presence switch
            {
                Presence.Optional => FieldPresence.Optional,
                Presence.Default => FieldPresence.Default,
                _ => FieldPresence.Required,
            };
            var defaultNumber = DefaultNumber(component.DefaultValue);
            if ((presence == FieldPresence.Default) && (defaultNumber is null))
            {
                // Only a one-cell default can be compared on encode and filled in on decode, as COER requires.
                throw new UnsupportedException($"the DEFAULT of '{component.Name}' is supported only for INTEGER, BOOLEAN and ENUMERATED values that fit a cell");
            }

            var field = new SequenceField(component.Name, presence, Build(component.Type), defaultNumber);
            if (field.HasPresenceCell)
            {
                field.PresenceOffset = offset++;
            }

            field.ValueOffset = offset;
            offset += field.Layout.Cells;
            fields.Add(field);
        }

        var layout = new SequenceLayout(fields, type.IsExtensible);
        if (layout.PreambleBits > 32)
        {
            throw new UnsupportedException("more than 32 OPTIONAL and DEFAULT components are not supported in Pawn");
        }

        return layout;
    }

    private static long? DefaultNumber(AsnValue? value) => value switch
    {
        IntegerValue i when i.Value >= int.MinValue && i.Value <= uint.MaxValue => (long)i.Value,
        BooleanValue b => b.Value ? 1 : 0,
        EnumeratedValue e when e.Number >= int.MinValue && e.Number <= int.MaxValue => (long)e.Number,
        _ => null,
    };

    private ChoiceLayout BuildChoice(AsnType type)
    {
        var alternatives = new List<ChoiceAlternative>();
        foreach (var component in type.Components.Where(c => c.ExtensionAdditionIndex < 0))
        {
            if (component.Type.Tags.IsEmpty)
            {
                throw new UnsupportedException($"the untagged CHOICE alternative '{component.Name}' is not supported in Pawn");
            }

            var tag = component.Type.Tags[0].Tag;
            if (tag.Number >= 63)
            {
                throw new UnsupportedException($"the tag number {tag.Number} of '{component.Name}' needs more than one octet");
            }

            var octet = (byte)(((byte)tag.Class << 6) | tag.Number);
            alternatives.Add(new ChoiceAlternative(component.Name, alternatives.Count, octet, Build(component.Type)));
        }

        if (alternatives.Count == 0)
        {
            throw new UnsupportedException("a CHOICE needs at least one root alternative");
        }

        return new ChoiceLayout(alternatives, type.IsExtensible);
    }

    private SequenceOfLayout BuildSequenceOf(AsnType type)
    {
        var (minimum, maximum, _) = Sizes(type);
        var element = Build(type.ElementType ?? throw new UnsupportedException("SEQUENCE OF without an element type"));
        var layout = new SequenceOfLayout(minimum, maximum, element) { PerSizes = PerVisibleConstraints.Size(type.Constraints) };
        if (layout.Cells > 65535)
        {
            throw new UnsupportedException($"{layout.Cells} cells are too many for a script's memory");
        }

        return layout;
    }

    // ------------------------------------------------------------------ emission

    private PawnFile EmitModule(ModuleSymbol module)
    {
        var w = new PawnWriter();
        w.Line($"/* Generated by DotAsn {Version} from the ASN.1 module {module.Name}. Do not edit. */");
        var uper = _options.Encoding == PawnEncoding.Uper;
        var core = uper ? UperCoreFileName : CoreFileName;
        w.Line(uper
            ? "/* Unaligned PER (UPER) encoders and decoders over value layouts, through the natives of " + core + ". */"
            : "/* Canonical OER (COER) encoders and decoders over value layouts, see " + core + ". */");
        w.Line();
        var guard = "_" + Sanitize(module.Name) + "_included";
        w.Line($"#if defined {guard}");
        w.Line("    #endinput");
        w.Line("#endif");
        w.Line($"#define {guard}");
        w.Line();
        w.Line($"#include \"{core}\"");
        foreach (var other in ReferencedModules(module))
        {
            w.Line($"#include \"{FileName(other)}\"");
        }

        EmitValueConstants(w, module);

        foreach (var assignment in module.TypeAssignments)
        {
            if (_entries.GetValueOrDefault(assignment) is not { } entry)
            {
                continue;
            }

            w.Line();
            w.Line($"/* ---- {assignment.Name} */");
            w.Line();
            new PawnConstantsEmitter(w, Allocate).Emit(entry);
            if (uper && PawnUperEmitter.MaxBits(entry.Layout!) is { } maxBits)
            {
                w.Line($"const {Allocate(entry.Prefix + "_MAX_SIZE_B", assignment.Location)} = {Literal((maxBits + 7) / 8)}; // The largest UPER encoding, in octets.");
            }

            w.Line();
            if (uper)
            {
                new PawnUperEmitter(w).EmitEncode(entry);
                w.Line();
                new PawnUperEmitter(w).EmitDecode(entry);
            }
            else
            {
                new PawnCodeEmitter(w).EmitEncode(entry);
                w.Line();
                new PawnCodeEmitter(w).EmitDecode(entry);
            }
        }

        return new PawnFile(FileName(module), w.ToString());
    }

    /// <summary>
    /// The module's INTEGER and BOOLEAN value assignments as constants, such as a version a script reports.
    /// A constant costs a script nothing unless it is used. Other values have no Pawn constant and are reported.
    /// </summary>
    private void EmitValueConstants(PawnWriter w, ModuleSymbol module)
    {
        var constants = new List<string>();
        foreach (var va in module.ValueAssignments)
        {
            if (va.IsParameterized || va.Type is null)
            {
                continue;
            }

            switch (va.Value)
            {
                case IntegerValue i when (va.Type.Kind == TypeKind.Integer) && (i.Value >= int.MinValue) && (i.Value <= uint.MaxValue):
                    constants.Add($"const {Allocate(va.Name, va.Location)} = {Literal(i.Value)};");
                    break;
                case IntegerValue when va.Type.Kind == TypeKind.Integer:
                    _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.GenerationUnsupported, va.Location, va.Name, "the value does not fit a 32-bit cell"));
                    break;
                case BooleanValue b:
                    constants.Add($"const {Allocate(va.Name, va.Location)} = {(b.Value ? "true" : "false")};");
                    break;
                default:
                    _diagnostics.Add(Diagnostic.Create(DiagnosticCatalog.GenerationUnsupported, va.Location, va.Name, "only INTEGER and BOOLEAN values become Pawn constants"));
                    break;
            }
        }

        if (constants.Count == 0)
        {
            return;
        }

        w.Line();
        w.Line("/* ---- Values */");
        w.Line();
        foreach (var constant in constants)
        {
            w.Line(constant);
        }
    }

    private IEnumerable<ModuleSymbol> ReferencedModules(ModuleSymbol module)
    {
        var referenced = new SortedDictionary<string, ModuleSymbol>(StringComparer.Ordinal);
        foreach (var assignment in module.TypeAssignments)
        {
            if (_entries.GetValueOrDefault(assignment)?.Layout is { } layout)
            {
                Collect(layout);
            }
        }

        return referenced.Values;

        void Collect(PawnLayout layout)
        {
            switch (layout)
            {
                case ReferenceLayout r:
                    if (r.Target.Assignment.Module != module)
                    {
                        referenced[r.Target.Assignment.Module.Name] = r.Target.Assignment.Module;
                    }

                    break;
                case SequenceLayout s:
                    foreach (var f in s.Fields)
                    {
                        Collect(f.Layout);
                    }

                    break;
                case ChoiceLayout c:
                    foreach (var a in c.Alternatives)
                    {
                        Collect(a.Layout);
                    }

                    break;
                case SequenceOfLayout so:
                    Collect(so.Element);
                    break;
            }
        }
    }

    internal static string Literal(BigInteger value)
    {
        if (value == int.MinValue)
        {
            return "cellmin";
        }

        if (value >= int.MinValue && value <= int.MaxValue)
        {
            return value.ToString(CultureInfo.InvariantCulture);
        }

        return "0x" + ((uint)value).ToString("X8", CultureInfo.InvariantCulture);
    }

    internal static string Literal(long value) => Literal(new BigInteger(value));
}
