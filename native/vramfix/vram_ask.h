// What video memory budget to tell the game. Plain numbers, so it can be tested on its own.
#pragma once
#include <cstdint>

// A budget is only advice, and a game can go over it. So while the game uses more than the limit,
// ask for less by as much as it is over (never below two thirds), then give it back slowly.
struct VramAsk {
    uint64_t cut = 0;
    double last = 0;

    uint64_t told(uint64_t limit, uint64_t windows, uint64_t usage, double seconds) {
        const uint64_t target = windows && windows < limit ? windows : limit;
        const uint64_t back = seconds > last ? (uint64_t)((seconds - last) * (16 << 20)) : 0;
        last = seconds;
        cut = cut > back ? cut - back : 0;
        const uint64_t over = usage > target ? usage - target : 0;
        if (over > cut) cut = over;
        if (cut > target / 3) cut = target / 3;
        return target - cut;
    }
};
