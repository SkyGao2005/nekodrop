// SPDX-License-Identifier: GPL-2.0-only
#pragma once
#include "rtl_coex_frame.h"

#include <functional>
#include <memory>
#include <string>

struct Packet;

// One AWDL daemon per concurrent session, with the same HELLO, RX, TX and
// address messages as the normal winawdl radio. Hardware callbacks execute
// exclusively on the thread calling poll()/stop().
class RtlCoexPipe {
public:
  using Mac = rtl_coex::Mac;
  struct Hardware {
    std::function<bool(const Mac &, const Mac &)> arm;
    std::function<bool(const uint8_t *, size_t)> transmit;
    std::function<bool()> disarm;
  };
  RtlCoexPipe(uint8_t channel, const Mac &infra_mac, Hardware hw);
  ~RtlCoexPipe();
  // For tests supply a private pipe name, separate from a system radio.
  bool start(const char *name = nullptr);
  const char *poll(); // nullptr while healthy, fixed error code otherwise
  bool active() const;
  void receive(const Packet &p);
  void report_counts() const;
  bool stop();

private:
  struct Impl;
  std::unique_ptr<Impl> _impl;
};
