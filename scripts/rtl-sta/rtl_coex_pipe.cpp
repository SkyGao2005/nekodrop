// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_coex_pipe.h"

#include "RxPacket.h"
#include "pipe_server.h"

#include <atomic>
#include <condition_variable>
#include <cstdio>
#include <deque>
#include <mutex>
#include <thread>

namespace {
using Kind = rtl_coex::Kind;
using Mac = rtl_coex::Mac;
struct Message { uint16_t type; std::vector<uint8_t> payload; };
struct Received { Kind kind; std::vector<uint8_t> bytes; };
constexpr size_t queue_limit = 256;
void announce(const char *line) { std::puts(line); std::fflush(stdout); }
} // namespace

struct RtlCoexPipe::Impl {
  uint8_t channel;
  Mac infra, own{};
  Hardware hw;
  std::atomic<bool> stopping{false}, gone{false}, malformed{false}, armed{false};
  bool have_filter = false;
  std::atomic<uint64_t> action_rx{0}, data_rx{0};
  uint64_t action_tx = 0, data_tx = 0;
  std::mutex mutex;
  std::condition_variable wake;
  std::deque<Message> commands;
  std::deque<Received> frames;
  std::unique_ptr<PipeServer> pipe;
  std::thread reader, writer;

  Impl(uint8_t ch, const Mac &infra_mac, Hardware hardware)
      : channel(ch), infra(infra_mac), hw(std::move(hardware)) {}

  void read_commands() {
    const radio_link_hello hello{RADIO_LINK_VERSION, channel, 20, {}};
    while (!stopping && pipe->wait_for_client()) {
      bool real_client = false;
      if (pipe->send(RADIO_LINK_HELLO, {reinterpret_cast<const uint8_t *>(&hello), sizeof(hello)})) {
        radio_link_header h;
        while (!stopping && pipe->read_exact(&h, sizeof(h))) {
          real_client = true;
          if (h.reserved || h.length > RADIO_LINK_MAX_PAYLOAD) { malformed = true; return; }
          Message m{h.type, std::vector<uint8_t>(h.length)};
          if (h.length && !pipe->read_exact(m.payload.data(), h.length)) break;
          std::unique_lock lock(mutex);
          wake.wait(lock, [&] { return stopping || commands.size() < queue_limit; });
          if (stopping) return;
          commands.push_back(std::move(m));
        }
      }
      if (real_client) break;
      pipe->drop_client(); // An empty readiness probe can precede awdld.
    }
    gone = true;
  }
  void write_frames() {
    for (;;) {
      std::unique_lock lock(mutex);
      wake.wait(lock, [&] { return stopping || !frames.empty(); });
      if (stopping) return;
      Received frame = std::move(frames.front());
      frames.pop_front();
      lock.unlock();
      if (!pipe->send(RADIO_LINK_RX, frame.bytes)) { gone = true; return; }
      (frame.kind == Kind::Action ? action_rx : data_rx).fetch_add(1);
    }
  }
  const char *handle(const Message &m) {
    const auto &p = m.payload;
    switch (m.type) {
    case RADIO_LINK_SET_CHANNEL:
      return p.size() == 1 && p[0] == channel ? nullptr : "error=coex-channel";
    case RADIO_LINK_SET_BSSID_FILTER:
      if (p.size() != 6 || !rtl_coex::matches(p.data(), rtl_coex::bssid)) return "error=coex-protocol";
      have_filter = true;
      break;
    case RADIO_LINK_SET_ADDRESS: {
      if (p.size() != 6 || (p[0] & 3) != 2 || rtl_coex::matches(p.data(), infra)) return "error=coex-identity";
      Mac address;
      std::copy(p.begin(), p.end(), address.begin());
      if (own != Mac{} && own != address) return "error=coex-identity";
      if (own == Mac{}) own = address; // Immutable once armed, including from RX.
      break;
    }
    case RADIO_LINK_TX: {
      auto frame = rtl_coex::mpdu(p);
      Kind k = rtl_coex::kind(frame);
      if (!armed || k == Kind::Other || !rtl_coex::matches(frame.data() + 10, own)) return "error=coex-protocol";
      if (hw.transmit(p.data(), p.size())) (k == Kind::Action ? action_tx : data_tx)++;
      return nullptr;
    }
    default: return "error=coex-protocol";
    }
    if (!armed && have_filter && own != Mac{}) {
      if (!hw.arm(own, rtl_coex::bssid)) return "error=coex-identity";
      armed = true;
      announce("rtl-coex: awdl-active");
    }
    return nullptr;
  }
};

