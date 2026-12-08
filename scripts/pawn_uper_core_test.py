#!/usr/bin/env python3
"""Test the reference UPER core of the Pawn host runner on its own, without Pawn.

The cases in test-vectors/pawn/uper_core.json are runs of bit, octet and whole-number operations, each with an ASN.1 type and value
whose UPER encoding they give. The test first checks every case's bytes against DotAsn's UPER encoder,
so no expected byte is written by hand. It then runs the operations on scripts/pawn_uper_core.c:

- written, they must give the case's bytes, completed to whole octets;
- read back from those bytes, they must give the same values and leave only zero padding;
- and the core's limits hold: a full stream, input that ends early, and bit counts outside 0 to 32.

So a failure of scripts/pawn_vectors.py --encoding uper with this test passing points at the generated Pawn,
not at the core.

usage: python3 scripts/pawn_uper_core_test.py
"""
import json
import os
import subprocess
import sys
import tempfile

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
CLI = os.path.join(ROOT, "src", "Asn1.Cli", "bin", "Debug", "net10.0", "asn1.dll")
CASES = os.path.join(ROOT, "test-vectors", "pawn", "uper_core.json")

LIMITS = """
static int check_limits(void) {
    int failed = 0;
    uint8_t bytes[2];
    uper_core_stream_t stream;
    uint32_t value = 0;

    uper_core_init_writer(&stream, bytes, 1);
    failed |= expect(uper_core_put_bits(&stream, 0xFF, 8) == UPER_CORE_OK, "a full octet fits one octet");
    failed |= expect(uper_core_put_bits(&stream, 1, 1) == UPER_CORE_ERROR_FULL, "a bit beyond the capacity is refused");
    failed |= expect(stream.length_bits == 8, "a refused write leaves the stream as it was");
    failed |= expect(uper_core_put_bits(&stream, 0, 0) == UPER_CORE_OK, "no bits always fit");

    uper_core_init_writer(&stream, bytes, 2);
    failed |= expect(uper_core_put_bits(&stream, 0, 33) == UPER_CORE_ERROR_INVALID, "33 bits are refused");
    failed |= expect(uper_core_put_bits(&stream, 0, -1) == UPER_CORE_ERROR_INVALID, "a negative count is refused");
    failed |= expect(uper_core_put_bits(&stream, 0xFFFFFFFF, 3) == UPER_CORE_OK, "only the low bits are written");
    failed |= expect(bytes[0] == 0xE0, "the low bits of a wide value");

    uper_core_init_writer(&stream, bytes, 2);
    failed |= expect(uper_core_complete(&stream) == 0, "an empty encoding is no octets");
    failed |= expect(uper_core_put_bits(&stream, 1, 1) == UPER_CORE_OK && uper_core_complete(&stream) == 1, "one bit takes an octet");

    bytes[0] = 0;
    uper_core_init_reader(&stream, bytes, 1);
    failed |= expect(uper_core_get_bits(&stream, &value, 0) == UPER_CORE_OK, "no bits read from the zero octet of an empty encoding");
    uper_core_init_reader(&stream, bytes, 0);
    failed |= expect(uper_core_get_bits(&stream, &value, 0) == UPER_CORE_OK, "no bits read from no octets");
    failed |= expect(uper_core_get_bits(&stream, &value, 1) == UPER_CORE_ERROR_INVALID, "no bit to read from no octets");

    bytes[0] = 0xA5;
    uper_core_init_reader(&stream, bytes, 1);
    failed |= expect(uper_core_get_bits(&stream, &value, 33) == UPER_CORE_ERROR_INVALID, "reading 33 bits is refused");
    failed |= expect(uper_core_get_bits(&stream, &value, 4) == UPER_CORE_OK && value == 0xA, "the first four bits");
    value = 0x12345678;
    failed |= expect(uper_core_get_bits(&stream, &value, 5) == UPER_CORE_ERROR_INVALID, "input that ends early");
    failed |= expect(value == 0x12345678, "a refused read leaves the value as it was");
    failed |= expect(uper_core_get_bits(&stream, &value, 4) == UPER_CORE_OK && value == 0x5, "the rest after a refusal");
    failed |= expect(uper_core_get_bits(&stream, &value, 0) == UPER_CORE_OK && value == 0, "no bits read as zero");

    int32_t number = 99;
    uper_core_init_writer(&stream, bytes, 2);
    failed |= expect(uper_core_put_whole_number(&stream, 21, -10, 20) == UPER_CORE_ERROR_INVALID, "above a signed range");
    failed |= expect(uper_core_put_whole_number(&stream, -11, -10, 20) == UPER_CORE_ERROR_INVALID, "below a signed range");
    failed |= expect(uper_core_put_whole_number(&stream, 0, 1, (int32_t)0xFFFFFFFF) == UPER_CORE_ERROR_INVALID, "below an unsigned range");
    failed |= expect(uper_core_put_whole_number(&stream, 6, 7, 7) == UPER_CORE_ERROR_INVALID, "beside a single value");
    failed |= expect(stream.length_bits == 0, "a refused whole number writes nothing");

    bytes[0] = 0xF8;
    uper_core_init_reader(&stream, bytes, 1);
    failed |= expect(uper_core_get_whole_number(&stream, &number, -10, 20) == UPER_CORE_ERROR_INVALID, "an offset beyond the range");
    failed |= expect(number == 99, "a refused read leaves the value as it was");
    return failed;
}
"""


