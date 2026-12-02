/*
 * The reference UPER core for Pawn hosts: the bit packing behind the natives of dotasn_uper.inc.
 * It knows bits and octets only. Everything UPER means by them is in the generated Pawn.
 * The host runner of scripts/pawn_vectors.py uses it, and scripts/pawn_uper_core_test.py tests it on its own.
 */
#ifndef PAWN_UPER_CORE_H
#define PAWN_UPER_CORE_H

#include <stddef.h>
#include <stdint.h>

#define UPER_CORE_OK            0
#define UPER_CORE_ERROR_INVALID (-3)
#define UPER_CORE_ERROR_FULL    (-5)

#define UPER_CORE_MAX_BITS_PER_CALL 32

typedef struct {
    uint8_t* bytes;
    size_t capacity_bits;
    size_t length_bits;
    size_t position_bits;
} uper_core_stream_t;

/* A stream to encode into, with room for capacity_octets octets, all of them cleared. */
void uper_core_init_writer(uper_core_stream_t* stream, uint8_t* bytes, size_t capacity_octets);

/* A stream to decode from length_octets octets. */
void uper_core_init_reader(uper_core_stream_t* stream, uint8_t* bytes, size_t length_octets);

/* Appends the low bit_count bits of value, the most significant first. */
int uper_core_put_bits(uper_core_stream_t* stream, uint32_t value, int bit_count);

/* Reads bit_count bits into the low bits of value, clearing the bits above them. */
int uper_core_get_bits(uper_core_stream_t* stream, uint32_t* value, int bit_count);

/*
 * A constrained whole number (X.691 11.5): value - lower in the fewest bits that hold upper - lower.
 * A range with lower above upper as signed numbers is a range of unsigned cells, such as 1 to 0xFFFFFFFF.
 * A value outside the range is refused, encoding and decoding alike.
 */
int uper_core_put_whole_number(uper_core_stream_t* stream, int32_t value, int32_t lower, int32_t upper);
int uper_core_get_whole_number(uper_core_stream_t* stream, int32_t* value, int32_t lower, int32_t upper);

/*
 * The octets of the complete encoding: the bits written, padded with zero bits to a whole octet.
 * An encoding of no bits is no octets, as asn1scc and asn1tools send it.
 * X.691 11.1.3 sends one zero octet instead, and a decoder accepts both.
 */
size_t uper_core_complete(const uper_core_stream_t* stream);

#endif
