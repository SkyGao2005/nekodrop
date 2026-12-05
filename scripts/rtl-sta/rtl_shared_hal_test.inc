// SPDX-License-Identifier: GPL-2.0-only
// Exercise the production port/retune code with synthetic RF paths and MMIO.
#include <string_view>

namespace shared_hal_test {
namespace reg = kestrel::reg;
enum class ChipVariant { C8852C };
struct Registers {
  uint32_t port1 = reg::B_AX_BCNTX_EN_P0, cmac = reg::CMAC_FUNC_EN_BITS;
  uint8_t channel = 36;
  bool refuse_mute = false, refuse_restore = false;
  bool parked_b = false, park_only_on_visit = false, dbcc = false, busy_lock = false, port_enabled = true;
  bool si_busy = false, si_no_echo = false, si_not_done = false, si_bus_error = false, si_write_error = false;
  uint32_t command = 0, digital_b = 0;
  uint8_t fail_digital_channel = 0;
  uint8_t bb_channel = 36, fail_bb_channel = 0, bb_request = 0;
  bool both_mirrors_stale = false;
  bool before_lck = false, revert_b_on_lck = false;
  unsigned pre_lck_reads = 0, lck_calls = 0;
  unsigned writes = 0;
  uint32_t rtw_read32_wide(uint32_t address) {
    if (address == 0x14970) return dbcc ? 1u : 0u;
    if (address == 0x14e30) return bb_channel == 36 ? 5180u : 5745u;
    if (address == 0x14974) return bb_channel == 36 ? 51u : 46u;
    if (address == 0x10378) return command;
    check(address == 0x1174c, "only the documented C852 SI and DBCC registers are read");
    if (si_bus_error) return 0xffffffff;
    if (si_busy) return 1u << 24;
    if (si_not_done) return 0;
    const uint8_t reg_addr = uint8_t(command & 0xff);
    const uint8_t path = uint8_t(command >> 8);
    const bool parked = parked_b || (channel == 149 && park_only_on_visit);
    const uint32_t data = reg_addr == 0xb7 ? (busy_lock ? 1u << 8 : 0u) :
                          path == 1 && parked ? 0x01c00u : 0x11d00u | channel;
    return (1u << 26) | data;
  }
  bool rtw_write32_wide(uint32_t address, uint32_t value) {
    check(address == 0x10378, "only the SI read request is posted in the probe verifier");
    if (si_write_error) return false;
    if (!si_no_echo) command = value;
    return true;
  }
  uint32_t rtw_read32(uint16_t address) {
    if (address == reg::R_AX_PORT_CFG_P0)
      return (uint32_t(reg::MAC_AX_NET_TYPE_INFRA) << reg::B_AX_NET_TYPE_P0_SH) |
             (port_enabled ? reg::B_AX_PORT_FUNC_EN_P0 : 0);
    check(address == 0xc440 || address == reg::R_AX_CMAC_FUNC_EN, "only the secondary port and TX gate are writable");
    return address == 0xc440 ? port1 : cmac;
  }
  void rtw_write32(uint16_t address, uint32_t value) {
    ++writes;
    if (address == 0xc440) { port1 = value; return; }
    check(address == reg::R_AX_CMAC_FUNC_EN, "no other CMAC writes");
    const bool tx = (value & (1u << 29)) != 0;
    check(!tx || (channel == 36 && bb_channel == 36), "TX never enabled away from the AP");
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
void delay_us(uint32_t) {}
void kestrel_halbb_ctrl_bw_ch(Registers *dev, uint8_t primary, uint8_t center, uint8_t width, uint8_t band) {
  check(!(dev->cmac & (1u << 29)) && primary == center && width == CHANNEL_WIDTH_20 && band == 1,
        "retune the 5 GHz baseband at 20 MHz with CMAC TX muted");
  dev->bb_request = primary;
  if (primary != dev->fail_bb_channel) dev->bb_channel = center;
}
uint32_t kestrel_halrf_read_rf(Registers *rf, uint8_t path, uint32_t address) {
  check(path <= 1 && address == 0x10018, "verify both digital channel mirrors");
  if (rf->before_lck)
    check(rf->pre_lck_reads++ == path, "read each digital path once before LCK");
  if ((rf->both_mirrors_stale || path == 1) && rf->fail_digital_channel == rf->channel) return rf->digital_b;
  return 0x11d00u | rf->channel;
}
void kestrel_halrf_lck(Registers *rf) {
  check(rf->before_lck && rf->pre_lck_reads == 2, "measure both programmed channels before LCK");
  rf->before_lck = false;
  ++rf->lck_calls;
  if (rf->revert_b_on_lck && rf->channel == 149) {
    rf->digital_b = 0x11d24;
    rf->fail_digital_channel = 149;
  }
}
struct HalKestrel {
  Registers _device;
  Firmware _fw;
  Registers *_halrf_ctx = &_device;
  Registers *_halbb_ctx = &_device;
  ChipVariant _variant = ChipVariant::C8852C;
  bool _pcie = true, _awdl_port_owned = false, corrupt_return_mirror = false;
  uint32_t _awdl_port_saved = 0;
  int16_t _txpwr_dbm_q2 = 40, _txpwr_offset_qdb = -2;
  uint8_t _cur_primary = 36, _cur_center = 36, _cur_band_type = 1, _cur_width_mhz = 20, fail_tune = 0;
  uint8_t fail_ddv_write = 0;
  std::vector<uint8_t> tunes;
  bool port_has_net_type(uint8_t type) { return type == reg::MAC_AX_NET_TYPE_INFRA; }
  bool register_sta_role(uint8_t id, uint8_t band, uint8_t port) {
    return _fw.role = (id == 1 && !band && port == 1);
  }
  void set_txpwr_dbm(int16_t value) {
    check(!(_device.cmac & (1u << 29)) && value == 38, "preserve session power with CMAC TX muted");
  }
  bool probe_program_rf_channel(uint8_t channel) {
    check(!(_device.cmac & (1u << 29)) && _device.bb_request == channel && _cur_band_type == 1,
          "C852 baseband configuration precedes the RF tune on each leg");
    _device.before_lck = true;
    _device.pre_lck_reads = 0;
    _device.bb_request = 0;
    tunes.push_back(channel);
    if (channel != fail_tune) _device.channel = channel;
    if (channel == 36 && corrupt_return_mirror) {
      _device.digital_b = 0x11d95;
      _device.fail_digital_channel = 36;
    }
    return channel != fail_ddv_write;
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
  HalKestrel parked;
  parked._device.parked_b = true;
  check(probe(parked) && !unsafe && dwell >= 20000 && parked._device.cmac == reg::CMAC_FUNC_EN_BITS,
        "verified non-DBCC shared synth still requires both digital channels");
  char byte[4];
  auto ddv_byte = [&](uint32_t word) { return std::string_view(probe_ddv_byte(word, byte)); };
  check(ddv_byte(0) == "io" && ddv_byte(0xfffff) == "io" && ddv_byte(0xffffffff) == "io" &&
        ddv_byte(0x01c00) == "0" && ddv_byte(0x11d24) == "36" && ddv_byte(0x11d95) == "149" &&
        ddv_byte(0x11dff) == "255", "report an observed channel byte separately from an invalid register word");
  HalKestrel lost_after_lck;
  lost_after_lck._device.revert_b_on_lck = true;
  check(!probe(lost_after_lck) && !unsafe && dwell == 0 && lost_after_lck._device.lck_calls == 2,
        "a correct pre-LCK sample cannot override the final physical gate");
  for (uint8_t unconfirmed : {149, 36}) {
    HalKestrel write_failed;
    write_failed.fail_ddv_write = unconfirmed;
    check(!probe(write_failed) && unsafe == (unconfirmed == 36) &&
          (unconfirmed == 36 || dwell == 0) && write_failed._device.lck_calls == 2 &&
          bool(write_failed._device.cmac & (1u << 29)) == !unsafe,
          "a failed DDV write acknowledgment cannot be hidden by matching final channel fields");
  }
  parked._device.dbcc = true;
  parked.tunes.clear();
  check(!probe(parked) && parked.tunes.empty(), "DBCC cannot use parked B");
  parked._device.dbcc = false;
  parked._device.port_enabled = false;
  check(!probe(parked) && parked.tunes.empty(), "configured but disabled infrastructure port is refused");
  HalKestrel changed;
  changed._device.park_only_on_visit = true;
  check(!probe(changed) && !unsafe && dwell == 0, "active analog B may not disappear on visit");
  HalKestrel wrong_digital;
  wrong_digital._device.parked_b = true;
  wrong_digital._device.fail_digital_channel = 149;
  wrong_digital._device.digital_b = 0x11d24;
  check(!probe(wrong_digital) && !unsafe && dwell == 0, "stale digital B prevents dwell and permits verified return");
  wrong_digital._device.both_mirrors_stale = true;
  check(!probe(wrong_digital) && !unsafe && dwell == 0 && wrong_digital._device.channel == 36,
        "coex02 trace: A tunes, B parked, both digital paths stale, zero dwell, verified return");
  HalKestrel wrong_bb;
  wrong_bb._device.fail_bb_channel = 149;
  check(!probe(wrong_bb) && !unsafe && dwell == 0, "baseband still at AP frequency prevents a false target confirmation");
  wrong_bb._device.fail_bb_channel = 36;
  check(!probe(wrong_bb) && unsafe && wrong_bb._device.channel == 36 && wrong_bb._device.bb_channel == 149 &&
        !(wrong_bb._device.cmac & (1u << 29)), "unconfirmed baseband return alone keeps TX muted");
  HalKestrel bad_return;
  bad_return._device.parked_b = true;
  bad_return.corrupt_return_mirror = true;
  check(!probe(bad_return) && unsafe && bad_return._device.channel == 36 && !(bad_return._device.cmac & (1u << 29)),
        "an unconfirmed digital B alone keeps TX gated even after the shared synthesizer locks at home");
  for (auto fault : {&Registers::si_busy, &Registers::si_no_echo, &Registers::si_not_done,
                     &Registers::si_bus_error, &Registers::si_write_error, &Registers::busy_lock}) {
    HalKestrel unreadable;
    unreadable._device.*fault = true;
    check(!probe(unreadable) && unreadable.tunes.empty() && unreadable._device.writes == 0,
          "unconfirmed SI transaction or busy shared lock is not used to unmute or leave");
  }
  check(probe_channel(0x1152a, 42) == RfChannel::Width && probe_channel(0x01c24, 36) == RfChannel::Band &&
        probe_channel(0x11d95, 36) == RfChannel::Channel && probe_channel(0, 36, true) == RfChannel::Io &&
        probe_channel(0x01400, 36, true) == RfChannel::Channel,
        "diagnose historical 80 MHz data, invalid band/channel, and the exact 20 MHz parked profile");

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
