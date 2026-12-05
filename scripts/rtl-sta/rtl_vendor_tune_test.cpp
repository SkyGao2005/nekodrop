// SPDX-License-Identifier: GPL-2.0-only
// Run the actual pinned HALBB and HALRF C objects against memory-backed
// registers. RF and BB state are independent here just as their APIs are.
#include <bit>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <map>
#include <string_view>

#include "halbb/g6/kestrel_halbb_glue.h"
#include "halrf/g6/kestrel_halrf_glue.h"
#include "rtl_probe_ddv.h"

namespace {
void require(bool condition, const char *why) {
  if (!condition) {
    std::fprintf(stderr, "FAIL: %s\n", why);
    std::exit(1);
  }
}

struct Plane {
  std::map<unsigned, unsigned> bb;
  std::map<unsigned, unsigned> rf[2];
  enum class Fault { None, Read, Ignore, Reject, Wrong } fault = Fault::None;
  unsigned writes[2]{};
  unsigned ddv_path(unsigned addr) {
    require(addr == 0x1e060 || addr == 0x1f060, "C852 PCIe DDV channel aperture");
    return addr == 0x1e060 ? 0 : 1;
  }
  uint32_t rtw_read32_wide(unsigned addr) {
    auto &word = rf[ddv_path(addr)][0x10018];
    return fault == Fault::Read ? 0xffffffffu : word;
  }
  bool rtw_write32_wide(unsigned addr, unsigned val) {
    unsigned path = ddv_path(addr);
    ++writes[path];
    auto &reg = rf[path][0x10018];
    require((val >> 20) == (reg >> 20), "vendor BB RMW preserves the PCIe word's upper 12 bits");
    if (fault == Fault::Reject) return false;
    if (fault != Fault::Ignore) reg = fault == Fault::Wrong ? (val ^ 1u) : val;
    return true;
  }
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
  if (path <= 1 && addr == 0x10018) {
    if (auto *writes = rtl_probe::DdvWrites::for_device(cookie)) {
      require(mask == 0xfffff, "the C852 channel write replaces the full RF field");
      writes->write(*static_cast<Plane *>(cookie), path, val, [] {});
      return;
    }
  }
  auto &reg = static_cast<Plane *>(cookie)->rf[path][addr];
  reg = (reg & ~mask) | ((val << std::countr_zero(mask)) & mask);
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
    plane.rf[path][0x10018] = ((2u * path + 1u) << 18) | (path ? 0u : 0xa5200000u);
  }

  auto check_baseband = [&](unsigned mhz, unsigned sco) {
    require((plane.bb[0x4e30] & 0x1fff) == mhz && (plane.bb[0x4974] & 0x7f) == sco,
            "vendor baseband center and SCO");
  };
  auto program_rf = [&](uint8_t channel) {
    {
      rtl_probe::DdvWrites writes(&plane);
      kestrel_halrf_ctl_band_ch_bw(rf, 1, channel, 0); // 5 GHz, 20 MHz
      require(writes.confirmed() && std::string_view(writes.upper(0)) == "set" &&
              std::string_view(writes.upper(1)) == "zero", "both vendor writes confirmed at the DDV aperture");
    }
    require(!rtl_probe::DdvWrites::for_device(&plane), "ordinary RF calls have no probe override");
    kestrel_halrf_lck(rf);
    for (unsigned path : {0u, 1u}) {
      for (unsigned address : {0x18u, 0x10018u}) {
        const auto word = kestrel_halrf_read_rf(rf, static_cast<uint8_t>(path), address);
        const unsigned bank_tag = 2u * path + (address == 0x10018 ? 1u : 0u);
        require((word & 0x30fffu) == (0x10d00u | channel) && (word >> 18) == bank_tag &&
                (plane.rf[path][address] & 0xfffff) == word, "vendor programs independent DAV/DDV channels on A/B");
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
  for (auto fault : {Plane::Fault::Ignore, Plane::Fault::Read, Plane::Fault::Reject, Plane::Fault::Wrong}) {
    plane.fault = fault;
    plane.writes[0] = plane.writes[1] = 0;
    rtl_probe::DdvWrites writes(&plane);
    require(!writes.confirmed() && !rtl_probe::DdvWrites::for_device(&bridge), "device-scoped capture starts empty");
    kestrel_halrf_ctl_band_ch_bw(rf, 1, 149, 0);
    const std::string_view expected = fault == Plane::Fault::Wrong ? "other" :
                                      fault == Plane::Fault::Ignore ? "old" : "io";
    for (unsigned path : {0u, 1u})
      require(!writes.confirmed() && expected == writes.status(path) &&
              plane.writes[path] == (fault == Plane::Fault::Read ? 0u : 1u),
              "failed DDV programming is detected with no corrective write");
  }
  kestrel_halrf_destroy(rf);
  kestrel_halbb_destroy(bb);
}
