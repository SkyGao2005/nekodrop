// SPDX-License-Identifier: GPL-2.0-only
#pragma once

#include <array>
#include <atomic>
#include <cstddef>
#include <cstdint>
#include <vector>

#include "ccmp.h"
#include "sta_device.h"

class IRadio;

// Exclusive station for the PCIe RTL8852CE. The caller owns the physical
// channel and serializes all methods, including RX delivery, on one thread.
class RtlStaDevice final : public StaDevice {
public:
  RtlStaDevice(IRadio &radio, uint8_t channel);
  ~RtlStaDevice();

  // Only this one-way notification crosses from the RX worker to the owner.
  void note_ap_channel_change() { _ap_channel_change.store(true); }
  bool ap_channel_change() const { return _ap_channel_change.load(); }

  bool sta_join(const StaParams &params) override;
  bool sta_associated(uint16_t aid, uint8_t dtim) override;
  void sta_join_update(const StaParams &params) override;
  bool sta_set_key(bool group, unsigned index, const uint8_t key[16]) override;
  bool sta_set_group_key(unsigned index, const uint8_t key[16], uint64_t rsc) override;
  void sta_advance_group_rsc(unsigned index, uint64_t rsc) override;
  bool sta_set_mfp(bool on) override { return !on; }
  bool sta_set_igtk(unsigned, const uint8_t[16], uint64_t) override { return false; }
  bool sta_rate_control() override { return false; }
  bool sta_tlc() const override { return false; }
  int sta_transmit(const uint8_t *frame, size_t len, const TxRate &rate, bool encrypt) override;
  bool sta_add_rx_ba(unsigned, uint16_t, uint16_t) override { return false; }
  bool sta_remove_rx_ba(unsigned) override { return false; }
  void sta_leave() override;
  // A separate AWDL identity on the same tuned channel, after WPA2 has installed its PTK.
  bool arm_awdl(const uint8_t own[6], const uint8_t bssid[6]);
  bool send_awdl(const uint8_t *radiotap_mpdu, size_t len);
  bool disarm_awdl();
  bool awdl_armed() const { return _awdl_armed; }

  struct Excursion {
    uint64_t out_us = 0, dwell_us = 0, back_us = 0;
    bool return_failed = false;
  };
  bool excursion(uint8_t target, Excursion &result);
  bool restore_failed() const { return _restore_failed; }
  const StaParams &sta_params() const override { return _params; }

  // The caller consumes out immediately. It borrows either frame or _plaintext.
  bool receive(const uint8_t *frame, size_t len, bool fcs_present, bool crc_error, int dbm, RxFrame &out);

private:
  bool set_identity(uint16_t aid);
  struct KeySlot {
    ccmp::Key cipher;
    std::array<uint8_t, 16> bytes{};
    std::array<uint64_t, 16> received{}; // by QoS priority (non-QoS uses zero)
    bool same(const uint8_t *key) const;
    bool install(const uint8_t *key, uint64_t floor);
    void clear();
  };

  IRadio &_radio;
  std::atomic<bool> _ap_channel_change{false};
  const uint8_t _channel;
  StaParams _params{};
  bool _armed = false;
  bool _restore_failed = false;
  bool _associated = false;
  bool _awdl_armed = false, _awdl_attempted = false;
  unsigned _probe_attempts = 0;
  bool _probe_failed = false;
  std::array<uint8_t, 6> _awdl_addr{};
  KeySlot _pairwise;
  std::array<KeySlot, 4> _group;
  uint64_t _tx_pn = 0;
  std::vector<uint8_t> _plaintext;
  std::vector<uint8_t> _sealed;
  std::vector<uint8_t> _tx;
  std::vector<uint8_t> _radiotap;
};
