// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_sta_profile.h"

#include <cassert>
#include <string>

int main() {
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
