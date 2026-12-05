// SPDX-License-Identifier: GPL-2.0-only
#pragma once
#include <atomic>
#include <cstdint>

// One radio process serves one real awdld client. Sampling begins at its first
// request. The RX and pipe threads may both release reordered Data frames.
struct RtlRxStats {
  std::atomic<bool> active{false};
  std::atomic<uint64_t> data{0}, crc{0}, short_header{0};
  std::atomic<uint64_t> bssid_drop{0}, bssid_match{0}, bssid_unset{0};
  std::atomic<uint64_t> group{0}, own{0}, other{0}, oversize{0};
  std::atomic<uint64_t> reorder_in{0}, reorder_out{0}, pipe_ok{0}, pipe_fail{0};

  void pipe_result(bool sent) {
    (sent ? pipe_ok : pipe_fail).fetch_add(1, std::memory_order_relaxed);
  }

  template<class Logger>
  void report(const Logger &logger, uint32_t pid, unsigned channel, const char *phase) const {
    constexpr auto order = std::memory_order_relaxed;
    logger->warn("radio: rtl-rx pid={} ch={} phase={} data={} crc={} short={} "
                 "bssid_drop={} bssid_match={} bssid_unset={} group={} own={} other={} "
                 "oversize={} reorder_in={} reorder_out={} pipe_ok={} pipe_fail={}",
                 pid, channel, phase, data.load(order), crc.load(order), short_header.load(order),
                 bssid_drop.load(order), bssid_match.load(order), bssid_unset.load(order),
                 group.load(order), own.load(order), other.load(order), oversize.load(order),
                 reorder_in.load(order), reorder_out.load(order), pipe_ok.load(order), pipe_fail.load(order));
  }
};
