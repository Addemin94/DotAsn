/* DotAsn UPER native API for Pawn: the natives that generated encoders and decoders call, and their helpers.
 *
 * Encodings are unaligned PER (UPER, X.691) on 32-bit cells. The host owns the bit packing: it provides
 * the six natives below over streams it creates, and decides what a finished stream is for.
 * A stream is a handle. Encoders append to it, decoders consume from it, bit by bit.
 *
 * The host also completes an encoding: it pads the last octet with zero bits.
 * An encoding of no bits at all is no octets, as asn1scc and asn1tools send it, or one zero octet
 * as X.691 11.1.3 says. The generated decoders accept both, since they read no bits for such a value.
 *
 * Octet, bit and character strings live inside the value layout as packed bytes,
 * four to a cell with the first byte in the cell's most significant byte,
 * the same order as Pawn's own packed strings.
 *
 * Every native returns UPER_OK or a negative result. The values follow the convention of 0 for success
 * and negative values for failures, so a host may map them onto its own result codes one to one.
 * Every helper returns false when a native fails or the input is not valid UPER.
 */

#if defined _dotasn_uper_included
    #endinput
#endif
#define _dotasn_uper_included

const UPER_OK = 0;              // Success.
const UPER_ERROR_INVALID = -3;  // An argument out of range, an unknown stream, or input that ends early.
const UPER_ERROR_FULL = -5;     // The stream has no room for what an encoder appends.

/* Appends the low bit_count bits of value to stream, the most significant first. bit_count is 0 to 32. */
native uper_put_bits(stream, value, bit_count);

/* Reads bit_count bits from stream into the low bits of value, the first read the most significant,
 * and clears the bits above them. bit_count is 0 to 32. */
native uper_get_bits(stream, &value, bit_count);

/* Appends octet_count bytes of a cell array, starting at byte byte_offset, in packed order. */
native uper_put_octets(stream, const data[], byte_offset, octet_count);

/* Reads octet_count bytes from stream into a cell array, starting at byte byte_offset, in packed order,
 * leaving the array's other bytes as they were. */
native uper_get_octets(stream, data[], byte_offset, octet_count);

/* Appends a constrained whole number (X.691 11.5): value - lower in the fewest bits that hold upper - lower.
 * A range whose lower bound is above its upper bound as signed cells is a range of unsigned cells.
 * A value outside the range gives UPER_ERROR_INVALID. */
native uper_put_whole_number(stream, value, lower, upper);

/* Reads a constrained whole number into value, UPER_ERROR_INVALID when it lies outside the range. */
native uper_get_whole_number(stream, &value, lower, upper);

/* Unsigned comparison of two cells, for values above cellmax. */
stock bool:uper_unsigned_less_or_equal(first, second) {
    return (first ^ cellmin) <= (second ^ cellmin);
}

/* Byte number byte_offset of a value layout, counted from the layout's first cell. */
stock uper_layout_byte(const value[], byte_offset) {
    return (value[byte_offset >>> 2] >>> (24 - ((byte_offset & 3) << 3))) & 0xFF;
}

stock uper_set_layout_byte(value[], byte_offset, byte) {
    new shift = 24 - ((byte_offset & 3) << 3);
    new cell_index = byte_offset >>> 2;
    value[cell_index] = (value[cell_index] & ~(0xFF << shift)) | ((byte & 0xFF) << shift);
}

/* The fewest octets that hold an unsigned value, at least one. */
stock uper_unsigned_octets(value) {
    if ((value & 0xFF000000) != 0) {
        return 4;
    }
    if ((value & 0x00FF0000) != 0) {
        return 3;
    }
    if ((value & 0x0000FF00) != 0) {
        return 2;
    }
    return 1;
}

/* The fewest octets that hold a value in two's complement. */
stock uper_signed_octets(value) {
    if ((value >= -128) && (value <= 127)) {
        return 1;
    }
    if ((value >= -32768) && (value <= 32767)) {
        return 2;
    }
    if ((value >= -8388608) && (value <= 8388607)) {
        return 3;
    }
    return 4;
}

/* An unconstrained length determinant (X.691 11.9.3.6, 11.9.3.7), up to 16383. */
stock bool:uper_put_length(stream, count) {
    if ((count < 0) || (count > 16383)) {
        return false;
    }
    if (count < 128) {
        return uper_put_bits(stream, count, 8) == UPER_OK;
    }
    return uper_put_bits(stream, 0x8000 | count, 16) == UPER_OK;
}

stock bool:uper_get_length(stream, &count) {
    new first;
    if (uper_get_bits(stream, first, 8) != UPER_OK) {
        return false;
    }
    if ((first & 0x80) == 0) {
        count = first;
        return true;
    }
    if ((first & 0xC0) != 0x80) {
        return false; // Fragments of 16K items and more, too large for a script.
    }
    new second;
    if (uper_get_bits(stream, second, 8) != UPER_OK) {
        return false;
    }
    count = ((first & 0x3F) << 8) | second;
    return true;
}

