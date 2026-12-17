// C port of AirPlay/Crypto/{OmgHax,SapHash,ModifiedMD5,HandGarble}.cs. Build with -fwrapv.
#include "fairplay.h"
#include "fairplay_tables.h"
#include <math.h>
#include <string.h>

static uint32_t rd(const uint8_t *p) { uint32_t v; memcpy(&v, p, 4); return v; }  // little-endian hosts only
static void wr(uint8_t *p, uint32_t v) { memcpy(p, &v, 4); }

// ---------------------------------------------------------------- HandGarble
static uint8_t Rol8(uint8_t input, int count) { return (uint8_t)(((input << count) & 0xff) | (input & 0xff) >> (8 - count)); }
static int Rol8x(int input, int count) { return ((input << count)) | (input) >> (8 - count); }
static int WeirdRor8(int input, int count) { return count == 0 ? 0 : (((input >> count) & 0xff) | (input & 0xff) << (8 - count)); }
static int WeirdRol8(int input, int count) { return count == 0 ? 0 : (((input << count) & 0xff) | (input & 0xff) >> (8 - count)); }
static int WeirdRol32(int input, int count) { return count == 0 ? 0 : ((input << count) ^ (input >> (8 - count))); }

static void garble(uint8_t *buffer0, uint8_t *buffer1, uint8_t *buffer2, uint8_t *buffer3, uint8_t *buffer4) {
#include "hand_garble.inc"
}

// ---------------------------------------------------------------- SapHash
static void sap_hash(const uint8_t *block, uint8_t *keyOut) {
    uint8_t buffer0[20] = {0x96,0x5F,0xC6,0x53,0xF8,0x46,0xCC,0x18,0xDF,0xBE,0xB2,0xF8,0x38,0xD7,0xEC,0x22,0x03,0xD1,0x20,0x8F};
    uint8_t buffer1[210];
    uint8_t buffer2[35] = {0x43,0x54,0x62,0x7A,0x18,0xC3,0xD6,0xB3,0x9A,0x56,0xF6,0x1C,0x14,0x3F,0x0C,0x1D,0x3B,0x36,0x83,0xB1,0x39,0x51,0x4A,0xAA,0x09,0x3E,0xFE,0x44,0xAF,0xDE,0xC3,0x20,0x9D,0x42,0x3A};
    uint8_t buffer3[132] = {0};
    uint8_t buffer4[21] = {0xED,0x25,0xD1,0xBB,0xBC,0x27,0x9F,0x02,0xA2,0xA9,0x11,0x00,0x0C,0xB3,0x52,0xC0,0xBD,0xE3,0x1B,0x49,0xC7};
    static const int i0_index[11] = {18, 22, 23, 0, 5, 19, 32, 31, 10, 21, 30};

    for (int i = 0; i < 210; i++) {
        uint32_t w = rd(block + ((i % 64) >> 2) * 4);
        buffer1[i] = (uint8_t)(w >> ((3 - (i % 4)) << 3));
    }
    for (int i = 0; i < 840; i++) {
        uint8_t x = buffer1[(uint32_t)(i - 155) % 210];
        uint8_t y = buffer1[(uint32_t)(i - 57) % 210];
        uint8_t z = buffer1[(uint32_t)(i - 13) % 210];
        uint8_t w = buffer1[(uint32_t)i % 210];
        buffer1[i % 210] = (uint8_t)(Rol8(y, 5) + (Rol8(z, 3) ^ w) - Rol8(x, 7));
    }
    garble(buffer0, buffer1, buffer2, buffer3, buffer4);

    memset(keyOut, 0xE1, 16);
    for (int i = 0; i < 11; i++)
        keyOut[i] = i == 3 ? 0x3d : (uint8_t)(keyOut[i] + buffer3[i0_index[i] * 4]);
    for (int i = 0; i < 20; i++) keyOut[i % 16] ^= buffer0[i];
    for (int i = 0; i < 35; i++) keyOut[i % 16] ^= buffer2[i];
    for (int i = 0; i < 210; i++) keyOut[i % 16] ^= buffer1[i];
    for (int j = 0; j < 16; j++) {
        for (int i = 0; i < 16; i++) {
            uint8_t x = keyOut[(uint32_t)(i - 7) % 16];
            uint8_t y = keyOut[i % 16];
            uint8_t z = keyOut[(uint32_t)(i - 37) % 16];
            uint8_t w = keyOut[(uint32_t)(i - 177) % 16];
            keyOut[i] = (uint8_t)(Rol8(x, 1) ^ y ^ Rol8(z, 6) ^ Rol8(w, 5));
        }
    }
}

