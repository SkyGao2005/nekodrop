// SPDX-License-Identifier: GPL-2.0-only
// Exercise the production port/retune code with synthetic RF paths and MMIO.
namespace shared_hal_test {
namespace reg = kestrel::reg;
enum class ChipVariant { C8852C };
struct Registers {
  uint32_t port1 = reg::B_AX_BCNTX_EN_P0, cmac = reg::CMAC_FUNC_EN_BITS;
  uint8_t channel = 36;
  bool refuse_mute = false, refuse_restore = false;
  unsigned writes = 0;
  uint32_t rtw_read32(uint16_t address) {
    check(address == 0xc440 || address == reg::R_AX_CMAC_FUNC_EN, "only the secondary port and TX gate are writable");
    return address == 0xc440 ? port1 : cmac;
  }
  void rtw_write32(uint16_t address, uint32_t value) {
    ++writes;
    if (address == 0xc440) { port1 = value; return; }
    check(address == reg::R_AX_CMAC_FUNC_EN, "no other CMAC writes");
    const bool tx = (value & (1u << 29)) != 0;
    check(!tx || channel == 36, "TX never enabled away from the AP");
    if ((tx && refuse_restore) || (!tx && refuse_mute)) return;
    cmac = value;
  }
};
struct Firmware {
  bool reject_cam = false, role = false, cam_valid = false;
  bool fw_upd_addr_cam(uint8_t id, const uint8_t *, uint8_t, uint8_t addr, uint8_t bssid,
                       const uint8_t *network, const uint8_t *, uint16_t aid, uint8_t port, bool valid = true) {
    check(id == 1 && addr == 1 && bssid == 1 && port == 1 && !aid, "CAM addresses and port dedicated to AWDL");
    if (valid && reject_cam) return false;
    if (valid) check(std::equal(awdl_bssid.begin(), awdl_bssid.end(), network), "AWDL network CAM");
    cam_valid = valid;
    return true;
  }
  bool fw_upd_cctl_basic(uint8_t id, uint8_t port, uint8_t, uint8_t, uint8_t, bool) {
    return id == 1 && port == 1;
  }
  bool fw_role_maintain(uint8_t id, uint8_t, uint8_t, uint8_t action, uint8_t band, uint8_t port) {
    check(id == 1 && !band && port == 1 && action == reg::MAC_AX_ROLE_REMOVE, "remove only the AWDL role");
    role = false;
    return true;
  }
};
uint32_t kestrel_halrf_read_rf(Registers *rf, uint8_t path, uint8_t address) {
  check(path <= 1, "physical RF path");
  return address == 0x18 ? 0x10d00u | rf->channel : 0;
}
struct HalKestrel {
  Registers _device;
  Firmware _fw;
  Registers *_halrf_ctx = &_device;
  ChipVariant _variant = ChipVariant::C8852C;
  bool _pcie = true, _awdl_port_owned = false;
  uint32_t _awdl_port_saved = 0;
  uint8_t _cur_band_type = 1, _cur_width_mhz = 20, fail_tune = 0;
  std::vector<uint8_t> tunes;
  bool port_has_net_type(uint8_t type) { return type == reg::MAC_AX_NET_TYPE_INFRA; }
  bool register_sta_role(uint8_t id, uint8_t band, uint8_t port) {
    return _fw.role = (id == 1 && !band && port == 1);
  }
  void fast_retune(uint8_t channel) {
    check(!(_device.cmac & (1u << 29)), "retune with hardware TX muted");
    tunes.push_back(channel);
    if (channel != fail_tune) _device.channel = channel;
  }
  bool arm_secondary_awdl(const uint8_t own_addr[6]);
  bool clear_secondary_awdl();
  bool probe_station_channel(uint8_t home, uint8_t target, uint64_t &out, uint64_t &dwell, uint64_t &back,
                             bool &return_failed);
};

#include "kestrel_awdl_hal.inc"

void run() {
  HalKestrel hal;
  const auto idle = hal._device.port1;
  check(hal.arm_secondary_awdl(awdl_own.data()) && hal._fw.role && hal._fw.cam_valid &&
        !(hal._device.port1 & reg::B_AX_BCNTX_EN_P0), "AWDL role uses its own port without beacon TX");
  uint64_t out = 0, dwell = 0, back = 0;
  bool unsafe = false;
  auto probe = [&](HalKestrel &h, uint8_t home = 36, uint8_t target = 149) {
    return h.probe_station_channel(home, target, out, dwell, back, unsafe);
  };
  check(!probe(hal) && !unsafe && hal.tunes.empty(), "active AWDL excludes physical excursion");
  check(hal.clear_secondary_awdl() && hal._device.port1 == idle && !hal._fw.role && !hal._fw.cam_valid,
        "restore port register and invalidate AWDL CAM");
  hal._fw.reject_cam = true;
  check(!hal.arm_secondary_awdl(awdl_own.data()) && hal.clear_secondary_awdl() && !hal._fw.role,
        "partial CAM arm unwinds");
  hal._device.port1 = reg::B_AX_PORT_FUNC_EN_P0;
  auto writes = hal._device.writes;
  check(!hal.arm_secondary_awdl(awdl_own.data()) && hal.clear_secondary_awdl() && hal._device.writes == writes,
        "occupied port 1 is untouched");

  HalKestrel normal;
  check(!probe(normal, 44) && !probe(normal, 36, 44) && normal._device.writes == 0 && normal.tunes.empty(),
        "HAL requires the explicit physical channel pair");
  normal._device.cmac &= ~(1u << 31); // Optional report block may be off.
  const auto prior = normal._device.cmac;
  check(probe(normal) && !unsafe && dwell >= 20000 && normal.tunes == std::vector<uint8_t>({149, 36}) &&
        normal._device.cmac == prior && normal._device.channel == 36, "physical round preserves CMAC state");

  HalKestrel failed;
  failed._device.refuse_mute = true;
  check(!probe(failed) && !unsafe && failed.tunes.empty(), "TX gate refusal prevents outbound tuning");
  failed._device.refuse_mute = false;
  failed.fail_tune = 149;
  check(!probe(failed) && !unsafe && dwell == 0 && failed.tunes == std::vector<uint8_t>({149, 36}) &&
        failed._device.cmac == reg::CMAC_FUNC_EN_BITS, "failed visit still restores the AP and CMAC");
  failed.fail_tune = 36;
  check(!probe(failed) && unsafe && !(failed._device.cmac & (1u << 29)) && failed._device.channel == 149,
        "failed RF return leaves the transmitter muted");
  HalKestrel restore;
  restore._device.refuse_restore = true;
  check(!probe(restore) && unsafe && restore._device.channel == 36 && !(restore._device.cmac & (1u << 29)),
        "TX restoration refusal propagates");
}
} // namespace shared_hal_test