def dotasn_uper(spec, type_name, value):
    encoded = subprocess.run(
        ["dotnet", CLI, "encode", "--quiet", "-t", type_name, "-f", "uper", "--value", json.dumps(value), spec],
        capture_output=True, text=True,
    )
    return encoded.stdout.strip().lower() if encoded.returncode == 0 else None


def cell(number):
    """A whole number as the 32-bit cell that holds it, as C source."""
    return f"(int32_t)0x{number & 0xFFFFFFFF:08X}U"


def c_bytes(data):
    return "{" + ", ".join(f"0x{b:02X}" for b in data) + "}" if data else "{0}"


def case_function(index, case):
    expected = bytes.fromhex(case["hex"])
    lines = [
        f"static int check_case_{index}(void) {{",
        "    int failed = 0;",
        "    uint8_t bytes[64];",
        f"    uint8_t expected[] = {c_bytes(expected)};",
        "    uper_core_stream_t stream;",
        "    uint32_t value = 0;",
        "    int32_t number = 0;",
        "    (void)number;",
        "    uper_core_init_writer(&stream, bytes, sizeof(bytes));",
    ]
    for op in case["ops"]:
        if op[0] == "whole":
            lines.append(f"    failed |= expect(uper_core_put_whole_number(&stream, {cell(op[1])}, {cell(op[2])}, {cell(op[3])}) == UPER_CORE_OK, \"write\");")
        elif op[0] == "bits":
            lines.append(f"    failed |= expect(uper_core_put_bits(&stream, {op[1]}U, {op[2]}) == UPER_CORE_OK, \"write\");")
        else:
            for byte in bytes.fromhex(op[1]):
                lines.append(f"    failed |= expect(uper_core_put_bits(&stream, 0x{byte:02X}U, 8) == UPER_CORE_OK, \"write\");")
    lines += [
        "    {",
        "        const size_t octets = uper_core_complete(&stream);",
        f"        failed |= expect(octets == {len(expected)}U, \"octets of the complete encoding\");",
        f"        failed |= expect(memcmp(bytes, expected, {len(expected)}) == 0, \"bytes of the complete encoding\");",
        "    }",
        f"    uper_core_init_reader(&stream, expected, {len(expected)});",
    ]
    for op in case["ops"]:
        if op[0] == "whole":
            lines.append(f"    failed |= expect((uper_core_get_whole_number(&stream, &number, {cell(op[2])}, {cell(op[3])}) == UPER_CORE_OK) && (number == {cell(op[1])}), \"read\");")
        elif op[0] == "bits":
            lines.append(f"    failed |= expect((uper_core_get_bits(&stream, &value, {op[2]}) == UPER_CORE_OK) && (value == {op[1]}U), \"read\");")
        else:
            for byte in bytes.fromhex(op[1]):
                lines.append(f"    failed |= expect((uper_core_get_bits(&stream, &value, 8) == UPER_CORE_OK) && (value == 0x{byte:02X}U), \"read\");")
    lines += [
        "    {",
        "        const size_t left = stream.length_bits - stream.position_bits;",
        "        failed |= expect(left < 8, \"only padding is left\");",
        "        failed |= expect((uper_core_get_bits(&stream, &value, (int)left) == UPER_CORE_OK) && (value == 0), \"the padding is zero\");",
        "    }",
        "    return failed;",
        "}",
        "",
    ]
    return "\n".join(lines)


def main():
    vectors = json.load(open(CASES))
    spec = os.path.join(ROOT, vectors["spec"])
    proven = True
    for case in vectors["cases"]:
        produced = dotasn_uper(spec, case["type"], case["value"])
        # An empty encoding: DotAsn sends the zero octet of X.691 11.1.3, the core no octets, as asn1scc does.
        if (produced == "00") and (case["hex"] == ""):
            continue
        if produced != case["hex"].lower():
            proven = False
            print(f"{case['type']}: the case says {case['hex']}, DotAsn's UPER encoder gives {produced}")
    if not proven:
        return 1

    source = ["#include <stdint.h>", "#include <stdio.h>", "#include <string.h>", '#include "pawn_uper_core.h"', "",
              "static int expect(int condition, const char* what) {",
              "    if (!condition) {",
              '        printf("failed: %s\\n", what);',
              "    }",
              "    return condition ? 0 : 1;",
              "}", ""]
    source.append(LIMITS)
    for index, case in enumerate(vectors["cases"]):
        source.append(case_function(index, case))
    source.append("int main(void) {")
    source.append("    int failed = check_limits();")
    for index, case in enumerate(vectors["cases"]):
        source.append(f"    if (check_case_{index}() != 0) {{ printf(\"case {case['type']} failed\\n\"); failed = 1; }}")
    source += ["    return failed;", "}", ""]

    work = tempfile.mkdtemp(prefix="pawn_uper_core_")
    test_source = os.path.join(work, "core_test.c")
    with open(test_source, "w") as handle:
        handle.write("\n".join(source))
    program = os.path.join(work, "core_test")
    scripts = os.path.join(ROOT, "scripts")
    subprocess.run(
        ["gcc", "-std=c11", "-Wall", "-Wextra", "-Werror", f"-I{scripts}", "-o", program, test_source,
         os.path.join(scripts, "pawn_uper_core.c")],
        check=True,
    )
    ran = subprocess.run([program], capture_output=True, text=True)
    print(ran.stdout, end="")
    print(f"uper core: {len(vectors['cases'])} cases proven by DotAsn, " + ("passed" if ran.returncode == 0 else "FAILED"))
    return ran.returncode


if __name__ == "__main__":
    sys.exit(main())
