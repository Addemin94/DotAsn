using System.Text.Json;
using System.Text.RegularExpressions;
using Asn1.CodeGen.Pawn;
using Asn1.Diagnostics;
using Asn1.Semantics;
using Xunit;

namespace Asn1.CodeGenTests;

/// <summary>
/// Tests of the Pawn generator's output. The generated encoders and decoders are compiled with pawncc and run against
/// the OER vectors by <c>scripts/pawn_vectors.py</c>, which needs a Pawn 4 toolchain.
/// </summary>
public partial class PawnGeneratorTests
{
    private static readonly string[] s_specs =
    [
        "samples/telemetry/telemetry.asn",
        "samples/basic/basic.asn",
        "samples/recursive-types/tree.asn",
        "samples/constraints/constraints.asn",
        "samples/extensibility/extensibility.asn",
        "samples/protocol-messages/sensor-protocol.asn",
        "test-vectors/corpus/asn1tools/all_types.asn",
        "test-vectors/corpus/asn1tools/zforce.asn",
        "test-vectors/corpus/dotasn/primitives.asn",
    ];

    public static TheoryData<string> Specs() => [.. s_specs];

    // The corpora name some types beyond Pawn's limit, so their generation shortens names.
    private static readonly PawnGeneratorOptions s_shortened = new() { ShortenNames = true };

    private static PawnGenerationResult Generate(string asn, PawnGeneratorOptions? options = null) =>
        PawnGenerator.Generate(Asn1Compilation.Create([new SourceText("test.asn", asn)]), options);

    private static string Module(PawnGenerationResult result) =>
        Assert.Single(result.Files, f => f.Path is not (PawnGenerator.CoreFileName or PawnGenerator.ManifestFileName)).Content;

    [GeneratedRegex(@"^const (\w+) =|^stock bool:(\w+)\(", RegexOptions.Multiline)]
    private static partial Regex Symbols();

    [Theory]
    [MemberData(nameof(Specs))]
    public void GeneratesEveryModuleDeterministicallyWithinPawnNameLimits(string spec)
    {
        var compilation = Asn1Compilation.Create([new SourceText(spec, File.ReadAllText(Path.Combine(GeneratedAssembly.Root, spec)))]);
        var first = PawnGenerator.Generate(compilation, s_shortened);
        var second = PawnGenerator.Generate(compilation, s_shortened);

        Assert.Equal(first.Files.Select(f => f.Content), second.Files.Select(f => f.Content));
        Assert.Single(first.Files, f => f.Path == PawnGenerator.CoreFileName);
        Assert.Single(first.Files, f => f.Path == PawnGenerator.ManifestFileName);
        Assert.Equal(compilation.Modules.Length + 2, first.Files.Length);
        Assert.All(first.Files, f => Assert.DoesNotContain("\r", f.Content, StringComparison.Ordinal));

        var symbols = first.Files.Where(f => f.Path.EndsWith(".inc", StringComparison.Ordinal) && f.Path != PawnGenerator.CoreFileName)
            .SelectMany(f => Symbols().Matches(f.Content))
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToList();
        Assert.All(symbols, s => Assert.True(s.Length <= 31, $"'{s}' is longer than Pawn's 31 characters"));
        Assert.Equal(symbols.Count, symbols.Distinct(StringComparer.Ordinal).Count());

        using var manifest = JsonDocument.Parse(first.Files.Single(f => f.Path == PawnGenerator.ManifestFileName).Content);
        Assert.Equal("COER", manifest.RootElement.GetProperty("encoding").GetString());
    }

