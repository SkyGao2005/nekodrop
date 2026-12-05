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
  // Like vnd_rf_tune's bring-up diagnostics, read the two physical RF paths.
  // halrf_ctl_band_ch_bw_8852c programs RF18's channel, 5 GHz, and 20 MHz.
  auto tuned = [&](uint8_t ch) {
    constexpr uint32_t mask = 0x30fffu, five_ghz_20mhz = 0x10d00u;
    for (uint8_t path = 0; path < 2; ++path) {
      const uint32_t rf18 = kestrel_halrf_read_rf(_halrf_ctx, path, 0x18);
      const uint32_t lock = kestrel_halrf_read_rf(_halrf_ctx, path, 0xb7);
      if ((rf18 & mask) != (five_ghz_20mhz | ch) || (lock & (1u << 8))) return false;
    }
    return true;
  };
  auto muted = [&] {
    const uint32_t state = _device.rtw_read32(reg::R_AX_CMAC_FUNC_EN);
    return state != 0xffffffff && (state & kCmacRxEnable) == kCmacRxEnable && !(state & kCmacTxEnable);
  };
  auto fail = [](const char *check) {
    std::fprintf(stderr, "rtl-sta: probe-check=%s\n", check);
    return false;
  };
  auto tune = [&](uint8_t ch) {
    try {
      fast_retune(ch);
      return tuned(ch);
    } catch (...) {
      return false;
    }
  };
  out_us = dwell_us = back_us = 0;
  return_failed = false;
  if (!_halrf_ctx || _variant != ChipVariant::C8852C || !_pcie || _awdl_port_owned ||
      home != 36 || target != 149 || _cur_band_type != 1 || _cur_width_mhz != 20 ||
      !tuned(home) || !port_has_net_type(reg::MAC_AX_NET_TYPE_INFRA)) return fail("home-readback");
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
    const bool visited = tune(target);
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
    const bool home_locked = tune(home);
    back_us = elapsed(start);
    if (!home_locked) {
      return_failed = true;
      return fail("return-readback"); // Keep TX gated until OEM restoration.
    }
  }
  if (!tuned(home)) { return_failed = true; return fail("return-readback"); }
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