/* A semi-constrained whole number (X.691 11.7): the offset from the lower bound, unsigned, in the fewest octets. */
stock bool:uper_put_semi(stream, offset) {
    new octets = uper_unsigned_octets(offset);
    return uper_put_length(stream, octets) && (uper_put_bits(stream, offset, octets * 8) == UPER_OK);
}

stock bool:uper_get_semi(stream, &offset) {
    new octets;
    if (!uper_get_length(stream, octets) || (octets < 1) || (octets > 4)) {
        return false;
    }
    return uper_get_bits(stream, offset, octets * 8) == UPER_OK;
}

/* An unconstrained whole number (X.691 11.8): two's complement in the fewest octets.
 * A cell that holds an unsigned value above cellmax takes a leading zero octet. */
stock bool:uper_put_unconstrained(stream, value, bool:unsigned_cell) {
    if (unsigned_cell && (value < 0)) {
        return uper_put_length(stream, 5) && (uper_put_bits(stream, 0, 8) == UPER_OK)
            && (uper_put_bits(stream, value, 32) == UPER_OK);
    }
    new octets = uper_signed_octets(value);
    return uper_put_length(stream, octets) && (uper_put_bits(stream, value, octets * 8) == UPER_OK);
}

stock bool:uper_get_unconstrained(stream, &value, bool:unsigned_cell) {
    new octets;
    if (!uper_get_length(stream, octets)) {
        return false;
    }
    if (unsigned_cell && (octets == 5)) {
        new leading;
        if ((uper_get_bits(stream, leading, 8) != UPER_OK) || (leading != 0)) {
            return false;
        }
        return uper_get_bits(stream, value, 32) == UPER_OK;
    }
    if ((octets < 1) || (octets > 4) || (uper_get_bits(stream, value, octets * 8) != UPER_OK)) {
        return false;
    }
    if (octets < 4) {
        new shift = 32 - (octets * 8);
        value = (value << shift) >> shift;
    }
    return !(unsigned_cell && (value < 0));
}

/* A normally small non-negative whole number (X.691 11.6). */
stock bool:uper_put_small(stream, number) {
    if (number < 64) {
        return uper_put_bits(stream, number, 7) == UPER_OK;
    }
    return (uper_put_bits(stream, 1, 1) == UPER_OK) && uper_put_semi(stream, number);
}

stock bool:uper_get_small(stream, &number) {
    new large;
    if (uper_get_bits(stream, large, 1) != UPER_OK) {
        return false;
    }
    if (large == 0) {
        return uper_get_bits(stream, number, 6) == UPER_OK;
    }
    return uper_get_semi(stream, number);
}

/* The first bit_count bits of a value layout's bytes, from byte byte_offset on. */
stock bool:uper_put_layout_bits(stream, const value[], byte_offset, bit_count) {
    new whole = bit_count >>> 3;
    new rest = bit_count & 7;
    if ((whole > 0) && (uper_put_octets(stream, value, byte_offset, whole) != UPER_OK)) {
        return false;
    }
    if (rest == 0) {
        return true;
    }
    return uper_put_bits(stream, uper_layout_byte(value, byte_offset + whole) >>> (8 - rest), rest) == UPER_OK;
}

stock bool:uper_get_layout_bits(stream, value[], byte_offset, bit_count) {
    new whole = bit_count >>> 3;
    new rest = bit_count & 7;
    if ((whole > 0) && (uper_get_octets(stream, value, byte_offset, whole) != UPER_OK)) {
        return false;
    }
    if (rest == 0) {
        return true;
    }
    new last;
    if (uper_get_bits(stream, last, rest) != UPER_OK) {
        return false;
    }
    uper_set_layout_byte(value, byte_offset + whole, last << (8 - rest));
    return true;
}

/* Skips the extension additions of a SEQUENCE (X.691 19.7 to 19.9): their presence bit-map, then each open type. */
stock bool:uper_skip_extensions(stream) {
    new large;
    new count;
    if (uper_get_bits(stream, large, 1) != UPER_OK) {
        return false;
    }
    if (large == 0) {
        if (uper_get_bits(stream, count, 6) != UPER_OK) {
            return false;
        }
        count++;
    } else if (!uper_get_length(stream, count)) {
        return false;
    }
    new present = 0;
    for (new index = 0; index < count; index++) {
        new bit;
        if (uper_get_bits(stream, bit, 1) != UPER_OK) {
            return false;
        }
        present += bit;
    }
    for (new index = 0; index < present; index++) {
        new octets;
        if (!uper_get_length(stream, octets)) {
            return false;
        }
        for (new skipped = 0; skipped < octets; skipped++) {
            new ignored;
            if (uper_get_bits(stream, ignored, 8) != UPER_OK) {
                return false;
            }
        }
    }
    return true;
}
