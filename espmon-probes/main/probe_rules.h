#ifndef PROBE_RULES_H
#define PROBE_RULES_H
#include <stdint.h>
#include "board_ids.h"
#ifdef __cplusplus
extern "C" {
#endif
// Works out which boards.json board this is. Built from rules_<IDF_TARGET>.c, one
// per chip. Returns the board's id, or PROBE_BOARD_UNKNOWN (0). Runs once, at boot.
//
// The rules assume the board is one of the boards.json boards for this chip, and
// order their checks so that nothing is driven on a pin that another candidate
// board uses as a bidirectional bus until that board has been ruled out.
int16_t probe_detect(void);
#ifdef __cplusplus
}
#endif
#endif // PROBE_RULES_H
