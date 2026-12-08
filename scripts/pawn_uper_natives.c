/*
 * The natives of dotasn_uper.inc over the reference core, for the host runner.
 *
 * uper_put_bits, uper_get_bits, uper_put_octets and uper_get_octets are the profile's natives.
 * The uper_test_* natives are the runner's own: they create streams and read results,
 * the part a device does with its own natives, for example by handing a finished stream to a transport.
 */
#include <stdint.h>
#include <string.h>

#include "amx.h"
#include "pawn_uper_core.h"

#define STREAM_COUNT           4
#define STREAM_CAPACITY_OCTETS 4096
#define BYTES_PER_CELL         4

typedef struct {
    int in_use;
    uper_core_stream_t core;
    uint8_t buffer[STREAM_CAPACITY_OCTETS];
} host_stream_t;

static host_stream_t m_streams[STREAM_COUNT];

static host_stream_t* stream_of_handle(const cell handle) {
    if ((handle < 1) || (handle > STREAM_COUNT) || !m_streams[handle - 1].in_use) {
        return NULL;
    }
    return &m_streams[handle - 1];
}

static cell allocate_stream(void) {
    for (int index = 0; index < STREAM_COUNT; index++) {
        if (!m_streams[index].in_use) {
            m_streams[index].in_use = 1;
            return index + 1;
        }
    }
    return 0;
}

/* Byte number byte_index of a cell array in packed order: the first byte in the cell's most significant byte. */
static uint8_t packed_byte(const cell* cells, const cell byte_index) {
    const ucell word = (ucell)cells[byte_index / BYTES_PER_CELL];
    return (uint8_t)(word >> (24 - (8 * (byte_index % BYTES_PER_CELL))));
}

static void set_packed_byte(cell* cells, const cell byte_index, const uint8_t byte) {
    const int shift = 24 - (8 * (byte_index % BYTES_PER_CELL));
    ucell word = (ucell)cells[byte_index / BYTES_PER_CELL];
    word = (word & ~((ucell)0xFF << shift)) | ((ucell)byte << shift);
    cells[byte_index / BYTES_PER_CELL] = (cell)word;
}

/* uper_put_bits(stream, value, bit_count) */
static cell AMX_NATIVE_CALL n_uper_put_bits(AMX* amx, const cell* params) {
    (void)amx;
    host_stream_t* stream = stream_of_handle(params[1]);
    if (stream == NULL) {
        return UPER_CORE_ERROR_INVALID;
    }
    return uper_core_put_bits(&stream->core, (uint32_t)params[2], (int)params[3]);
}

/* uper_get_bits(stream, &value, bit_count) */
static cell AMX_NATIVE_CALL n_uper_get_bits(AMX* amx, const cell* params) {
    host_stream_t* stream = stream_of_handle(params[1]);
    cell* value = NULL;
    if ((stream == NULL) || ((value = amx_Address(amx, params[2])) == NULL)) {
        return UPER_CORE_ERROR_INVALID;
    }
    uint32_t bits = 0;
    const int result = uper_core_get_bits(&stream->core, &bits, (int)params[3]);
    if (result == UPER_CORE_OK) {
        *value = (cell)bits;
    }
    return result;
}

/* uper_put_octets(stream, const data[], byte_offset, octet_count) */
static cell AMX_NATIVE_CALL n_uper_put_octets(AMX* amx, const cell* params) {
    host_stream_t* stream = stream_of_handle(params[1]);
    cell* data = NULL;
    if ((stream == NULL) || ((data = amx_Address(amx, params[2])) == NULL) || (params[3] < 0) || (params[4] < 0)) {
        return UPER_CORE_ERROR_INVALID;
    }
    for (cell index = 0; index < params[4]; index++) {
        const int result = uper_core_put_bits(&stream->core, packed_byte(data, params[3] + index), 8);
        if (result != UPER_CORE_OK) {
            return result;
        }
    }
    return UPER_CORE_OK;
}

/* uper_get_octets(stream, data[], byte_offset, octet_count) */
static cell AMX_NATIVE_CALL n_uper_get_octets(AMX* amx, const cell* params) {
    host_stream_t* stream = stream_of_handle(params[1]);
    cell* data = NULL;
    if ((stream == NULL) || ((data = amx_Address(amx, params[2])) == NULL) || (params[3] < 0) || (params[4] < 0)) {
        return UPER_CORE_ERROR_INVALID;
    }
    for (cell index = 0; index < params[4]; index++) {
        uint32_t byte = 0;
        const int result = uper_core_get_bits(&stream->core, &byte, 8);
        if (result != UPER_CORE_OK) {
            return result;
        }
        set_packed_byte(data, params[3] + index, (uint8_t)byte);
    }
    return UPER_CORE_OK;
}