RtlCoexPipe::RtlCoexPipe(uint8_t channel, const Mac &infra, Hardware hw)
    : _impl(std::make_unique<Impl>(channel, infra, std::move(hw))) {}
RtlCoexPipe::~RtlCoexPipe() { stop(); }

bool RtlCoexPipe::start(const char *name) {
  auto &s = *_impl;
  s.pipe = std::make_unique<PipeServer>(name ? name : RADIO_LINK_PIPE_NAME, [&s] { return s.stopping.load(); });
  if (!s.pipe->valid()) return false;
  s.reader = std::thread([&s] { try { s.read_commands(); } catch (...) { s.gone = true; } });
  s.writer = std::thread([&s] { try { s.write_frames(); } catch (...) { s.gone = true; } });
  announce("rtl-coex: pipe-ready");
  return true;
}

const char *RtlCoexPipe::poll() {
  auto &s = *_impl;
  if (s.malformed) return "error=coex-protocol";
  if (s.gone) return "error=coex-link-lost";
  // Bounded work per visit leaves airtime and timers for the AP station.
  for (int n = 0; n < 16; ++n) {
    std::unique_lock lock(s.mutex);
    if (s.commands.empty()) break;
    auto m = std::move(s.commands.front());
    s.commands.pop_front();
    lock.unlock();
    s.wake.notify_all();
    if (const char *error = s.handle(m)) return error;
  }
  return nullptr;
}

bool RtlCoexPipe::active() const { return _impl->armed; }

void RtlCoexPipe::receive(const Packet &p) {
  auto &s = *_impl;
  if (!s.armed || s.stopping || p.RxAtrib.crc_err || p.Data.size() + 10 > RADIO_LINK_MAX_PAYLOAD) return;
  auto frame = std::span<const uint8_t>(p.Data);
  if (p.RxAtrib.fcs_present) {
    if (frame.size() < 4) return;
    frame = frame.first(frame.size() - 4);
  }
  auto k = rtl_coex::kind(frame);
  if (k == Kind::Other || rtl_coex::matches(frame.data() + 10, s.own) ||
      (!(frame[4] & 1) && !rtl_coex::matches(frame.data() + 4, s.own))) return;
  std::lock_guard lock(s.mutex);
  if (s.frames.size() >= queue_limit || s.stopping) return;
  // Same radiotap flags/signal layout as winawdl_radio::forward_received.
  const auto dbm = static_cast<uint8_t>(-110 + p.RxAtrib.rssi[0]);
  Received rx{k, {0, 0, 10, 0, 0x22, 0, 0, 0, static_cast<uint8_t>(p.RxAtrib.fcs_present ? 16 : 0), dbm}};
  rx.bytes.insert(rx.bytes.end(), p.Data.begin(), p.Data.end());
  s.frames.push_back(std::move(rx));
  s.wake.notify_all();
}

void RtlCoexPipe::report_counts() const {
  auto &s = *_impl;
  std::printf("rtl-coex: frames action_tx=%llu action_rx=%llu data_tx=%llu data_rx=%llu\n",
      static_cast<unsigned long long>(s.action_tx), static_cast<unsigned long long>(s.action_rx.load()),
      static_cast<unsigned long long>(s.data_tx), static_cast<unsigned long long>(s.data_rx.load()));
  std::fflush(stdout);
}

bool RtlCoexPipe::stop() {
  auto &s = *_impl;
  {
    std::lock_guard lock(s.mutex);
    s.stopping = true;
  }
  s.wake.notify_all();
  if (s.reader.joinable()) s.reader.join();
  if (s.writer.joinable()) s.writer.join();
  if (!s.armed.exchange(false)) return true;
  bool ok = s.hw.disarm();
  announce("rtl-coex: awdl-ended");
  return ok;
}
