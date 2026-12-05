// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_sta_device.h"
#include "rtl_sta_csa.h"
#include "rtl_coex_pipe.h"
#include "rtl_sta_profile.h"
#include "wifi_sta.h"

#include "PcieTransport.h"
#include "RxPacket.h"
#include "SignalStop.h"
#include "WiFiDriver.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <deque>
#include <mutex>
#include <stdexcept>
#include <thread>

namespace {
using Clock = std::chrono::steady_clock;
using State = WifiStation::State;
enum class Mode { Station, Managed, Concurrent, ChannelProbe };
enum class Command { Wait, Quit, Probe, Invalid };

void report(const char *text) {
  std::printf("rtl-sta: %s\n", text);
  std::fflush(stdout);
}

int fail(const char *reason) {
  report(reason);
  report("state=failed");
  return 1;
}

// The launcher writes exactly one profile followed by a blank line. Keep
// subsequent quit/EOF on this same pipe, even when sent in the same write.
class ControlPipe {
  HANDLE _pipe = GetStdHandle(STD_INPUT_HANDLE);
  std::array<char, 1024> _header{};
  std::string _command;

  enum class Input { Wait, Byte, Closed };
  Input next(char &ch) {
    DWORD pending = 0, got = 0;
    if (!PeekNamedPipe(_pipe, nullptr, 0, nullptr, &pending, nullptr)) return Input::Closed;
    if (!pending) return Input::Wait;
    if (!ReadFile(_pipe, &ch, 1, &got, nullptr) || got != 1) return Input::Closed;
    return Input::Byte;
  }

public:
  ~ControlPipe() { SecureZeroMemory(_header.data(), _header.size()); }
  bool read_profile(StaConfig &cfg) {
    if (GetFileType(_pipe) != FILE_TYPE_PIPE) return false;
    size_t size = 0, line = 0;
    const auto until = Clock::now() + std::chrono::seconds(10);
    while (size < _header.size() && Clock::now() < until && !g_devourer_should_stop) {
      auto input = next(_header[size]);
      if (input == Input::Closed) return false;
      if (input == Input::Wait) {
        Sleep(5);
        continue;
      }
      if (_header[size++] != '\n') continue;
      if (size != line + 1 && !(size == line + 2 && _header[line] == '\r')) {
        line = size;
        continue;
      }
      rtl_sta::Profile profile;
      if (!rtl_sta::parse_profile({_header.data(), line}, profile)) return false;
      cfg.ssid.assign(profile.ssid);
      cfg.psk_hex.assign(profile.psk);
      cfg.tap.assign(profile.tap);
      cfg.channel = profile.channel;
      std::copy(profile.mac.begin(), profile.mac.end(), cfg.mac);
      std::copy(profile.bssid.begin(), profile.bssid.end(), cfg.bssid);
      cfg.has_mac = cfg.wpa2_psk_only = cfg.legacy_rates_only = true;
      cfg.max_width = 20;
      SecureZeroMemory(_header.data(), _header.size());
      return true;
    }
    return false;
  }

