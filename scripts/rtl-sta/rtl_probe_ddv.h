// SPDX-License-Identifier: GPL-2.0-only
#pragma once

#include <array>
#include <cstdint>

namespace rtl_probe {

// halrf_ctl_band_ch_bw_8852c uses synchronous C callbacks with no return
// value. Capture only its DDV channel writes on this thread and device.
class DdvWrites {
  struct Result {
    const char *status = "missing";
    const char *upper = "unknown";
    bool matched = false;
  };
  std::array<Result, 2> results_{};
  const void *owner_;
  DdvWrites *previous_;
  inline static thread_local DdvWrites *active_ = nullptr;

public:
  explicit DdvWrites(const void *owner) : owner_(owner), previous_(active_) { active_ = this; }
  DdvWrites(const DdvWrites &) = delete;
  DdvWrites &operator=(const DdvWrites &) = delete;
  ~DdvWrites() { active_ = previous_; }

  static DdvWrites *for_device(const void *owner) {
    return active_ && active_->owner_ == owner ? active_ : nullptr;
  }
  const char *status(unsigned path) const { return results_[path].status; }
  const char *upper(unsigned path) const { return results_[path].upper; }
  bool confirmed() const { return results_[0].matched && results_[1].matched; }

  // Vendor halbb_write_rf_reg_8852c_d passes the 20-bit RF mask to
  // halbb_set_reg, which preserves the other 12 bits of the MMIO word.
  template<class Device, class Delay>
  void write(Device &device, uint8_t path, uint32_t value, Delay settle) {
    constexpr uint32_t mask = 0xfffffu;
    const uint32_t address = (path == 0 ? 0x1e060u : 0x1f060u);
    auto &result = results_[path];
    result = {"io", "unknown", false};
    const uint32_t before = device.rtw_read32_wide(address);
    if (before == 0xffffffffu) return;
    result.upper = (before & ~mask) ? "set" : "zero";
    const uint32_t wanted = value & mask;
    if (!device.rtw_write32_wide(address, (before & ~mask) | wanted)) return;
    settle();
    // Some Windows transport failures are only logged. Read the device once
    // after the documented settle delay, without retrying the write.
    const uint32_t after = device.rtw_read32_wide(address);
    if (after == 0xffffffffu) return;
    result.matched = (after & mask) == wanted;
    if (result.matched) result.status = "ok";
    else result.status = (after & mask) == (before & mask) ? "old" : "other";
  }
};

} // namespace rtl_probe
