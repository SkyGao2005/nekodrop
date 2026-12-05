// SPDX-License-Identifier: GPL-2.0-only
#pragma once

#include <algorithm>
#include <array>
#include <charconv>
#include <cstdint>
#include <string_view>

#include "awdl_policy.h"

namespace rtl_sta {

// Views borrow the caller's bounded pipe buffer. Only the connected profile
// supplied by the bench is accepted; in particular, the TAP is explicit.
struct Profile {
  std::string_view ssid, psk, tap;
  std::array<uint8_t, 6> bssid{}, mac{};
  uint8_t channel = 0;
};

inline int hex(char ch) {
  if (ch >= '0' && ch <= '9') return ch - '0';
  if (ch >= 'a' && ch <= 'f') return ch - 'a' + 10;
  if (ch >= 'A' && ch <= 'F') return ch - 'A' + 10;
  return -1;
}

inline bool unicast_mac(std::string_view s, std::array<uint8_t, 6> &out) {
  if (s.size() != 17) return false;
  for (size_t i = 0; i < out.size(); ++i) {
    int hi = hex(s[3 * i]), lo = hex(s[3 * i + 1]);
    if (hi < 0 || lo < 0 || (i < 5 && s[3 * i + 2] != ':')) return false;
    out[i] = static_cast<uint8_t>(hi * 16 + lo);
  }
  return !(out[0] & 1) && std::any_of(out.begin(), out.end(), [](uint8_t v) { return v != 0; });
}

inline bool tap_guid(std::string_view s) {
  if (s.size() != 38 || s.front() != '{' || s.back() != '}') return false;
  for (size_t i = 1; i < 37; ++i) {
    if (i == 9 || i == 14 || i == 19 || i == 24) {
      if (s[i] != '-') return false;
    } else if (hex(s[i]) < 0) return false;
  }
  return true;
}

inline bool parse_profile(std::string_view lines, Profile &p) {
  constexpr std::array<std::string_view, 6> names{"ssid", "bssid", "channel", "psk", "mac", "tap"};
  std::array<std::string_view, names.size()> values{};
  while (!lines.empty()) {
    const size_t nl = lines.find('\n');
    if (nl == lines.npos) return false;
    auto line = lines.substr(0, nl);
    lines.remove_prefix(nl + 1);
    if (!line.empty() && line.back() == '\r') line.remove_suffix(1);
    size_t eq = line.find('=');
    if (eq == line.npos || eq + 1 == line.size() || line.find('\0') != line.npos || line.find('\r') != line.npos)
      return false;
    auto it = std::find(names.begin(), names.end(), line.substr(0, eq));
    if (it == names.end()) return false;
    auto &value = values[static_cast<size_t>(it - names.begin())];
    if (!value.empty()) return false;
    value = line.substr(eq + 1);
  }
  if (std::any_of(values.begin(), values.end(), [](auto value) { return value.empty(); })) return false;
  p.ssid = values[0];
  p.psk = values[3];
  p.tap = values[5];
  if (p.ssid.size() > 32 || p.psk.size() != 64 || !tap_guid(p.tap) ||
      !std::all_of(p.psk.begin(), p.psk.end(), [](char ch) { return hex(ch) >= 0; }) ||
      !unicast_mac(values[1], p.bssid) || !unicast_mac(values[4], p.mac) || p.bssid == p.mac)
    return false;
  unsigned channel = 0;
  const char *end = values[2].data() + values[2].size();
  const auto result = std::from_chars(values[2].data(), end, channel);
  if (result.ec != std::errc{} || result.ptr != end || !awdl::fixed_schedule_channel(channel)) return false;
  p.channel = static_cast<uint8_t>(channel);
  return true;
}

} // namespace rtl_sta
