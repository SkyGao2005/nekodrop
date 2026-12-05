// SPDX-License-Identifier: GPL-2.0-only
// Included in HalKestrel.cpp inside namespace kestrel. Port 0, role 0, and
// both of the station's CAM entries stay programmed throughout the experiment.
namespace {
constexpr uint16_t kPort1 = 0xc440; // rtw89/reg.h, R_AX_PORT_CFG_P1
constexpr uint32_t kPortEnable = reg::B_AX_PORT_FUNC_EN_P0;
constexpr uint32_t kPortTypeMask = reg::B_AX_NET_TYPE_P0_MSK << reg::B_AX_NET_TYPE_P0_SH;
constexpr uint32_t kPort1Adhoc = reg::MAC_AX_NET_TYPE_ADHOC << reg::B_AX_NET_TYPE_P0_SH;
constexpr uint32_t kBeaconTx = reg::B_AX_BCNTX_EN_P0;
constexpr uint32_t kCmacTxEnable = 1u << 29; // R_AX_CMAC_FUNC_EN, B_AX_CMAC_TXEN
constexpr uint32_t kCmacRxEnable = (1u << 30) | (1u << 28); // CMAC_EN and RXEN
constexpr uint8_t kSecondaryId = 1;
constexpr uint8_t kAwdlNetwork[6] = {0x00, 0x25, 0x00, 0xff, 0x94, 0x73};

// The generic rf_read_dav returns the last data bits even when SI times out.
// A return-to-channel decision requires a confirmed address echo and completion.
// Use the RTL8852C vendor halbb_read_rf_reg_8852c_a transaction on the PCIe BB window.
template <typename Device>
uint32_t probe_read_dav(Device &device, uint8_t path, uint8_t address) {
  constexpr uint32_t status_reg = 0x1174c, command_reg = 0x10378, invalid = 0xffffffff;
  uint32_t status = 0;
  for (unsigned i = 0; i < 500; ++i) {
    status = device.rtw_read32_wide(status_reg);
    if (status == invalid) return invalid;
    if (!(status & (3u << 24))) break;
    delay_us(1);
  }
  if (status & (3u << 24)) return invalid;
  const uint32_t original = device.rtw_read32_wide(command_reg);
  if (original == invalid) return invalid;
  const uint32_t command = (uint32_t(path) << 8) | address;
  const uint32_t request = (original & ~0x7ffu) | command;
  bool posted = false;
  for (unsigned i = 0; i < 500; ++i) {
    if (!device.rtw_write32_wide(command_reg, request)) return invalid;
    delay_us(2);
    const uint32_t echo = device.rtw_read32_wide(command_reg);
    if (echo == invalid) return invalid;
    if ((echo & 0x7ffu) == command) { posted = true; break; }
  }
  if (!posted) return invalid;
  for (unsigned i = 0; i < 500; ++i) {
    status = device.rtw_read32_wide(status_reg);
    if (status == invalid) return invalid;
    if ((status & (1u << 26)) && !(status & (3u << 24))) return status & 0xfffffu;
    delay_us(5);
  }
  return invalid;
}

enum class RfChannel { Ok, Parked, Io, Channel, Band, Width };
bool probe_invalid_rf(uint32_t value) { return !value || value >= 0xfffffu; }

const char *probe_ddv_byte(uint32_t value, char (&text)[4]) {
  if (probe_invalid_rf(value)) return "io";
  std::snprintf(text, sizeof(text), "%u", unsigned(value & 0xffu));
  return text;
}

// Capture in the muted interval, print after the return attempt. Waiting for a
// log pipe must not delay LCK, close the TX gate late, or lengthen the visit.
struct ProbeDdvLog {
  struct Sample { const char *phase, *stage; uint32_t a, b; };
  Sample samples[6]; // home + two samples per leg + optional failed return recheck
  unsigned count = 0;
  void record(const char *phase, const char *stage, uint32_t a, uint32_t b) {
    if (count < sizeof(samples) / sizeof(samples[0])) samples[count++] = {phase, stage, a, b};
  }
  ~ProbeDdvLog() {
    for (unsigned i = 0; i < count; ++i) {
      const auto &s = samples[i];
      char a[4], b[4];
      std::fprintf(stderr, "rtl-sta: probe-ddv phase=%s stage=%s a=%s b=%s\n",
                   s.phase, s.stage, probe_ddv_byte(s.a, a), probe_ddv_byte(s.b, b));
    }
  }
};

const char *probe_field(RfChannel result) {
  switch (result) {
  case RfChannel::Ok: return "ok";
  case RfChannel::Parked: return "parked";
  case RfChannel::Channel: return "channel";
  case RfChannel::Band: return "band";
  case RfChannel::Width: return "width";
  default: return "io";
  }
}
RfChannel probe_channel(uint32_t value, uint8_t channel, bool allow_parked = false) {
  if (probe_invalid_rf(value)) return RfChannel::Io;
  // Observed path B on this C852, channel field and band bits clear, with the
  // vendor's fixed bit 12 and 20-MHz BW bits. No unrelated RF values qualify.
  if (allow_parked && value == 0x01c00u) return RfChannel::Parked;
  if ((value & 0xffu) != channel) return RfChannel::Channel;
  if ((value & 0x30300u) != 0x10100u) return RfChannel::Band;
  if ((value & 0xc00u) != 0xc00u) return RfChannel::Width;
  return RfChannel::Ok;
}
bool probe_context(const char *reason) {
  std::fprintf(stderr, "rtl-sta: probe-context=%s\n", reason);
  return false;
}
}

