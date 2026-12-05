// SPDX-License-Identifier: GPL-2.0-only
#pragma once
#include <algorithm>
#include <array>
#include <cstdint>
#include <span>

namespace rtl_coex {
using Mac = std::array<uint8_t, 6>;
inline constexpr Mac bssid{0x00, 0x25, 0x00, 0xff, 0x94, 0x73}; // OWL AWDL_BSSID
enum class Kind { Other, Action, Data };

inline bool matches(const uint8_t *bytes, const Mac &addr) {
  return std::equal(addr.begin(), addr.end(), bytes);
}

inline Kind kind(std::span<const uint8_t> f) {
  if (f.size() < 24 || (f[1] & 0x43) || !matches(f.data() + 16, bssid)) return Kind::Other;
  if (f[0] == 0x08 || (f[0] == 0x88 && f.size() >= 26)) return Kind::Data;
  constexpr std::array<uint8_t, 5> action{0x7f, 0, 0x17, 0xf2, 8};
  if (f[0] == 0xd0 && f.size() >= 24 + action.size() &&
      std::equal(action.begin(), action.end(), f.begin() + 24)) return Kind::Action;
  return Kind::Other;
}

inline std::span<const uint8_t> mpdu(std::span<const uint8_t> radiotap) {
  if (radiotap.size() < 8 || radiotap[0] != 0) return {};
  const size_t offset = radiotap[2] | size_t(radiotap[3]) << 8;
  if (offset < 8 || offset >= radiotap.size()) return {};
  return radiotap.subspan(offset);
}
} // namespace rtl_coex
