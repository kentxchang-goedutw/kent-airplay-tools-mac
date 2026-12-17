#ifndef TSL_FAIRPLAY_H
#define TSL_FAIRPLAY_H
#include <stdint.h>
/// message3: 164 bytes (fp-setup phase 2 body); ekey: 72 bytes (SETUP "ekey"); key_out: 16 bytes.
void tsl_fairplay_decrypt(const uint8_t *message3, const uint8_t *ekey, uint8_t *key_out);
#endif
