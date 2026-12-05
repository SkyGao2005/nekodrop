// SPDX-License-Identifier: GPL-2.0-only
#pragma once

#include <algorithm>
#include <cstdint>
#include <span>

namespace rtl_sta {

// The fixed-channel bench only uses an announcement to give the card back.
// Operating class distinguishes a change of band with the same channel number.
inline bool ap_announces_move(std::span<const uint8_t> f, bool fcs_present, bool crc_error,
                              const uint8_t bssid[6], const uint8_t own[6], uint8_t home) {
  if (crc_error || f.size() < 24u + (fcs_present ? 4u : 0u)) return false;
  if (fcs_present) f = f.first(f.size() - 4);
  if (f[0] != 0x80 && f[0] != 0x50 && f[0] != 0xd0) return false;
  if ((f[1] & 0xc7) || (f[22] & 0x0f)) return false; // DS, fragments, protected or HT Control
  const bool broadcast = std::all_of(f.begin() + 4, f.begin() + 10, [](uint8_t v) { return v == 0xff; });
  if (!broadcast && (f[0] == 0x80 || !std::equal(f.begin() + 4, f.begin() + 10, own))) return false;
  if (!std::equal(f.begin() + 10, f.begin() + 16, bssid) ||
      !std::equal(f.begin() + 16, f.begin() + 22, bssid)) return false;

  uint8_t channel = 0, op_class = 0;
  auto record = [&](std::span<const uint8_t> elem, bool extended) {
    if (elem.size() != (extended ? 4u : 3u) || elem[0] > 1) return false;
    const uint8_t next = elem[extended ? 2 : 1];
    if (!next || next > 233 || (channel && channel != next)) return false;
    if (extended) {
      if (!elem[1] || (op_class && op_class != elem[1])) return false;
      op_class = elem[1];
    }
    channel = next;
    return true;
  };
  if (f[0] == 0xd0) {
    if (f.size() < 26 || f[25] != 4) return false;
    // Spectrum Management Channel Switch, or Public Extended Channel Switch.
    if (f[24] == 4) {
      if (f.size() < 30 || !record(f.subspan(26, 4), true)) return false;
      f = f.subspan(30);
    } else if (f[24] == 0) {
      f = f.subspan(26);
    } else return false;
  } else {
    if (f.size() < 36) return false;
    f = f.subspan(36); // beacon or probe response fixed fields
  }
  while (!f.empty()) {
    if (f.size() < 2 || f[1] > f.size() - 2) return false;
    const auto elem = f.subspan(2, f[1]);
    if ((f[0] == 37 || f[0] == 60) && !record(elem, f[0] == 60)) return false;
    f = f.subspan(2 + elem.size());
  }
  if (!channel) return false;
  if (channel != home) return true;
  return (op_class >= 131 && op_class <= 137) ||
         (home <= 14 && op_class >= 115 && op_class <= 130) ||
         (home > 14 && op_class >= 81 && op_class <= 84);
}
} // namespace rtl_sta
