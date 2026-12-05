// SPDX-License-Identifier: GPL-2.0-only
// Run the actual pinned HALBB and HALRF C objects against memory-backed
// registers. RF and BB state are independent here just as their APIs are.
#include <bit>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <map>

#include "halbb/g6/kestrel_halbb_glue.h"
#include "halrf/g6/kestrel_halrf_glue.h"

namespace {
struct Plane {
  std::map<unsigned, unsigned> bb;
  std::map<unsigned, unsigned> rf[2];
};
unsigned read_bb(void *cookie, unsigned addr) {
  return static_cast<Plane *>(cookie)->bb[addr];
}
void write_bb(void *cookie, unsigned addr, unsigned val) {
  static_cast<Plane *>(cookie)->bb[addr] = val;
}
unsigned read_rf(void *cookie, unsigned path, unsigned addr, unsigned mask) {
  return (static_cast<Plane *>(cookie)->rf[path][addr] & mask) >> std::countr_zero(mask);
}
void write_rf(void *cookie, unsigned path, unsigned addr, unsigned mask, unsigned val) {
  auto &reg = static_cast<Plane *>(cookie)->rf[path][addr];
  reg = (reg & ~mask) | ((val << std::countr_zero(mask)) & mask);
}
void require(bool condition, const char *why) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s\n", why);
    std::exit(1);
  }
}
}

void test_vendor_channel_programming() {
  Plane plane;
  kestrel_halbb_bridge bridge{};
  bridge.dev = &plane;
  bridge.read32 = bridge.read_pwr = read_bb;
  bridge.write32 = bridge.write_pwr = write_bb;
  bridge.read_rf = read_rf;
  bridge.write_rf = write_rf;
  bridge.delay_us = [](void *, unsigned) {};
  auto *bb = kestrel_halbb_create(&bridge, KESTREL_CHIP_8852C, 1, 1);
  auto *rf = kestrel_halrf_create(&bridge, KESTREL_CHIP_8852C, 1, 1);
  require(bb && rf, "C852 vendor contexts");
  // Independent initial high bits prove the bank selector and RF path survive
  // the vendor glue when the low channel bits are identical in all four.
  for (unsigned path : {0u, 1u}) {
    plane.rf[path][0x18] = (2u * path) << 18;
    plane.rf[path][0x10018] = (2u * path + 1u) << 18;
  }

  auto check_baseband = [&](unsigned mhz, unsigned sco) {
    require((plane.bb[0x4e30] & 0x1fff) == mhz && (plane.bb[0x4974] & 0x7f) == sco,
            "vendor baseband center and SCO");
  };
  auto program_rf = [&](uint8_t channel) {
    kestrel_halrf_ctl_band_ch_bw(rf, 1, channel, 0); // 5 GHz, 20 MHz
    kestrel_halrf_lck(rf);
    for (unsigned path : {0u, 1u}) {
      for (unsigned address : {0x18u, 0x10018u}) {
        const auto word = kestrel_halrf_read_rf(rf, static_cast<uint8_t>(path), address);
        const unsigned bank_tag = 2u * path + (address == 0x10018 ? 1u : 0u);
        require((word & 0x30fffu) == (0x10d00u | channel) && (word >> 18) == bank_tag &&
                plane.rf[path][address] == word, "vendor programs independent DAV/DDV channels on A/B");
      }
    }
  };

  kestrel_halbb_ctrl_bw_ch(bb, 36, 36, 0, 1);
  program_rf(36);
  check_baseband(5180, 51);

  // coex02's generic fast path programs RF and only the BB gain bucket.
  // Even if all RF writes take effect, the BB center/SCO stay on channel 36.
  program_rf(149);
  kestrel_halbb_set_gain(bb, 149, 1);
  check_baseband(5180, 51);

  for (uint8_t channel : {149, 36}) {
    kestrel_halbb_ctrl_bw_ch(bb, channel, channel, 0, 1);
    program_rf(channel);
    if (channel == 149) check_baseband(5745, 46);
    else check_baseband(5180, 51);
  }
  kestrel_halrf_destroy(rf);
  kestrel_halbb_destroy(bb);
}