bool HalKestrel::arm_secondary_awdl(const uint8_t own[6]) {
  if (_awdl_port_owned || !port_has_net_type(reg::MAC_AX_NET_TYPE_INFRA)) return false;
  const uint32_t original = _device.rtw_read32(kPort1);
  if (original == 0xffffffff || (original & (kPortEnable | kPortTypeMask))) return false;
  _awdl_port_owned = true; // From here any partial arm must be unwound.
  _awdl_port_saved = original;
  if (!register_sta_role(kSecondaryId, 0, kSecondaryId)) return false;
  if (!_fw.fw_upd_addr_cam(kSecondaryId, own, reg::MAC_AX_NET_TYPE_ADHOC,
                           kSecondaryId, kSecondaryId, kAwdlNetwork, nullptr, 0, kSecondaryId)) return false;
  if (!_fw.fw_upd_cctl_basic(kSecondaryId, kSecondaryId, reg::MAC_AX_OFDM6, 1, 0, false)) return false;
  _device.rtw_write32(kPort1, (original & ~kBeaconTx) | kPort1Adhoc | kPortEnable);
  const uint32_t readback = _device.rtw_read32(kPort1);
  return readback != 0xffffffff &&
         (readback & (kPortEnable | kPortTypeMask | kBeaconTx)) == (kPort1Adhoc | kPortEnable) &&
         port_has_net_type(reg::MAC_AX_NET_TYPE_INFRA);
}

bool HalKestrel::clear_secondary_awdl() {
  if (!_awdl_port_owned) return true;
  // Disable the secondary port before invalidating its address and BSSID
  // entries. A rejected teardown is surfaced to the bench for OEM restoration.
  _device.rtw_write32(kPort1, _awdl_port_saved);
  const uint8_t empty[6]{};
  const bool cam = _fw.fw_upd_addr_cam(kSecondaryId, empty, reg::MAC_AX_NET_TYPE_NO_LINK,
                                       kSecondaryId, kSecondaryId, empty, nullptr, 0, kSecondaryId, false);
  const bool role = _fw.fw_role_maintain(kSecondaryId, reg::MAC_AX_SELF_ROLE_CLIENT,
                                         reg::MAC_AX_WIFI_ROLE_STATION, reg::MAC_AX_ROLE_REMOVE, 0, kSecondaryId);
  const uint32_t readback = _device.rtw_read32(kPort1);
  const bool cleared = cam && role && readback != 0xffffffff &&
      (readback & (kPortEnable | kPortTypeMask | kBeaconTx)) ==
          (_awdl_port_saved & (kPortEnable | kPortTypeMask | kBeaconTx));
  if (cleared) _awdl_port_owned = false;
  return cleared;
}

