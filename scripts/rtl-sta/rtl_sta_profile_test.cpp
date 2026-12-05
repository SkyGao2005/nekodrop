// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_sta_profile.h"
#include "rtl_sta_csa.h"

#include <cassert>
#include <string>
#include <vector>

#ifdef _WIN32
#include <winsock2.h>
#include <windows.h>
#include <wlanapi.h>
#include <cstddef>
// Wlan.ReadRtlBss consumes the x64 SDK layout from managed code.
static_assert(offsetof(WLAN_BSS_LIST, wlanBssEntries) == 8);
static_assert(sizeof(WLAN_BSS_ENTRY) == 360);
static_assert(offsetof(WLAN_BSS_ENTRY, dot11Bssid) == 40 && offsetof(WLAN_BSS_ENTRY, dot11BssType) == 48);
static_assert(offsetof(WLAN_BSS_ENTRY, lRssi) == 56 && offsetof(WLAN_BSS_ENTRY, bInRegDomain) == 64);
static_assert(offsetof(WLAN_BSS_ENTRY, usCapabilityInformation) == 88 && offsetof(WLAN_BSS_ENTRY, ulChCenterFrequency) == 92);
static_assert(offsetof(WLAN_BSS_ENTRY, ulIeOffset) == 352 && offsetof(WLAN_BSS_ENTRY, ulIeSize) == 356);
#endif

static void test_channel_switch_announcements() {
  const uint8_t ap[]{2, 1, 2, 3, 4, 5}, own[]{2, 6, 7, 8, 9, 10};
  auto frame = [&](uint8_t subtype, std::initializer_list<uint8_t> body) {
    std::vector<uint8_t> f(subtype == 0xd0 ? 24 : 36);
    f[0] = subtype;
    std::fill_n(f.begin() + 4, 6, 0xff);
    std::copy_n(ap, 6, f.begin() + 10);
    std::copy_n(ap, 6, f.begin() + 16);
    f.insert(f.end(), body.begin(), body.end());
    return f;
  };
  auto moved = [&](const auto &f, bool fcs = false, bool crc = false) {
    return rtl_sta::ap_announces_move(f, fcs, crc, ap, own, 36);
  };
  auto b = frame(0x80, {0, 1, 'x', 37, 3, 1, 149, 0});
  assert(moved(b) && !moved(b, false, true));
  b.insert(b.end(), {0, 0x35, 0x13, 0x28});
  assert(moved(b, true) && !moved(b));
  for (unsigned offset : {1, 4, 10, 16, 22}) {
    b[offset] ^= 1;
    assert(!moved(b, true));
    b[offset] ^= 1;
  }
  auto p = frame(0x50, {60, 4, 0, 115, 44, 2});
  std::copy_n(own, 6, p.begin() + 4);
  assert(moved(p));
  p[7] ^= 2;
  assert(!moved(p));
  assert(moved(frame(0xd0, {0, 4, 37, 3, 1, 44, 1})));
  assert(moved(frame(0xd0, {4, 4, 1, 115, 44, 1})));
  assert(!moved(frame(0xd0, {1, 4, 37, 3, 1, 44, 1})));
  assert(!moved(frame(0x80, {37, 3, 1, 36, 0}))); // Same primary channel.
  assert(!moved(frame(0x80, {37, 4, 1, 44, 0, 0})));
  assert(!moved(frame(0x80, {37, 3, 7, 44, 0})));
  assert(!moved(frame(0x80, {37, 3, 0, 0, 0})));
  assert(!moved(frame(0x80, {37, 3, 1, 44, 0, 60, 4, 0, 115, 48, 0})));
  auto data = frame(0x08, {37, 3, 1, 44, 0});
  assert(!moved(data));
  for (size_t i = 0; i < 36; ++i) {
    p.resize(i);
    assert(!moved(p));
  }
}

int main() {
  test_channel_switch_announcements();
  const std::string text =
      "ssid= lobby=5G \r\nbssid=00:11:22:33:44:55\r\nchannel=149\r\npsk=" +
      std::string(64, 'A') + "\r\nmac=02:11:22:33:44:66\r\ntap={ab123456-1111-1111-1111-123456789abc}\r\n";
  rtl_sta::Profile p;
  assert(rtl_sta::parse_profile(text, p));
  assert(p.ssid == " lobby=5G " && p.channel == 149 && p.mac[0] == 2 && p.bssid[5] == 0x55);
  auto change = [&](std::string_view from, std::string_view to) {
    auto s = text;
    s.replace(s.find(from), from.size(), to);
    return rtl_sta::parse_profile(s, p);
  };
  assert(change("149", "13") && change("149", "36") && change("149", "165"));
  assert(!change("149", "52") && !change("149", "405") && !change("149", "36x"));
  assert(!change("ssid= lobby=5G ", "ssid=") && !change(" lobby=5G ", std::string(33, 'a')));
  assert(!change(" lobby=5G ", std::string("a\0b", 3)) && !change(" lobby=5G ", "a\rb"));
  assert(!change("00:11:", "01:11:") && !change("00:11:", "00:1Z:"));
  assert(!change("02:11:22:33:44:66", "00:11:22:33:44:55"));
  assert(!change("02:11:22:33:44:66", "00:00:00:00:00:00"));
  assert(!change("psk=A", "psk=") && !change("psk=A", "psk=Z"));
  assert(!change("tap={", "tap= {") && !change("-123456789abc}", "A123456789abc}"));
  assert(!rtl_sta::parse_profile(text + "ssid=duplicate\n", p));
  assert(!rtl_sta::parse_profile(text + "open=1\n", p));
  assert(!rtl_sta::parse_profile("ssid=x\n", p));
  return 0;
}