  Command poll() {
    if (g_devourer_should_stop) return Command::Quit;
    char ch;
    for (;;) {
      auto input = next(ch);
      if (input == Input::Wait) return Command::Wait;
      if (input == Input::Closed) return Command::Quit;
      if (ch == '\n') {
        if (!_command.empty() && _command.back() == '\r') _command.pop_back();
        auto command = _command == "quit" ? Command::Quit : _command == "probe" ? Command::Probe : Command::Invalid;
        _command.clear();
        return command;
      }
      if (_command.size() >= 6) return Command::Invalid;
      _command.push_back(ch);
    }
  }
};

struct Received {
  std::vector<uint8_t> frame;
  bool fcs;
  int dbm;
};

// devourer's Packet borrows its DMA buffer. Only the control thread calls
// WifiStation and RtlStaDevice (including the software CCMP counters).
class Receiver {
  IRadio &_radio;
  const StaConfig &_cfg;
  RtlStaDevice &_dev;
  RtlCoexPipe *_awdl;
  std::atomic<unsigned> _generation{0};
  std::mutex _mutex;
  std::deque<Received> _received;
  std::thread _thread;
public:
  std::atomic<bool> done{false};
  Receiver(IRadio &radio, const StaConfig &cfg, RtlStaDevice &dev, RtlCoexPipe *awdl)
      : _radio(radio), _cfg(cfg), _dev(dev), _awdl(awdl) {}
  void start() {
    _thread = std::thread([this] {
      try {
        _radio.StartRxLoop([this](const Packet &packet) {
          const unsigned gen = _generation.load();
          if (gen & 1) return;
          if (_awdl) _awdl->receive(packet);
          if (packet.RxAtrib.crc_err || packet.Data.size() < 24 || packet.Data.size() > 12000) return;
          const auto *f = packet.Data.data();
          if (std::memcmp(f + 10, _cfg.bssid, 6) != 0 ||
              (!(f[4] & 1) && std::memcmp(f + 4, _cfg.mac, 6) != 0)) return;
          std::lock_guard lock(_mutex);
          if (gen != _generation.load()) return;
          // A full data queue must not hide a channel announcement.
          if (rtl_sta::ap_announces_move(packet.Data, packet.RxAtrib.fcs_present, packet.RxAtrib.crc_err,
                                         _cfg.bssid, _cfg.mac, _cfg.channel)) {
            _dev.note_ap_channel_change();
            return;
          }
          if (_received.size() < 256)
            _received.push_back({{packet.Data.begin(), packet.Data.end()}, packet.RxAtrib.fcs_present,
                                 -110 + packet.RxAtrib.rssi[0]});
        });
      } catch (...) {
        // Report on the control thread, independently of the driver's logger.
      }
      done.store(true);
    });
  }
  void take(std::deque<Received> &frames) {
    std::lock_guard lock(_mutex);
    _received.swap(frames);
  }
  // Odd generations exclude frames during the passive retune; an RX worker
  // that held an older DMA packet also fails the generation check above.
  bool change_generation() {
    std::lock_guard lock(_mutex);
    if (_dev.ap_channel_change()) return false;
    ++_generation;
    _received.clear();
    return true;
  }
  ~Receiver() {
    g_devourer_should_stop = true;
    _radio.StopRxLoop();
    if (_thread.joinable()) _thread.join();
  }
};

void state_changed(const WifiStation &station, State &previous) {
  const auto state = station.state();
  if (previous == state) return;
  previous = state;
  switch (state) {
  case State::Listening:      report("state=listening"); break;
  case State::Authenticating: report("state=authenticating"); break;
  case State::Associating:    report("state=associating"); break;
  case State::Handshake:      report("state=handshake"); break;
  case State::Running:        report("state=connected"); break;
  case State::Failed:         report("state=failed"); break;
  case State::Idle:           break;
  }
}

void report_data(const WifiStation &station) {
  std::printf("rtl-sta: data tx=%llu rx=%llu\n",
      static_cast<unsigned long long>(station.tx_packets()),
      static_cast<unsigned long long>(station.rx_packets()));
  std::fflush(stdout);
}

void station_message(const std::string &s) {
  // Match fixed failure prefixes; never forward SSIDs, MACs or arbitrary text.
  if (s.starts_with("station: no beacon or probe response")) report("error=ap-not-heard");
  else if (s.starts_with("station: the selected access point does not offer") ||
           s.starts_with("station: the network offers TKIP") || s.starts_with("station: the network uses WEP") ||
           s.starts_with("station: the network is WPA/WPA2 mixed")) report("error=ap-security");
  else if (s.starts_with("station: no answer to authentication")) report("error=authentication-timeout");
  else if (s.starts_with("station: authentication refused")) report("error=authentication-refused");
  else if (s.starts_with("station: no answer to association")) report("error=association-timeout");
  else if (s.starts_with("station: association refused")) report("error=association-refused");
  else if (s.starts_with("station: no 4-way handshake")) report("error=handshake-timeout");
  else if (s.starts_with("station: the access point disconnected us")) report("error=ap-disconnected");
}

int serve(IRadio &radio, ControlPipe &pipe, StaConfig &cfg, Mode mode, uint8_t target) {
  RtlStaDevice dev(radio, cfg.channel);
  std::unique_ptr<RtlCoexPipe> awdl;
  if (mode == Mode::Concurrent) {
    rtl_coex::Mac infra;
    std::copy_n(cfg.mac, infra.size(), infra.begin());
    awdl = std::make_unique<RtlCoexPipe>(cfg.channel, infra, RtlCoexPipe::Hardware{
        [&](const auto &own, const auto &bssid) { return dev.arm_awdl(own.data(), bssid.data()); },
        [&](const uint8_t *p, size_t n) { return dev.send_awdl(p, n); },
        [&] { return dev.disarm_awdl(); }});
  }
  Receiver rx(radio, cfg, dev, awdl.get());
  rx.start();
  WifiStation station(dev, station_message);
  std::string error;
  bool started = station.start(cfg, error);
  SecureZeroMemory(cfg.psk_hex.data(), cfg.psk_hex.size());
  if (!started) return fail(dev.restore_failed() ? "error=clear-identity" : dev.ap_channel_change() ? "error=ap-channel-change" :
      error == "the firmware refused the station context" ? "error=station-identity" : "error=tap-start");

  State previous = State::Idle;
  state_changed(station, previous);
  auto started_at = Clock::now(), sampled_at = started_at, last_link = started_at;
  int result = 0;
  unsigned probes = 0;
  bool listening = false;
  bool awdl_ended = false;
  bool excursion_return_failed = false;
  std::vector<uint8_t> eth, answer;
  std::deque<Received> frames;
  while (!dev.ap_channel_change()) {
    auto cmd = pipe.poll();
    if (cmd == Command::Quit) break;
    if (cmd != Command::Wait) {
      if (cmd != Command::Probe || mode != Mode::ChannelProbe || station.state() != State::Running || probes >= 3) {
        result = fail("error=probe-command");
        break;
      }
      ++probes;
      RtlStaDevice::Excursion timing{};
      if (!rx.change_generation()) break;
      const bool ok = dev.excursion(target, timing);
      rx.change_generation();
      std::printf("rtl-sta: excursion-timing home=%u target=%u out_us=%llu dwell_us=%llu back_us=%llu\n",
          unsigned(cfg.channel), unsigned(target), static_cast<unsigned long long>(timing.out_us),
          static_cast<unsigned long long>(timing.dwell_us), static_cast<unsigned long long>(timing.back_us));
      if (!ok) {
        excursion_return_failed = timing.return_failed;
        result = fail(timing.return_failed ? "error=excursion-return" : "error=excursion-failed");
        break;
      }
      report("excursion=done");
    }
    auto now = Clock::now();
    if (rx.done.load()) { result = fail("error=radio-rx-stopped"); break; }
    if (mode == Mode::Managed && station.state() == State::Running) last_link = now;
    // A user-owned connection stays up until disconnect/EOF. A station that
    // cannot join or recover still returns the card through the normal cleanup.
    bool timed_out = mode == Mode::Managed ? now - last_link >= std::chrono::seconds(90)
        : now - started_at >= std::chrono::minutes(mode == Mode::Station ? 3 : 10);
    if (timed_out) {
      result = fail("error=session-timeout");
      break;
    }
    station.tick(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(
        now.time_since_epoch()).count()));
    if (dev.ap_channel_change()) break;
    state_changed(station, previous);
    rx.take(frames);
    for (const auto &p : frames) {
      if (station.state() == State::Failed || dev.ap_channel_change()) break;
      RxFrame decoded{};
      if (dev.receive(p.frame.data(), p.frame.size(), p.fcs, false, p.dbm, decoded) && station.owns(decoded)) {
        station.on_frame(decoded);
        if (dev.ap_channel_change()) break;
        state_changed(station, previous);
      }
    }
    frames.clear();
    if (dev.ap_channel_change()) break;
    if (station.state() == State::Failed) { result = 1; break; }
    while (station.take_addba(answer)) {
      TxRate basic;
      dev.sta_transmit(answer.data(), answer.size(), basic, false);
    }
    if (station.state() == State::Running) {
      if (awdl && !awdl_ended) {
        if (!listening && !awdl->start()) { result = fail("error=coex-pipe"); break; }
        listening = true;
        if (const char *error = awdl->poll()) {
          if (dev.ap_channel_change()) break;
          if (std::string_view(error) != "error=coex-link-lost" || !awdl->active()) { result = fail(error); break; }
          // awdld closes its radio link before the service closes station stdin.
          if (!awdl->stop()) { result = fail("error=coex-identity"); break; }
          awdl_ended = true;
        }
      }
      if (now - sampled_at >= std::chrono::seconds(mode == Mode::Managed ? 30 : 2)) {
        report_data(station);
        if (awdl) awdl->report_counts();
        sampled_at = now;
      }
      // Bounded drains give the RX and shutdown paths time even on a busy TAP.
      bool tap_ok = true;
      for (int i = 0; i < 32 && !dev.ap_channel_change(); ++i) {
        tap_ok = station.tap().read(eth, i == 0 ? 2 : 0);
        if (!tap_ok || eth.empty()) break;
        station.on_ethernet(eth.data(), eth.size());
      }
      if (!tap_ok) { result = fail("error=tap-read"); break; }
    } else {
      Sleep(2);
    }
  }
  if (dev.ap_channel_change()) result = fail("error=ap-channel-change");
  report_data(station);
  if (awdl) {
    if (!awdl->stop()) result = fail("error=coex-identity");
    awdl->report_counts();
  }
  station.stop();
  if (dev.restore_failed() && !excursion_return_failed) return fail("error=clear-identity");
  return result;
}
} // namespace