    [Fact]
    public void LaysOutASequenceWithPresenceCellsAndBoundedContent()
    {
        var module = Module(Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Report ::= SEQUENCE {
                id      INTEGER (0..255),
                label   IA5String (SIZE (0..10)) OPTIONAL,
                samples SEQUENCE (SIZE (1..4)) OF INTEGER (-100..100)
            }
            END
            """));

        Assert.Contains("const Report_CELLS = 11;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_id = 0;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_label_PRESENT = 1;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_label_LENGTH = 2;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_label = 3;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_label_MAX = 10;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_samples_COUNT = 6;", module, StringComparison.Ordinal);
        Assert.Contains("const Report_samples = 7;", module, StringComparison.Ordinal);
        Assert.Contains("stock bool:Report_encode(const value[], buffer{}, &position, capacity, base = 0)", module, StringComparison.Ordinal);
        Assert.Contains("stock bool:Report_decode(value[], const buffer{}, &position, length, base = 0)", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ChoosesTheOerIntegerFormFromTheRange()
    {
        var module = Module(Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Byte ::= INTEGER (0..255)
            Word ::= INTEGER (0..4294967295)
            Small ::= INTEGER (-1000..10000)
            Open ::= INTEGER
            END
            """));

        Assert.Contains("oer_put_unsigned_in(buffer, position, capacity, value[base], 1, 0, 255)", module, StringComparison.Ordinal);
        Assert.Contains("oer_put_uint(buffer, position, capacity, value[base], 4)", module, StringComparison.Ordinal);
        Assert.Contains("oer_put_signed_in(buffer, position, capacity, value[base], 2, -1000, 10000)", module, StringComparison.Ordinal);
        Assert.Contains("oer_put_varint(buffer, position, capacity, value[base])", module, StringComparison.Ordinal);
    }

    [Fact]
    public void LeavesOutADefaultValueAndRejectsItWhenDecoding()
    {
        var module = Module(Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Config ::= SEQUENCE { interval INTEGER (10..86400) DEFAULT 900 }
            END
            """));

        Assert.Contains("(value[base] != 0) && (value[base + 1] != 900)", module, StringComparison.Ordinal);
        Assert.Contains("if (value[base + 1] == 900) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("value[base + 1] = 900;", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ReportsTypesOutsideThePawnSubset()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Blob ::= OCTET STRING
            Huge ::= INTEGER (0..18446744073709551615)
            Tree ::= SEQUENCE { children SEQUENCE (SIZE (0..2)) OF Tree }
            Uses ::= SEQUENCE { blob Blob }
            Fine ::= BOOLEAN
            END
            """);

        var unsupported = result.Diagnostics.Where(d => d.Descriptor == DiagnosticCatalog.GenerationUnsupported).Select(d => d.Message).ToList();
        Assert.Contains(unsupported, m => m.Contains("'M.Blob'", StringComparison.Ordinal) && m.Contains("upper bound", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("'M.Huge'", StringComparison.Ordinal) && m.Contains("32-bit cell", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("'M.Tree'", StringComparison.Ordinal) && m.Contains("recursive", StringComparison.Ordinal));
        Assert.Contains(unsupported, m => m.Contains("'M.Uses'", StringComparison.Ordinal) && m.Contains("not generated", StringComparison.Ordinal));
        Assert.Contains("stock bool:Fine_encode(", Module(result), StringComparison.Ordinal);
    }

    private const string LongNames = """
        M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
        NetworkInterfaceConfigurationValue ::= SEQUENCE {
            interfaceNumber        INTEGER (1..65535),
            maximumTransferOctets  INTEGER (0..4294967295)
        }
        END
        """;

    [Fact]
    public void ShortensSymbolsThatPawnWouldTruncate()
    {
        var result = Generate(LongNames, s_shortened);

        var module = Module(result);
        Assert.Contains("stock bool:NICV_encode(", module, StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.IdentifierRenamed);
        Assert.All(Symbols().Matches(module), m => Assert.True(m.Value.Length - "const  =".Length <= 31 || m.Value.StartsWith("stock", StringComparison.Ordinal)));
    }

    [Fact]
    public void ReferencesAGeneratedTypeByCallingItsFunctions()
    {
        var module = Module(Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Position ::= SEQUENCE { latitude INTEGER (-900000000..900000000), longitude INTEGER (-1800000000..1800000000) }
            Fix ::= SEQUENCE { time INTEGER (0..4294967295), position Position }
            END
            """));

        Assert.Contains("if (!Position_encode(value, buffer, position, capacity, base + 1)) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("if (!Position_decode(value, buffer, position, length, base + 1)) { return false; }", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ShipsTheOerCore()
    {
        var core = PawnGenerator.Core();
        Assert.Contains("#define _dotasn_oer_included", core, StringComparison.Ordinal);
        Assert.Contains("stock bool:oer_put_length(", core, StringComparison.Ordinal);
        Assert.Contains("stock bool:oer_skip_extensions(", core, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ UPER

    private static readonly PawnGeneratorOptions s_uper = new() { Encoding = PawnEncoding.Uper };

    private static PawnGenerationResult GenerateUper(string asn) =>
        PawnGenerator.Generate(Asn1Compilation.Create([new SourceText("test.asn", asn)]), s_uper);

    private static string UperModule(PawnGenerationResult result) =>
        Assert.Single(result.Files, f => f.Path is not (PawnGenerator.UperCoreFileName or PawnGenerator.ManifestFileName)).Content;

    [Theory]
    [MemberData(nameof(Specs))]
    public void GeneratesUperForEveryModuleDeterministicallyWithinPawnNameLimits(string spec)
    {
        var compilation = Asn1Compilation.Create([new SourceText(spec, File.ReadAllText(Path.Combine(GeneratedAssembly.Root, spec)))]);
        var first = PawnGenerator.Generate(compilation, s_uper with { ShortenNames = true });
        var second = PawnGenerator.Generate(compilation, s_uper with { ShortenNames = true });

        Assert.Equal(first.Files.Select(f => f.Content), second.Files.Select(f => f.Content));
        Assert.Single(first.Files, f => f.Path == PawnGenerator.UperCoreFileName);
        Assert.DoesNotContain(first.Files, f => f.Path == PawnGenerator.CoreFileName);
        Assert.All(first.Files.Where(f => f.Path.EndsWith(".inc", StringComparison.Ordinal) && f.Path != PawnGenerator.UperCoreFileName),
            f => Assert.DoesNotContain("oer_", f.Content, StringComparison.Ordinal));

        var symbols = first.Files.Where(f => f.Path.EndsWith(".inc", StringComparison.Ordinal) && f.Path != PawnGenerator.UperCoreFileName)
            .SelectMany(f => Symbols().Matches(f.Content))
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .ToList();
        Assert.All(symbols, s => Assert.True(s.Length <= 31, $"'{s}' is longer than Pawn's 31 characters"));

        using var manifest = JsonDocument.Parse(first.Files.Single(f => f.Path == PawnGenerator.ManifestFileName).Content);
        Assert.Equal("UPER", manifest.RootElement.GetProperty("encoding").GetString());
    }

    [Fact]
    public void EncodesAConstrainedIntegerWithOneNativeCallThatChecksItsRange()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Level ::= INTEGER (-10..20)
            END
            """));

        Assert.Contains("stock bool:Level_encode(stream, const value[], base = 0)", module, StringComparison.Ordinal);
        Assert.Contains("if (uper_put_whole_number(stream, value[base], -10, 20) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("if (uper_get_whole_number(stream, value[base], -10, 20) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.DoesNotContain("uper_unsigned_less_or_equal", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ValueAssignmentsOfIntegersAndBooleansBecomeConstants()
    {
        const string Schema = """
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            revision INTEGER ::= 3
            lowest INTEGER ::= -2147483648
            largest INTEGER (0..4294967295) ::= 4294967295
            tooLarge INTEGER ::= 4294967296
            enabled BOOLEAN ::= TRUE
            greeting UTF8String ::= "hi"
            Reading ::= SEQUENCE { value INTEGER (0..255) }
            END
            """;
        foreach (var result in new[] { Generate(Schema), GenerateUper(Schema) })
        {
            var module = Assert.Single(result.Files, f => f.Path == "M.inc").Content;
            Assert.Contains("const revision = 3;", module, StringComparison.Ordinal);
            Assert.Contains("const lowest = cellmin;", module, StringComparison.Ordinal);
            Assert.Contains("const largest = 0xFFFFFFFF;", module, StringComparison.Ordinal);
            Assert.Contains("const enabled = true;", module, StringComparison.Ordinal);
            Assert.DoesNotContain("tooLarge", module, StringComparison.Ordinal);
            Assert.DoesNotContain("greeting", module, StringComparison.Ordinal);
            Assert.True(module.IndexOf("const revision", StringComparison.Ordinal) < module.IndexOf("Reading_CELLS", StringComparison.Ordinal), "values come before the types");
            Assert.Contains(result.Diagnostics, d => d.Descriptor.Id == "ASN7002" && d.Message.Contains("'tooLarge'", StringComparison.Ordinal));
            Assert.Contains(result.Diagnostics, d => d.Descriptor.Id == "ASN7002" && d.Message.Contains("'greeting'", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void GivesTheLargestUperEncodingOfEachBoundedType()
    {
        var result = GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Level ::= INTEGER (-10..20)
            Flag ::= BOOLEAN
            Nothing ::= NULL
            Reading ::= SEQUENCE { centi INTEGER (-5500..15000), note OCTET STRING (SIZE (0..3)) OPTIONAL }
            Free ::= INTEGER
            Levels ::= SEQUENCE (SIZE (1..4)) OF Level
            Pick ::= CHOICE { small INTEGER (0..255), flag BOOLEAN }
            Name ::= UTF8String (SIZE (1..100))
            Essay ::= UTF8String (SIZE (1..20000))
            END
            """);
        var module = UperModule(result);

        // Range bits (X.691 11.5), a presence bit, a length range, an unconstrained length and octets (11.8, 11.9).
        Assert.Contains("const Level_MAX_SIZE_B = 1;", module, StringComparison.Ordinal);
        Assert.Contains("const Flag_MAX_SIZE_B = 1;", module, StringComparison.Ordinal);
        Assert.Contains("const Nothing_MAX_SIZE_B = 0;", module, StringComparison.Ordinal);
        Assert.Contains("const Reading_MAX_SIZE_B = 6;", module, StringComparison.Ordinal);
        Assert.Contains("const Free_MAX_SIZE_B = 5;", module, StringComparison.Ordinal);
        Assert.Contains("const Levels_MAX_SIZE_B = 3;", module, StringComparison.Ordinal);
        Assert.Contains("const Pick_MAX_SIZE_B = 2;", module, StringComparison.Ordinal);
        // Up to 4 octets a character, so 400 octets and a two-octet length.
        Assert.Contains("const Name_MAX_SIZE_B = 402;", module, StringComparison.Ordinal);

        // A length of 16384 octets or more is fragmented, which the generated code does not write.
        Assert.DoesNotContain("Essay_MAX_SIZE_B", module, StringComparison.Ordinal);

        using var manifest = JsonDocument.Parse(result.Files.Single(f => f.Path == PawnGenerator.ManifestFileName).Content);
        var types = manifest.RootElement.GetProperty("types");
        Assert.Equal(6, types.GetProperty("M.Reading").GetProperty("maxSize").GetInt32());
        Assert.False(types.GetProperty("M.Essay").TryGetProperty("maxSize", out _));
    }

    [Fact]
    public void NumbersChoiceAlternativesInCanonicalTagOrder()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS ::= BEGIN
            Pick ::= CHOICE {
                late  [2] INTEGER (0..1),
                early [0] BOOLEAN
            }
            END
            """));

        // 'late' is defined first, index cell 0, but its tag sorts second, so it is sent as index 1.
        Assert.Matches(@"case 0: \{\n\s+if \(uper_put_bits\(stream, 1, 1\)", module);
        Assert.Matches(@"case 1: \{\n\s+if \(uper_put_bits\(stream, 0, 1\)", module);
    }

    [Fact]
    public void SendsAnExtensionBitBeforeTheIndexOfAnExtensibleEnumeration()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Mode ::= ENUMERATED { off(0), on(5), ..., boost(9) }
            END
            """));

        Assert.Matches(@"case 5: \{\n\s+if \(uper_put_bits\(stream, 1, 2\)", module);
        Assert.Contains("if (!uper_put_small(stream, 0)) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("case 0: { value[base] = 9; }", module, StringComparison.Ordinal);
    }

    [Fact]
    public void EncodesAPermittedAlphabetByIndexWhenItsCodesDoNotFitTheBits()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Digits ::= NumericString (SIZE (1..8))
            END
            """));

        // NumericString has 11 characters, so 4 bits, and '9' (57) needs an index.
        Assert.Contains("if (uper_put_whole_number(stream, length0, 1, 8) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("else if ((character2 >= 48) && (character2 <= 57)) { code3 = character2 - 47; }", module, StringComparison.Ordinal);
        Assert.Contains("if (uper_put_bits(stream, code3, 4) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
    }

    [Fact]
    public void InlinesSimpleTypesAndEncodesAnIndexValuedEnumerationAsAWholeNumber()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Celsius ::= INTEGER (-128..127)
            Severity ::= ENUMERATED { warning (0), critical (1) }
            Alarm ::= SEQUENCE {
                severity Severity,
                reading  Celsius
            }
            END
            """));

        Assert.Contains("if (uper_put_whole_number(stream, value[base], 0, 1) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("if (uper_put_whole_number(stream, value[base + 1], -128, 127) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.Contains("if (uper_get_whole_number(stream, value[base], 0, 1) != UPER_OK) { return false; }", module, StringComparison.Ordinal);
        Assert.DoesNotContain("Severity_encode(stream, value", module, StringComparison.Ordinal);
        Assert.DoesNotContain("Celsius_encode(stream, value", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ShipsTheUperNativeApi()
    {
        var core = PawnGenerator.Core(PawnEncoding.Uper);
        Assert.Contains("#define _dotasn_uper_included", core, StringComparison.Ordinal);
        Assert.Contains("const UPER_OK = 0;", core, StringComparison.Ordinal);
        Assert.Contains("native uper_put_bits(stream, value, bit_count);", core, StringComparison.Ordinal);
        Assert.Contains("native uper_get_bits(stream, &value, bit_count);", core, StringComparison.Ordinal);
        Assert.Contains("native uper_put_octets(stream, const data[], byte_offset, octet_count);", core, StringComparison.Ordinal);
        Assert.Contains("native uper_get_octets(stream, data[], byte_offset, octet_count);", core, StringComparison.Ordinal);
        Assert.Contains("native uper_put_whole_number(stream, value, lower, upper);", core, StringComparison.Ordinal);
        Assert.Contains("native uper_get_whole_number(stream, &value, lower, upper);", core, StringComparison.Ordinal);
        Assert.Equal(6, Regex.Count(core, @"^native ", RegexOptions.Multiline));
    }

    [Fact]
    public void LeavesOutTheCoreWhenTheHostProvidesItButStillIncludesIt()
    {
        var result = PawnGenerator.Generate(
            Asn1Compilation.Create([new SourceText("test.asn", """
                M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
                Reading ::= SEQUENCE { value INTEGER (0..1000) }
                END
                """)]),
            new PawnGeneratorOptions { Encoding = PawnEncoding.Uper, IncludeCore = false });

        Assert.DoesNotContain(result.Files, f => f.Path == PawnGenerator.UperCoreFileName);
        var module = Assert.Single(result.Files, f => f.Path == "M.inc").Content;
        Assert.Contains($"#include \"{PawnGenerator.UperCoreFileName}\"", module, StringComparison.Ordinal);
    }

    [Fact]
    public void ListsTheTypesEachTypeUsesInTheManifest()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Limits  ::= SEQUENCE { low INTEGER (0..100), high INTEGER (0..100) }
            Level   ::= ENUMERATED { low, high }
            Alarm   ::= SEQUENCE { level Level, limits Limits, history SEQUENCE (SIZE (1..2)) OF Limits }
            Reading ::= SEQUENCE { value INTEGER (0..1000) }
            END
            """);

        using var manifest = JsonDocument.Parse(result.Files.Single(f => f.Path == PawnGenerator.ManifestFileName).Content);
        var types = manifest.RootElement.GetProperty("types");
        string[] Uses(string type) => [.. types.EnumerateObject().Single(t => t.Name.EndsWith(type, StringComparison.Ordinal))
            .Value.GetProperty("uses").EnumerateArray().Select(u => u.GetString()!)];

        var alarmUses = Uses("Alarm");
        Assert.Equal(2, alarmUses.Length);
        Assert.Contains(alarmUses, u => u.EndsWith("Limits", StringComparison.Ordinal));
        Assert.Empty(Uses("Reading"));
        Assert.Empty(Uses("Limits"));
    }

    [Fact]
    public void RefusesEveryNameLongerThanTheLimitByDefault()
    {
        var result = Generate(LongNames);

        var tooLong = result.Diagnostics.Where(d => d.Descriptor == DiagnosticCatalog.NameTooLong).Select(d => d.Message).ToList();
        Assert.Contains(tooLong, m => m.Contains("'NetworkInterfaceConfigurationValue_encode' is 41 characters, longer than the limit of 31", StringComparison.Ordinal));
        Assert.Contains(tooLong, m => m.Contains("'NetworkInterfaceConfigurationValue_maximumTransferOctets'", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.IdentifierRenamed);
        Assert.True(result.Diagnostics.Any(d => d.IsError));
    }

    [Fact]
    public void KeepsFullNamesWithinALongerLimit()
    {
        var result = Generate(LongNames, new PawnGeneratorOptions { MaxNameLength = 63 });

        Assert.DoesNotContain(result.Diagnostics, d => d.IsError);
        Assert.Contains("stock bool:NetworkInterfaceConfigurationValue_encode(", Module(result), StringComparison.Ordinal);
    }

    [Fact]
    public void ShortensWithinAShorterLimit()
    {
        var result = Generate(LongNames, new PawnGeneratorOptions { MaxNameLength = 20, ShortenNames = true });

        Assert.DoesNotContain(result.Diagnostics, d => d.IsError);
        Assert.All(Symbols().Matches(Module(result)), m =>
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            Assert.True(name.Length <= 20, $"'{name}' is longer than 20 characters");
        });
    }

    [Fact]
    public void RejectsALimitTooShortToShortenInto()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            Generate(LongNames, new PawnGeneratorOptions { MaxNameLength = PawnGenerator.MinMaxNameLength - 1 }));
    }

    // ------------------------------------------------------------------ review findings

    [Fact]
    public void BoundsChecksOfTheOerCoreCannotOverflow()
    {
        var core = PawnGenerator.Core();
        Assert.DoesNotContain("(position + ", core, StringComparison.Ordinal);
        Assert.Contains("(count > (length - position))", core, StringComparison.Ordinal);
        Assert.Contains("(bitmap_octets > (length - position))", core, StringComparison.Ordinal);
        Assert.Contains("(addition_octets > (length - position))", core, StringComparison.Ordinal);
    }

    [Fact]
    public void AFixedSizeStringWithAnExtensibleSizeRefusesAnyOtherDecodedLength()
    {
        var module = UperModule(GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Fx ::= OCTET STRING (SIZE (4)) (SIZE (4, ...))
            END
            """));

        Assert.Matches(@"if \(length\d+ != 4\) \{ return false; \}", module);
    }

    [Fact]
    public void AnExtensibleIntegerWhoseUperRootPassesACellIsReported()
    {
        var result = GenerateUper("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Big ::= INTEGER (0..4294967296, ...)
            Fine ::= BOOLEAN
            END
            """);

        Assert.Contains(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.GenerationUnsupported
            && d.Message.Contains("'M.Big'", StringComparison.Ordinal) && d.Message.Contains("root", StringComparison.Ordinal));
        Assert.Contains("stock bool:Fine_encode(", UperModule(result), StringComparison.Ordinal);
    }

    [Fact]
    public void AWholeStringOrListNamesItsFirstDataCellData()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Name ::= IA5String (SIZE (1..20))
            List ::= SEQUENCE (SIZE (1..3)) OF INTEGER (0..7)
            END
            """);

        var module = Module(result);
        Assert.Contains("const Name_DATA = 1;", module, StringComparison.Ordinal);
        Assert.Contains("const List_DATA = 1;", module, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.IdentifierRenamed);
    }

    [Fact]
    public void AShortenedUperPrefixLeavesRoomForTheLargestEncodingConstant()
    {
        var result = PawnGenerator.Generate(
            Asn1Compilation.Create([new SourceText("test.asn", """
                M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
                TelemetryReportMessageXy ::= SEQUENCE { id INTEGER (0..7) }
                END
                """)]),
            new PawnGeneratorOptions { Encoding = PawnEncoding.Uper, ShortenNames = true });

        Assert.Contains("const TRMX_MAX_SIZE_B = 1;", UperModule(result), StringComparison.Ordinal);
    }

    [Fact]
    public void SelectedModulesBringTheModulesTheyUseTypesFrom()
    {
        var result = PawnGenerator.Generate(
            Asn1Compilation.Create([new SourceText("test.asn", """
                A DEFINITIONS AUTOMATIC TAGS ::= BEGIN
                IMPORTS Item FROM B;
                Holder ::= SEQUENCE { item Item }
                END
                B DEFINITIONS AUTOMATIC TAGS ::= BEGIN
                Item ::= INTEGER (0..9)
                END
                """)]),
            new PawnGeneratorOptions { Modules = new HashSet<string>(StringComparer.Ordinal) { "A" } });

        var paths = result.Files.Select(f => f.Path).ToList();
        Assert.Contains("A.inc", paths);
        Assert.Contains("B.inc", paths);
    }

    [Fact]
    public void ADefaultOutsideIntegersBooleansAndEnumerationsIsReported()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            Flags ::= SEQUENCE { flags BIT STRING (SIZE (8)) DEFAULT '00'H }
            END
            """);

        Assert.Contains(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.GenerationUnsupported
            && d.Message.Contains("'M.Flags'", StringComparison.Ordinal) && d.Message.Contains("DEFAULT", StringComparison.Ordinal));
    }

    [Fact]
    public void APrefixRenamedByACollisionIsReportedOnceByItsAsn1Name()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            NetworkConfig ::= SEQUENCE { aVeryLongFieldNameThatNeedsShortening INTEGER (0..7) }
            NodeCount ::= SEQUENCE { anotherVeryLongFieldNameToShortenIt INTEGER (0..7) }
            END
            """, s_shortened);

        var renames = result.Diagnostics.Where(d => d.Descriptor == DiagnosticCatalog.IdentifierRenamed).Select(d => d.Message).ToList();
        Assert.Single(renames, m => m.Contains("'NodeCount' is generated as 'NC2'", StringComparison.Ordinal));
        Assert.DoesNotContain(renames, m => m.StartsWith("'NC'", StringComparison.Ordinal));
    }

    [Fact]
    public void AValueNamedLikeAPawnCoreFunctionIsRenamed()
    {
        var result = Generate("""
            M DEFINITIONS AUTOMATIC TAGS ::= BEGIN
            min INTEGER ::= 3
            END
            """);

        Assert.Contains("const min_ = 3;", Module(result), StringComparison.Ordinal);
        Assert.Contains(result.Diagnostics, d => d.Descriptor == DiagnosticCatalog.IdentifierRenamed
            && d.Message.Contains("core library", StringComparison.Ordinal));
    }
}
