# Using DotAsn from Pawn

This guide takes you from an ASN.1 specification to encoding and decoding messages in a Pawn 4 script with 32-bit
cells. The encoding is canonical OER (COER, X.696), so DotAsn, or any other OER decoder, decodes the messages from
the same specification. Unaligned PER (UPER, X.691) through six natives of the host is the other choice,
see section 6. The design is in
[ADR 0007](decisions/0007-pawn-generation.md).

## 1. Generate

```sh
asn1 generate-pawn specs/measurements.asn --output generated
```

This writes:

* one include file per ASN.1 module, e.g. `Measurements.inc`, with the layout constants and an encoder and decoder
  per type;
* `dotasn_oer.inc`, the OER core the module files include;
* `dotasn-pawn-layout.json`, the layouts as JSON, for tools and tests (`--no-manifest` leaves it out).
  Each type lists the types it uses in `uses`, directly and by ASN.1 name,
  so a tool can tell which types a set of types depends on without parsing ASN.1.

`--no-core` leaves out the core file. The module files still include it, so it must be on the include path,
for example when a host declares the natives of the UPER core itself and ships the file with them.

Types outside the Pawn subset are reported as ASN7002 and left out. The subset is listed in the ADR.

**Values.** An INTEGER or BOOLEAN value assignment becomes a constant of the same name,
before the module's types, so a specification can give a script a number such as its revision:

```asn1
revision INTEGER ::= 3
```

```pawn
const revision = 3;
```

A constant costs a script nothing unless it uses it. An INTEGER beyond 32 bits, and any other kind of value,
is reported as ASN7002 and left out.

DotAsn Studio's Pawn tab runs the same generator in the browser, with the same options.

**Names.** Pawn keeps the first `sNAMEMAX` characters of a symbol, 31 in a stock toolchain,
which the compiler and the runtime share. A generated name longer than that is the error ASN7004,
listed for every such name, and nothing is written. Shorten the ASN.1 names, the type's or a field's,
until every name fits, since the names a schema chooses are the names a script reads.

* `--max-name-length <n>` sets the limit, for a toolchain built with another `sNAMEMAX`. It is at least 8.
* `--shorten-names` shortens instead: a type's prefix to its capital initials, `NetworkInterfaceConfigurationValue`
  to `NICV`, and any other name to its start and a hash, each reported as ASN7001.

## 2. Fill a value layout

Pawn has no structures, so a value lives in a cell array, at offsets the generated constants name.
For this specification:

```asn1
Reading ::= SEQUENCE {
    channel     INTEGER (0..255),
    level       INTEGER (-1000..1000)
}

ReadingLog ::= SEQUENCE {
    startTime   INTEGER (0..4294967295),
    readings    SEQUENCE (SIZE (1..8)) OF Reading,
    label       IA5String (SIZE (0..12)) OPTIONAL
}
```

the generator writes constants such as:

```pawn
const ReadingLog_CELLS = 23;
const ReadingLog_startTime = 0;
const ReadingLog_readings_COUNT = 1;
const ReadingLog_readings = 2;
const ReadingLog_readings_STRIDE = 2;
const ReadingLog_label_PRESENT = 18;
const ReadingLog_label_LENGTH = 19;
const ReadingLog_label = 20;
```

and a script fills a layout like this:

```pawn
new log[ReadingLog_CELLS];
log[ReadingLog_startTime] = 1700000000;
log[ReadingLog_readings_COUNT] = 2;
log[ReadingLog_readings + (1 * ReadingLog_readings_STRIDE) + Reading_level] = 213;
```

* **OPTIONAL and DEFAULT components** have a `_PRESENT` cell. The encoder leaves out a DEFAULT component whose value is the default.
  A DEFAULT is supported on INTEGER, BOOLEAN and ENUMERATED components. On another type it is ASN7002.
* **Strings** have a `_LENGTH` cell unless their size is fixed, and their bytes are packed, four to a cell, with the
  first byte in the most significant byte. This is the order of Pawn's own packed strings.
* **SEQUENCE OF** has a `_COUNT` cell, then the items, `_STRIDE` cells apart.
* **A whole type that is a string or a SEQUENCE OF** names its first data cell `_DATA`, such as `Name_DATA`.
* **CHOICE** has a `_CHOICE` cell holding the chosen alternative's `_CHOSEN` constant, followed by that alternative's value.
* **ENUMERATED** values are constants such as `ReportingMode_onChange`.
* **Values above 2^31 - 1** of an unsigned type, such as `INTEGER (0..4294967295)`, are stored in the cell's 32 bits.

## 3. Encode and decode

```pawn
#include "Measurements.inc"

new payload{48};
new position = 0;
if (!ReadingLog_encode(log, payload, position, sizeof payload)) {
    // The value is outside its constraints, or the buffer is too small.
}

new decoded[ReadingLog_CELLS];
new read = 0;
if (!ReadingLog_decode(decoded, payload, read, position)) {
    // The input is not valid COER for the type.
}
```