/* uper_put_whole_number(stream, value, lower, upper) */
static cell AMX_NATIVE_CALL n_uper_put_whole_number(AMX* amx, const cell* params) {
    (void)amx;
    host_stream_t* stream = stream_of_handle(params[1]);
    if (stream == NULL) {
        return UPER_CORE_ERROR_INVALID;
    }
    return uper_core_put_whole_number(&stream->core, (int32_t)params[2], (int32_t)params[3], (int32_t)params[4]);
}

/* uper_get_whole_number(stream, &value, lower, upper) */
static cell AMX_NATIVE_CALL n_uper_get_whole_number(AMX* amx, const cell* params) {
    host_stream_t* stream = stream_of_handle(params[1]);
    cell* value = NULL;
    if ((stream == NULL) || ((value = amx_Address(amx, params[2])) == NULL)) {
        return UPER_CORE_ERROR_INVALID;
    }
    int32_t number = 0;
    const int result = uper_core_get_whole_number(&stream->core, &number, (int32_t)params[3], (int32_t)params[4]);
    if (result == UPER_CORE_OK) {
        *value = (cell)number;
    }
    return result;
}

/* uper_test_writer(): a new stream to encode into, 0 when none is free. */
static cell AMX_NATIVE_CALL n_uper_test_writer(AMX* amx, const cell* params) {
    (void)amx;
    (void)params;
    const cell handle = allocate_stream();
    if (handle != 0) {
        host_stream_t* stream = &m_streams[handle - 1];
        uper_core_init_writer(&stream->core, stream->buffer, STREAM_CAPACITY_OCTETS);
    }
    return handle;
}

/* uper_test_reader(const data{}, length): a new stream that decodes length packed bytes, 0 when none is free. */
static cell AMX_NATIVE_CALL n_uper_test_reader(AMX* amx, const cell* params) {
    cell* data = NULL;
    if (((data = amx_Address(amx, params[1])) == NULL) || (params[2] < 0) || (params[2] > STREAM_CAPACITY_OCTETS)) {
        return 0;
    }
    const cell handle = allocate_stream();
    if (handle != 0) {
        host_stream_t* stream = &m_streams[handle - 1];
        for (cell index = 0; index < params[2]; index++) {
            stream->buffer[index] = packed_byte(data, index);
        }
        uper_core_init_reader(&stream->core, stream->buffer, (size_t)params[2]);
    }
    return handle;
}

/* uper_test_bytes(stream, data{}): writes the complete encoding as packed bytes, returns its octets. */
static cell AMX_NATIVE_CALL n_uper_test_bytes(AMX* amx, const cell* params) {
    host_stream_t* stream = stream_of_handle(params[1]);
    cell* data = NULL;
    if ((stream == NULL) || ((data = amx_Address(amx, params[2])) == NULL)) {
        return -1;
    }
    const size_t octets = uper_core_complete(&stream->core);
    for (size_t index = 0; index < octets; index++) {
        set_packed_byte(data, (cell)index, stream->buffer[index]);
    }
    return (cell)octets;
}

/* uper_test_consumed(stream): the bits a decoder has read. */
static cell AMX_NATIVE_CALL n_uper_test_consumed(AMX* amx, const cell* params) {
    (void)amx;
    host_stream_t* stream = stream_of_handle(params[1]);
    return (stream == NULL) ? -1 : (cell)stream->core.position_bits;
}

/* uper_test_free(stream) */
static cell AMX_NATIVE_CALL n_uper_test_free(AMX* amx, const cell* params) {
    (void)amx;
    host_stream_t* stream = stream_of_handle(params[1]);
    if (stream != NULL) {
        stream->in_use = 0;
    }
    return 0;
}

static const AMX_NATIVE_INFO m_uper_natives[] = {
    { "uper_put_bits", n_uper_put_bits },
    { "uper_get_bits", n_uper_get_bits },
    { "uper_put_octets", n_uper_put_octets },
    { "uper_get_octets", n_uper_get_octets },
    { "uper_put_whole_number", n_uper_put_whole_number },
    { "uper_get_whole_number", n_uper_get_whole_number },
    { "uper_test_writer", n_uper_test_writer },
    { "uper_test_reader", n_uper_test_reader },
    { "uper_test_bytes", n_uper_test_bytes },
    { "uper_test_consumed", n_uper_test_consumed },
    { "uper_test_free", n_uper_test_free },
    { NULL, NULL },
};

int pawn_uper_natives_register(AMX* amx) {
    return amx_Register(amx, m_uper_natives, -1);
}