bool HalKestrel::probe_station_channel(uint8_t home, uint8_t target, uint64_t &out_us,
                                       uint64_t &dwell_us, uint64_t &back_us, bool &return_failed) {
  using Clock = std::chrono::steady_clock;
  auto elapsed = [](Clock::time_point start) -> uint64_t {
    return static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(Clock::now() - start).count());
  };
  // halrf_ctl_band_ch_bw_8852c writes two digital channel registers. In
  // non-DBCC mode halrf_lck_8852c drives and polls the shared RF synthesizer
  // on A. Some C852 boards report B's analog RF18 with a zero channel here.
  bool baseline_parked = false;
  ProbeDdvLog ddv;
  auto tuned = [&](uint8_t ch, const char *phase, bool baseline, bool report) {
    const uint32_t port = _device.rtw_read32(reg::R_AX_PORT_CFG_P0);
    constexpr uint32_t infra = uint32_t(reg::MAC_AX_NET_TYPE_INFRA) << reg::B_AX_NET_TYPE_P0_SH;
    if (port == 0xffffffff || (port & (kPortEnable | kPortTypeMask)) != (kPortEnable | infra))
      return probe_context("port");
    const uint32_t dbcc = _device.rtw_read32_wide(0x14970); // halbb_ctrl_dbcc_8852c, BB 0x4970[0]
    if (dbcc == 0xffffffff || (dbcc & 1u)) return probe_context("dbcc");
    const auto a = probe_channel(probe_read_dav(_device, 0, 0x18), ch);
    const auto b = probe_channel(probe_read_dav(_device, 1, 0x18), ch, true);
    const uint32_t word_a = kestrel_halrf_read_rf(_halrf_ctx, 0, 0x10018);
    const uint32_t word_b = kestrel_halrf_read_rf(_halrf_ctx, 1, 0x10018);
    const auto da = probe_channel(word_a, ch);
    const auto db = probe_channel(word_b, ch);
    const uint32_t lck = probe_read_dav(_device, 0, 0xb7);
    const bool lock_io = lck >= 0xfffffu;
    const bool busy = (lck & (1u << 8)) != 0;
    if (baseline) baseline_parked = b == RfChannel::Parked;
    const bool correct = a == RfChannel::Ok && da == RfChannel::Ok && db == RfChannel::Ok &&
        b == (baseline_parked ? RfChannel::Parked : RfChannel::Ok) && !lock_io && !busy;
    if (report || !correct) {
      ddv.record(phase, "final", word_a, word_b);
      std::fprintf(stderr, "rtl-sta: probe-rf phase=%s a=%s b=%s da=%s db=%s lock=%s\n",
                   phase, probe_field(a), probe_field(b), probe_field(da), probe_field(db),
                   lock_io ? "io" : busy ? "busy" : "ok");
    }
    // halbb_ctrl_ch_8852c programs PHY0's center frequency and SCO
    // compensation separately from the analog and digital RF channel registers.
    const uint32_t center = _device.rtw_read32_wide(0x14e30);
    const uint32_t sco = _device.rtw_read32_wide(0x14974);
    const uint32_t mhz = 5000u + 5u * ch;
    const uint32_t expected_sco = ((1u << 18) + mhz / 2u) / mhz;
    if (center == 0xffffffff || sco == 0xffffffff || (center & 0x1fffu) != mhz ||
        (sco & 0x7fu) != expected_sco) return probe_context("baseband");
    return correct;
  };
  auto muted = [&] {
    const uint32_t state = _device.rtw_read32(reg::R_AX_CMAC_FUNC_EN);
    return state != 0xffffffff && (state & kCmacRxEnable) == kCmacRxEnable && !(state & kCmacTxEnable);
  };
  auto fail = [](const char *check) {
    std::fprintf(stderr, "rtl-sta: probe-check=%s\n", check);
    return false;
  };
  auto tune = [&](uint8_t ch, const char *phase) {
    try {
      // rtw8852c_set_channel programs BB (including its reset) before RF.
      // Generic fast_retune skips BB center/SCO and resets BB after the RF
      // write. Keep the association's MAC context, and perform the C852 PHY
      // sequence while CMAC TX is muted. No calibrations that emit RF tones.
      kestrel_halbb_ctrl_bw_ch(_halbb_ctx, ch, ch, CHANNEL_WIDTH_20, _cur_band_type);
      set_txpwr_dbm(static_cast<int16_t>(_txpwr_dbm_q2 + _txpwr_offset_qdb));
      const bool ddv_written = probe_program_rf_channel(ch);
      const uint32_t word_a = kestrel_halrf_read_rf(_halrf_ctx, 0, 0x10018);
      const uint32_t word_b = kestrel_halrf_read_rf(_halrf_ctx, 1, 0x10018);
      ddv.record(phase, "pre-lck", word_a, word_b);
      kestrel_halrf_lck(_halrf_ctx);
      const bool channel_verified = tuned(ch, phase, false, true);
      return ddv_written && channel_verified;
    } catch (...) {
      return false;
    }
  };
  out_us = dwell_us = back_us = 0;
  return_failed = false;
  const char *invalid = nullptr;
  if (!_halrf_ctx) invalid = "halrf";
  else if (!_halbb_ctx) invalid = "baseband";
  else if (_variant != ChipVariant::C8852C || !_pcie) invalid = "device";
  else if (_awdl_port_owned) invalid = "awdl";
  else if (home != 36 || target != 149 || _cur_primary != home || _cur_center != home) invalid = "channels";
  else if (_cur_band_type != 1) invalid = "band";
  else if (_cur_width_mhz != 20) invalid = "width";
  if (invalid) { probe_context(invalid); return fail("home-readback"); }
  if (!tuned(home, "home", true, true)) return fail("home-readback");
  const uint32_t prior = _device.rtw_read32(reg::R_AX_CMAC_FUNC_EN);
  constexpr uint32_t required = kCmacRxEnable | kCmacTxEnable;
  if (prior == 0xffffffff || (prior & required) != required) return fail("tx-gate");

  // CMAC TX gates both queued traffic and automatic replies; leave the RX,
  // DMA, queue state, firmware role, addresses and WPA2 keys alone. Give the
  // last in-flight PPDU time to finish on the AP's channel before retuning.
  _device.rtw_write32(reg::R_AX_CMAC_FUNC_EN, prior & ~kCmacTxEnable);
  const char *failure = nullptr;
  const bool gated = muted();
  if (gated) std::this_thread::sleep_for(std::chrono::milliseconds(10));
  if (!gated || !muted()) {
    failure = "tx-gate";
  } else {
    auto start = Clock::now();
    const bool visited = tune(target, "visit");
    out_us = elapsed(start);
    if (!muted()) {
      failure = "tx-gate";
      _device.rtw_write32(reg::R_AX_CMAC_FUNC_EN, prior & ~kCmacTxEnable);
    } else if (visited) {
      start = Clock::now();
      std::this_thread::sleep_for(std::chrono::milliseconds(20));
      dwell_us = elapsed(start);
      if (!muted()) {
        failure = "tx-gate";
        _device.rtw_write32(reg::R_AX_CMAC_FUNC_EN, prior & ~kCmacTxEnable);
      }
    } else {
      failure = "visit-readback";
    }
    // Always try to return, even on a partial/throwing outbound tune.
    start = Clock::now();
    const bool home_locked = tune(home, "return");
    back_us = elapsed(start);
    if (!home_locked) {
      return_failed = true;
      return fail("return-readback"); // Keep TX gated until OEM restoration.
    }
  }
  if (!tuned(home, "return", false, false)) { return_failed = true; return fail("return-readback"); }
  const uint32_t state = _device.rtw_read32(reg::R_AX_CMAC_FUNC_EN);
  if (state == 0xffffffff || (state & kCmacRxEnable) != kCmacRxEnable) {
    return_failed = true;
    return fail("tx-restore");
  }
  _device.rtw_write32(reg::R_AX_CMAC_FUNC_EN, state | kCmacTxEnable);
  const uint32_t restored = _device.rtw_read32(reg::R_AX_CMAC_FUNC_EN);
  if (restored == 0xffffffff || (restored & reg::CMAC_FUNC_EN_BITS) != (prior & reg::CMAC_FUNC_EN_BITS)) {
    return_failed = true;
    return fail("tx-restore");
  }
  return failure ? fail(failure) : true;
}
