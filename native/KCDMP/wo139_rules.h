// Copyright (C) 2026 the Kingdom Come: Together contributors (AUTHORS). SPDX-License-Identifier: GPL-3.0-only
// GPLv3 section 7 additional terms: NOTICE. This project's own code only; Kingdom Come: Deliverance II and its
// content belong to Warhorse Studios and PLAION. Unofficial, free, not affiliated with or endorsed by them.
#pragma once
// WO-139: the engine-free rules of the crime DLL half (wo139.cpp).
// native/tests/wo139_rules_tests.cpp pins them.

#include <cstddef>
#include <cstdint>
#include <cstring>

namespace kcdmp::wo139rules {

// The concept type trespassLevel (IPL_GameData Libs/concept/definitions.xml), in order.
inline const char* trespass_level_name(uint32_t lv) {
    switch (lv) {
        case 0: return "public";
        case 1: return "semipublic";
        case 2: return "semipersonal";
        case 3: return "personal";
        case 4: return "prohibited";
        case 0xFF: return "none-yet";
    }
    return "unknown";
}

// The HUD's own rule (GUIModule's listener maps 1 and 2 to 0 before it draws):
// the warning shows for personal and prohibited areas only.
inline bool is_trespassing(uint32_t lv) { return lv == 3 || lv == 4; }

// Impatient Fork (0.65.6.5): host-gated vanilla trespass HUD rule.
// hostVerdict: 0 = pending/unknown, 1 = private (host confirmed trespass), 2 = open/public (host confirmed NOT trespass).
// Drops to non-trespassing levels (0/1/2) are NEVER suppressed so the icon always clears immediately.
// When sessionOn && quiet (default host-gated mode), raises (3/4) are suppressed unless hostVerdict == 1 (private).
inline bool should_suppress_trespass_hud(uint32_t lv, bool sessionOn, bool quiet, uint8_t hostVerdict) {
    if (!is_trespassing(lv)) return false;
    if (!sessionOn || !quiet) return false;
    return hostVerdict != 1;
}

// The entity contexts op 4 may write (and nothing else): each is checked by the
// game's crime trees on the entity itself (Tables ai/ScriptContext.xml; the
// trees: handleHitReaction's stealth branch, handleAwareness_corpse /
// unconsciousBody, handleAwareness_playerMount / playerMountedVolume,
// determineTrespassReaction).
inline bool context_allowed(const char* c) {
    if (!c) return false;
    const char* ok[] = { "crime_suppressMeleeStealthHitReaction", "crime_ignoredCorpse", "crime_ignoredUnconsciousBody",
                         "crime_ignoredNPCHitVolume", "crime_ignoredHorseTheft_Horse",
                         // a joiner's copy of a keeper whose shop is open in the host's world (the dialogue's Trade option)
                         "shop_sellerReadyToSell",
                         // Impatient Fork (0.65.6.5): prevents woken joiner copies (e.g. open shopkeepers in stale-area shops)
                         // from firing local watchTrespass/selfhelp reactions; player trespass reporting to host is unaffected.
                         "crime_disabledDirectPlayerTrespassReactions" };
    for (const char* k : ok) if (std::strcmp(c, k) == 0) return true;
    return false;
}

// Engine names only (the agent validates too).
inline bool is_engine_name(const char* s, size_t n) {
    if (!s || n < 1 || n > 63) return false;
    for (size_t i = 0; i < n; ++i) {
        const char c = s[i];
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_')) return false;
    }
    return true;
}

// Authored entity names including bracketed/slashed horse names (e.g. horse[animalcare/horseCare6_<guid>]), 1..120 chars, never kcd2mp_*.
inline bool is_entity_name(const char* s, size_t n) {
    if (!s || n < 1 || n > 120) return false;
    const char c0 = s[0];
    if (!((c0 >= 'a' && c0 <= 'z') || (c0 >= 'A' && c0 <= 'Z') || (c0 >= '0' && c0 <= '9') || c0 == '_')) return false;
    if (n >= 7) {
        const char pfx[7] = {'k', 'c', 'd', '2', 'm', 'p', '_'};
        bool match = true;
        for (size_t i = 0; i < 7; ++i) {
            char a = s[i];
            if (a >= 'A' && a <= 'Z') a = static_cast<char>(a - 'A' + 'a');
            if (a != pfx[i]) { match = false; break; }
        }
        if (match) return false;
    }
    for (size_t i = 0; i < n; ++i) {
        const char c = s[i];
        const bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') ||
                        c == '_' || c == '[' || c == ']' || c == '/' || c == '-' || c == ':';
        if (!ok) return false;
        if (c == '/' && i > 0 && s[i - 1] == '/') return false;
    }
    return true;
}

} // namespace kcdmp::wo139rules