// ---------------------------------------------------------------- ModifiedMD5
static uint32_t rol32(uint32_t v, int c) { return (v << c) | (v >> (32 - c)); }
static void swap4(uint8_t *b, uint32_t i, uint32_t j) {
    uint32_t a = rd(b + 4 * i), c = rd(b + 4 * j);
    wr(b + 4 * i, c); wr(b + 4 * j, a);
}

static void modified_md5(const uint8_t *in, const uint8_t *keyIn, uint8_t *keyOut) {
    static const int shift[16] = {7, 12, 17, 22, 5, 9, 14, 20, 4, 11, 16, 23, 6, 10, 15, 21};
    uint8_t blk[64];
    memcpy(blk, in, 64);
    uint32_t A = rd(keyIn), B = rd(keyIn + 4), C = rd(keyIn + 8), D = rd(keyIn + 12);
    for (int i = 0; i < 64; i++) {
        int j = i < 16 ? i : i < 32 ? (5 * i + 1) % 16 : i < 48 ? (3 * i + 5) % 16 : 7 * i % 16;
        uint32_t input = __builtin_bswap32(rd(blk + 4 * j));
        uint32_t Z = A + input + (uint32_t)(int64_t)(4294967296.0 * fabs(sin(i + 1)));
        Z += i < 16 ? ((B & C) | (~B & D)) : i < 32 ? ((B & D) | (C & ~D)) : i < 48 ? (B ^ C ^ D) : (C ^ (B | ~D));
        Z = rol32(Z, shift[(i / 16) * 4 + i % 4]) + B;
        uint32_t tmp = D;
        D = C; C = B; B = Z; A = tmp;
        if (i == 31) {
            swap4(blk, A & 15, B & 15);
            swap4(blk, C & 15, D & 15);
            swap4(blk, (A >> 4) & 15, (B >> 4) & 15);
            swap4(blk, (A >> 8) & 15, (B >> 8) & 15);
            swap4(blk, (A >> 12) & 15, (B >> 12) & 15);
        }
    }
    wr(keyOut, rd(keyIn) + A); wr(keyOut + 4, rd(keyIn + 4) + B);
    wr(keyOut + 8, rd(keyIn + 8) + C); wr(keyOut + 12, rd(keyIn + 12) + D);
}

// ---------------------------------------------------------------- OmgHax
// Inverse ShiftRows source index: out[i] is looked up from in[SRC[i]].
static const uint8_t SRC[16] = {0, 13, 10, 7, 4, 1, 14, 11, 8, 5, 2, 15, 12, 9, 6, 3};

static void decrypt_message(const uint8_t *in, uint8_t *out) {
    int mode = in[12] & 3;
    for (int i = 0; i < 8; i++) {
        uint8_t b[16], t[16];
        memcpy(b, in + (mode == 3 ? 0x80 - 0x10 * i : 0x10 * (i + 1)), 16);
        for (int j = 0; j < 9; j++) {
            int base = 0x80 - 0x10 * j;
            for (int k = 0; k < 16; k++)
                t[k] = TableS2[((97 * (base + k) % 144) << 8) + b[SRC[k]]] ^ MessageKey[mode][base + k];
            for (int k = 0; k < 16; k += 4)
                wr(b + k, TableS9[t[k]] ^ TableS9[0x100 + t[k + 1]] ^ TableS9[0x200 + t[k + 2]] ^ TableS9[0x300 + t[k + 3]]);
        }
        for (int k = 0; k < 16; k++) t[k] = TableS10[(k << 8) + b[SRC[k]]];

        const uint8_t *prev;
        uint8_t *dst;
        if (mode != 3) { prev = i > 0 ? in + 0x10 * i : MessageIv[mode]; dst = out + 0x10 * i; }
        else           { prev = i < 7 ? in + 0x70 - 0x10 * i : MessageIv[mode]; dst = out + 0x70 - 0x10 * i; }
        for (int k = 0; k < 16; k++) dst[k] = t[k] ^ prev[k];
    }
}