int run_rtl_sta(const char *option, const char *channel_arg) {
  Mode mode = Mode::Station;
  unsigned channel = 0;
  if (std::string_view(option) == "--sta-managed") {
    mode = Mode::Managed;
  } else if (std::string_view(option) != "--sta-only") {
    mode = std::string_view(option) == "--sta-awdl" ? Mode::Concurrent : Mode::ChannelProbe;
    if (!channel_arg) return 2;
    const char *end = channel_arg + std::strlen(channel_arg);
    auto parsed = std::from_chars(channel_arg, end, channel);
    if (parsed.ec != std::errc{} || parsed.ptr != end) return 2;
    if (channel != 6 && channel != 44 && channel != 149) return 2;
    if (mode == Mode::ChannelProbe && channel != 149) return 2;
  }
  install_devourer_signal_handlers();
  ControlPipe pipe;
  struct ProfileConfig : StaConfig {
    ~ProfileConfig() { SecureZeroMemory(psk_hex.data(), psk_hex.size()); }
  } cfg;
  auto logger = std::make_shared<Logger>();
  logger->set_level(Logger::Level::Silent);
  logger->events().configure(nullptr);
  try {
    if (!pipe.read_profile(cfg)) return fail("error=profile");
    if (mode == Mode::Concurrent && cfg.channel != channel) return fail("error=coex-channel");
    if (mode == Mode::ChannelProbe && cfg.channel != 36) return fail("error=excursion-failed");
    auto command = pipe.poll();
    if (command == Command::Quit) { report("stopped"); return 0; }
    if (command != Command::Wait) return fail("error=probe-command");
    auto card = devourer::PcieTransport::Open("win", logger, devourer::PcieTransport::Config{});
    if (!card) return fail("error=proxy-open");
    if (card->pci_vendor_id() != 0x10ec || card->pci_device_id() != 0xc852) return fail("error=wrong-card");
    WiFiDriver driver(logger);
    devourer::DeviceConfig config;
    config.tx.retry_limit = 7; // Wait for unicast ACKs with the normal short retry limit.
    auto radio = driver.CreateRadioPcie(std::move(card), config);
    if (!radio) return fail("error=radio-create");
    radio->InitWrite(SelectedChannel{cfg.channel, 0, CHANNEL_WIDTH_20, 0});
    command = pipe.poll();
    int result = 0;
    if (command == Command::Wait) result = serve(*radio, pipe, cfg, mode, static_cast<uint8_t>(channel));
    else if (command != Command::Quit) result = fail("error=probe-command");
    radio->Stop();
    radio.reset();
    report("stopped");
    return result;
  } catch (...) {
    return fail("error=radio-exception");
  }
}
