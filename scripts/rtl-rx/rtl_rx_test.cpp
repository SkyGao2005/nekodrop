// SPDX-License-Identifier: GPL-2.0-only
// Exercise the production forwarding path with synthetic 802.11 frames.
// The patcher extracts that path from the same source it builds for the radio.
#include <algorithm>
#include <array>
#include <atomic>
#include <chrono>
#include <cstdint>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <utility>
#include <vector>
#include "RxPacket.h"
#include "block_ack.h"
#include "frame_capture.h"
#include "rate_ladder.h"
#include "reorder_buffer.h"
#include "rtl_rx_stats.h"

struct TestFrame {
  std::vector<uint8_t> bytes;
  rx_pkt_attrib attributes{};
};
struct PipeServer {
  bool open = true;
  bool write_ok = true;
  std::vector<std::vector<uint8_t>> writes;
  bool connected() const { return open; }
  bool send(int, const std::vector<uint8_t> &message) {
    if (!open || !write_ok) return false;
    writes.push_back(message);
    return true;
  }
};
bool g_devourer_should_stop = false;
#include "radio_link.h"
#include "rtl_rx_path.inc"

static void check(bool ok, const char *description) {
  if (!ok) {
    std::fprintf(stderr, "FAIL: %s\n", description);
    std::exit(1);
  }
}

int main() {
  const Mac bssid{0x02, 1, 2, 3, 4, 5}, own{0x02, 2, 2, 3, 4, 5};
  const Mac peer{0x02, 3, 2, 3, 4, 5}, group{0x33, 0x33, 0, 0, 0, 0xfb};
  Session session;
  PipeServer pipe;
  std::vector<uint8_t> message;
  session.own.set(own);
  auto frame = [&](const Mac &target) {
    TestFrame p;
    p.bytes.resize(32);
    p.bytes[0] = kFrameTypeData;
    std::copy(target.begin(), target.end(), p.bytes.begin() + kReceiverOffset);
    std::copy(peer.begin(), peer.end(), p.bytes.begin() + kSenderOffset);
    std::copy(bssid.begin(), bssid.end(), p.bytes.begin() + kBssidOffset);
    return p;
  };
  auto receive = [&](TestFrame f) {
    const Packet packet{f.attributes, std::span<uint8_t>(f.bytes)};
    forward_received(packet, pipe, session, nullptr, message);
  };
  receive(frame(group));
  check(session.rx.data == 0 && pipe.writes.size() == 1, "pipe probe excluded from counters");
  session.rx.active = true;
  receive(frame(group));
  check(session.rx.bssid_unset == 1 && session.rx.group == 1, "unfiltered group Data");
  session.bssid_filter.set(bssid);

  TestFrame bad = frame(group);
  bad.attributes.crc_err = true;
  receive(bad);
  bad.attributes.crc_err = false;
  bad.bytes.resize(1);
  receive(bad);
  bad = frame(own);
  bad.bytes[kBssidOffset + 1] ^= 1;
  receive(bad);
  bad = frame(group);
  bad.bytes[kBssidOffset + 1] ^= 1;
  receive(bad);
  check(pipe.writes.size() == 2 && session.rx.crc == 1 && session.rx.short_header == 1 &&
        session.rx.bssid_drop == 2, "CRC, short and foreign BSSID drops");

  TestFrame action = frame(group);
  action.bytes[0] = 0xd0;
  receive(action);
  check(pipe.writes.size() == 3 && session.rx.pipe_ok == 1, "management outside Data counters");
  TestFrame plain = frame(peer);
  plain.attributes.fcs_present = false;
  receive(plain);
  check(pipe.writes.back()[8] == 0 && session.rx.other == 1, "unicast with no FCS");
  TestFrame qos = frame(own);
  qos.bytes[0] = kFrameControlQosData;
  qos.bytes[kQosControlOffset] = 0x80; // A-MSDU present, TID 0
  qos.attributes.fcs_present = true;
  receive(qos);
  const auto &wire = pipe.writes.back();
  check(wire[8] == kRadiotapFlagFcsAtEnd && wire.size() == kRadiotapBytes + qos.bytes.size() &&
        std::equal(qos.bytes.begin(), qos.bytes.end(), wire.begin() + kRadiotapBytes),
        "QoS/A-MSDU bytes and FCS flag preserved");

  session.reorder.start(peer, 0, 0, pipe);
  qos.bytes[kSequenceOffset] = 0x10;
  receive(qos);
  check(session.rx.reorder_in == 1 && session.rx.reorder_out == 0, "sequence gap holds Data");
  qos.bytes[kSequenceOffset] = 0;
  receive(qos);
  check(session.rx.reorder_in == 2 && session.rx.reorder_out == 2 && session.rx.pipe_ok == 5,
        "reorder releases both frames into pipe");
  qos.bytes[kSequenceOffset] = 0x30;
  receive(qos);
  pipe.open = false;
  session.reorder.stop(pipe);
  check(session.rx.reorder_out == 3 && session.rx.pipe_fail == 1, "disconnect on reorder flush");
  receive(frame(own));
  pipe.open = true;
  pipe.write_ok = false;
  receive(frame(own));
  bad = frame(group);
  bad.bytes.resize(RADIO_LINK_MAX_PAYLOAD);
  receive(bad);
  check(session.rx.data == 12 && session.rx.bssid_match == 7 && session.rx.bssid_unset == 1 &&
        session.rx.group == 2 && session.rx.own == 5 && session.rx.other == 1 &&
        session.rx.oversize == 1 && session.rx.pipe_ok == 5 && session.rx.pipe_fail == 2,
        "final session totals including direct pipe failure");
  Session next;
  check(!next.rx.active && next.rx.data == 0 && next.rx.pipe_ok == 0, "new session starts empty");
  std::puts("RTL receive diagnostics OK");
}