static void generate_session_key(const uint8_t *messageIn, uint8_t *sessionKey) {
    uint8_t msg[128], newSap[320], md5[16];
    decrypt_message(messageIn, msg);
    memcpy(newSap, StaticSource1, 0x11);
    memcpy(newSap + 0x11, msg, 0x80);
    memcpy(newSap + 0x91, DefaultSap + 0x80, 0x80);
    memcpy(newSap + 0x111, StaticSource2, 0x2f);
    memcpy(sessionKey, InitialSessionKey, 16);
    for (int round = 0; round < 5; round++) {
        modified_md5(newSap + round * 64, sessionKey, md5);
        sap_hash(newSap + round * 64, sessionKey);
        for (int i = 0; i < 16; i += 4) wr(sessionKey + i, rd(sessionKey + i) + rd(md5 + i));
    }
    for (int i = 0; i < 16; i += 4) wr(sessionKey + i, __builtin_bswap32(rd(sessionKey + i)));
    for (int i = 0; i < 16; i++) sessionKey[i] ^= 121;
}

static void generate_key_schedule(const uint8_t *key, uint32_t ks[11][4]) {
    uint8_t b[16];
    uint32_t kd[4];
    int ti = 0;
    for (int i = 0; i < 16; i++) b[i] = key[i] ^ TKey[i];
    for (int i = 0; i < 4; i++) kd[i] = rd(b + 4 * i);
    for (int round = 0; round < 11; round++) {
        ks[round][0] = kd[0];
#define T1(n) (TableS1 + (((31 * (n)) % 0x28) << 8))
        b[0] ^= T1(ti)[b[13]] ^ IndexMAngle[round];
        b[1] ^= T1(ti + 1)[b[14]];
        b[2] ^= T1(ti + 2)[b[15]];
        b[3] ^= T1(ti + 3)[b[12]];
        ti += 4;
        kd[0] = rd(b);
        for (int i = 1; i < 4; i++) {
            ks[round][i] = kd[i];
            kd[i] ^= kd[i - 1];
            wr(b + 4 * i, kd[i]);
        }
    }
}

static void cycle(uint8_t *block, uint32_t ks[11][4]) {
    static const uint16_t P1[16] = {0x000, 0x500, 0xa00, 0xf00, 0x400, 0x900, 0xe00, 0x300, 0x800, 0xd00, 0x200, 0x700, 0xc00, 0x100, 0x600, 0xb00};
    uint8_t t[16];
    for (int i = 0; i < 4; i++) wr(block + 4 * i, rd(block + 4 * i) ^ ks[10][i]);
    for (int k = 0; k < 16; k++) t[k] = TableS3[P1[k] + block[SRC[k]]];
    memcpy(block, t, 16);
    for (int round = 0; round < 9; round++) {
        uint8_t key[16];
        for (int i = 0; i < 4; i++) wr(key + 4 * i, ks[9 - round][i]);
        for (int k = 0; k < 16; k++) t[k] = block[k] ^ key[k];
        for (int k = 0; k < 16; k += 4)
            wr(block + k, TableS5[t[k + 3]] ^ TableS6[t[k + 2]] ^ TableS7[t[k + 1]] ^ TableS8[t[k]]);
        for (int k = 0; k < 16; k++)
            t[k] = TableS4[((71 * ((8 - round) * 16 + k) % 144) << 8) + block[SRC[k]]];
        memcpy(block, t, 16);
    }
    for (int i = 0; i < 4; i++) wr(block + 4 * i, rd(block + 4 * i) ^ ks[0][i]);
}

void tsl_fairplay_decrypt(const uint8_t *message3, const uint8_t *ekey, uint8_t *key_out) {
    uint8_t block[16], sap[16];
    uint32_t ks[11][4];
    generate_session_key(message3, sap);
    generate_key_schedule(sap, ks);
    for (int i = 0; i < 16; i++) block[i] = ekey[56 + i] ^ ZKey[i];
    cycle(block, ks);
    for (int i = 0; i < 16; i++) key_out[i] = block[i] ^ ekey[16 + i] ^ XKey[i] ^ ZKey[i];
}