* Every function takes an optional `base`, the cell where the value starts, and the generated code uses it to encode nested types.
* Encoders send no extension additions, and decoders skip them.
* **Byte order.** A native function that takes the packed message from a script receives cells.
  The first byte of the message is the most significant byte of the first cell, so on a little-endian host the
  native swaps the bytes of each cell.

## 4. Size

Every generated function is `stock`, so a script only pays for the encoders and decoders it calls.
Compile with `pawncc -d0 -O3`: it removes the debug information and uses Pawn's packed opcodes,
which in practice halves the bytecode.
As a guide, an encoder of three fields takes about 0.7 KB with the core helpers it uses.

## 5. Testing

`scripts/pawn_vectors.py` runs the OER vectors through the generated code, compiled with pawncc and run in the
Pawn 4 virtual machine:

```sh
python3 scripts/pawn_vectors.py --pawncc path/to/pawncc --pawn-source path/to/pawn-4.1 --pawncc-options="-d0 -O3"
```

`--pawn-source` is a Pawn 4 source tree, for the host runner (`scripts/pawn_runner.c`) and `console.inc`.

## 6. UPER through a host's natives

`--encoding uper` generates unaligned PER (UPER, X.691) encoders and decoders over the same value layouts:

```sh
asn1 generate-pawn specs/measurements.asn --encoding uper --output generated
```

This writes `dotasn_uper.inc` instead of `dotasn_oer.inc`. The generated code no longer packs bytes itself:
it works on a **stream handle**, and six natives that the host provides do the bit packing.

```pawn
const UPER_OK = 0;
const UPER_ERROR_INVALID = -3;  // An argument out of range, an unknown stream, or input that ends early.
const UPER_ERROR_FULL = -5;     // The stream has no room for what an encoder appends.

native uper_put_bits(stream, value, bit_count);              // The low bit_count bits, the most significant first.
native uper_get_bits(stream, &value, bit_count);             // Into the low bits, the bits above cleared.
native uper_put_octets(stream, const data[], byte_offset, octet_count);
native uper_get_octets(stream, data[], byte_offset, octet_count);
native uper_put_whole_number(stream, value, lower, upper);  // value - lower in the fewest bits for the range.
native uper_get_whole_number(stream, &value, lower, upper);  // UPER_ERROR_INVALID outside the range.
```

* `bit_count` is 0 to 32. Octets are read from and written to a cell array in packed order, the layout's own order.
* A whole-number range whose lower bound is above its upper bound as signed cells, such as `1, 0xFFFFFFFF`,
  is a range of unsigned cells. The natives check the range, so a constrained INTEGER or length costs one call.
* Everything else UPER means is in the generated code and the helpers of `dotasn_uper.inc`:
  semi-constrained and unconstrained whole numbers, unconstrained lengths, preambles, CHOICE indexes in canonical
  tag order, permitted alphabets, and skipping a SEQUENCE's extension additions.
* The result values follow the convention of 0 for success and negative values for failures,
  so a host can map them onto its own result codes one to one.

**Sizes.** Each type gets `<Type>_MAX_SIZE_B`, the largest UPER encoding of a value in octets,
worked out from its constraints with the rules the generated encoder follows, for a host or a script
to size a stream or a store by. A type with a part the generated code cannot bound, a length of 16384 or more,
which UPER fragments, gets none. The layout manifest gives the same value as `maxSize`.
`<Type>_CELLS` remains the size of a decoded value, the cells of its layout.

A script encodes and decodes like this, with streams the host gives it:

```pawn
if (!ReadingLog_encode(stream, log)) {
    // The value is outside its constraints, or the stream is full.
}

new decoded[ReadingLog_CELLS];
if (!ReadingLog_decode(stream, decoded)) {
    // The input is not valid UPER for the type.
}
```

**The host's part.** The host creates streams and decides what a finished one is for, for example handing it to
a transport. It completes an encoding by padding the last octet with zero bits. An encoding of no bits at all is
no octets, as asn1scc and asn1tools send it, where X.691 11.1.3 sends one zero octet. The generated decoders accept
both, since they read no bits for such a value. A decoder does not check that it read all of its input,
which is the host's to check when it matters.

**Testing.** Two layers, so a failure points at either the host's bit packing or the generated code:

* `scripts/pawn_uper_core_test.py` tests the reference core, `scripts/pawn_uper_core.c`, on its own, without Pawn.
  Its cases, `test-vectors/pawn/uper_core.json`, are runs of bits, octets and whole numbers, each with an ASN.1 type and value whose
  UPER encoding DotAsn must give, so no expected byte is written by hand. It also checks the core's limits.
* `scripts/pawn_vectors.py --encoding uper` runs the UPER vectors through the generated code, in the host runner,
  which then provides the natives over the reference core (`scripts/pawn_uper_natives.c`).

```sh
python3 scripts/pawn_uper_core_test.py
python3 scripts/pawn_vectors.py --encoding uper --pawncc path/to/pawncc --pawn-source path/to/pawn-4.1
```

A host with its own natives, such as a device built on another UPER runtime, runs the same vectors
against those natives to show that they behave like the reference core.
