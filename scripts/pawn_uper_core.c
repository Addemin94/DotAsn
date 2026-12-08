#include "pawn_uper_core.h"

#include <string.h>

#define BITS_PER_OCTET 8U

void uper_core_init_writer(uper_core_stream_t* stream, uint8_t* bytes, size_t capacity_octets) {
    memset(bytes, 0, capacity_octets);
    stream->bytes = bytes;
    stream->capacity_bits = capacity_octets * BITS_PER_OCTET;
    stream->length_bits = 0;
    stream->position_bits = 0;
}

void uper_core_init_reader(uper_core_stream_t* stream, uint8_t* bytes, size_t length_octets) {
    stream->bytes = bytes;
    stream->capacity_bits = length_octets * BITS_PER_OCTET;
    stream->length_bits = length_octets * BITS_PER_OCTET;
    stream->position_bits = 0;
}

int uper_core_put_bits(uper_core_stream_t* stream, uint32_t value, int bit_count) {
    if ((bit_count < 0) || (bit_count > UPER_CORE_MAX_BITS_PER_CALL)) {
        return UPER_CORE_ERROR_INVALID;
    }
    if ((stream->capacity_bits - stream->length_bits) < (size_t)bit_count) {
        return UPER_CORE_ERROR_FULL;
    }
    for (int bit = bit_count - 1; bit >= 0; bit--) {
        const size_t at = stream->length_bits;
        const uint8_t mask = (uint8_t)(0x80U >> (at % BITS_PER_OCTET));
        if (((value >> bit) & 1U) != 0U) {
            stream->bytes[at / BITS_PER_OCTET] |= mask;
        } else {
            stream->bytes[at / BITS_PER_OCTET] &= (uint8_t)~mask;
        }
        stream->length_bits++;
    }
    return UPER_CORE_OK;
}

int uper_core_get_bits(uper_core_stream_t* stream, uint32_t* value, int bit_count) {
    if ((bit_count < 0) || (bit_count > UPER_CORE_MAX_BITS_PER_CALL)) {
        return UPER_CORE_ERROR_INVALID;
    }
    if ((stream->length_bits - stream->position_bits) < (size_t)bit_count) {
        return UPER_CORE_ERROR_INVALID;
    }
    uint32_t result = 0;
    for (int bit = 0; bit < bit_count; bit++) {
        const size_t at = stream->position_bits;
        const uint32_t set = (stream->bytes[at / BITS_PER_OCTET] >> (7U - (at % BITS_PER_OCTET))) & 1U;
        result = (result << 1) | set;
        stream->position_bits++;
    }
    *value = result;
    return UPER_CORE_OK;
}

/* The offset of the range's largest value, which the number of bits follows. */
static uint32_t range_span(const int32_t lower, const int32_t upper) {
    return (uint32_t)upper - (uint32_t)lower;
}

static int bits_for_span(uint32_t span) {
    int bits = 0;
    while (span != 0U) {
        bits++;
        span >>= 1;
    }
    return bits;
}

static int in_range(const int32_t value, const int32_t lower, const int32_t upper) {
    if (lower <= upper) {
        return (value >= lower) && (value <= upper);
    }
    return ((uint32_t)value >= (uint32_t)lower) && ((uint32_t)value <= (uint32_t)upper);
}

int uper_core_put_whole_number(uper_core_stream_t* stream, int32_t value, int32_t lower, int32_t upper) {
    if (!in_range(value, lower, upper)) {
        return UPER_CORE_ERROR_INVALID;
    }
    return uper_core_put_bits(stream, (uint32_t)value - (uint32_t)lower, bits_for_span(range_span(lower, upper)));
}

int uper_core_get_whole_number(uper_core_stream_t* stream, int32_t* value, int32_t lower, int32_t upper) {
    const uint32_t span = range_span(lower, upper);
    uint32_t offset = 0;
    const int result = uper_core_get_bits(stream, &offset, bits_for_span(span));
    if (result != UPER_CORE_OK) {
        return result;
    }
    if (offset > span) {
        return UPER_CORE_ERROR_INVALID;
    }
    *value = (int32_t)((uint32_t)lower + offset);
    return UPER_CORE_OK;
}

size_t uper_core_complete(const uper_core_stream_t* stream) {
    return (stream->length_bits + (BITS_PER_OCTET - 1)) / BITS_PER_OCTET;
}
