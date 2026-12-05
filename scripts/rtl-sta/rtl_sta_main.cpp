// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_sta_device.h"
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

  bool stopping() {
    if (g_devourer_should_stop) return true;
    char ch;
    for (;;) {
      auto input = next(ch);
      if (input == Input::Wait) return false;
      if (input == Input::Closed) return true;
      if (ch == '\n' && (_command == "quit" || _command == "quit\r")) return true;
      if (ch == '\n' || _command.size() >= 5) throw std::runtime_error("invalid bench control input");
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
  std::mutex _mutex;
  std::deque<Received> _received;
  std::thread _thread;
public:
  std::atomic<bool> done{false};
  Receiver(IRadio &radio, const StaConfig &cfg) : _radio(radio), _cfg(cfg) {}
  void start() {
    _thread = std::thread([this] {
      try {
        _radio.StartRxLoop([this](const Packet &packet) {
          if (packet.RxAtrib.crc_err || packet.Data.size() < 24 || packet.Data.size() > 12000) return;
          const auto *f = packet.Data.data();
          if (std::memcmp(f + 10, _cfg.bssid, 6) != 0 ||
              (!(f[4] & 1) && std::memcmp(f + 4, _cfg.mac, 6) != 0)) return;
          std::lock_guard lock(_mutex);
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

int serve(IRadio &radio, ControlPipe &pipe, StaConfig &cfg) {
  Receiver rx(radio, cfg);
  rx.start();
  RtlStaDevice dev(radio, cfg.channel);
  WifiStation station(dev, station_message);
  std::string error;
  bool started = station.start(cfg, error);
  SecureZeroMemory(cfg.psk_hex.data(), cfg.psk_hex.size());
  if (!started) return fail(dev.restore_failed() ? "error=clear-identity" :
      error == "the firmware refused the station context" ? "error=station-identity" : "error=tap-start");

  State previous = State::Idle;
  state_changed(station, previous);
  auto started_at = Clock::now(), sampled_at = started_at;
  int result = 0;
  std::vector<uint8_t> eth, answer;
  std::deque<Received> frames;
  while (!pipe.stopping()) {
    auto now = Clock::now();
    if (rx.done.load()) { result = fail("error=radio-rx-stopped"); break; }
    if (now - started_at >= std::chrono::minutes(3)) { result = fail("error=session-timeout"); break; }
    station.tick(static_cast<uint64_t>(std::chrono::duration_cast<std::chrono::microseconds>(
        now.time_since_epoch()).count()));
    state_changed(station, previous);
    rx.take(frames);
    for (const auto &p : frames) {
      if (station.state() == State::Failed) break;
      RxFrame decoded{};
      if (dev.receive(p.frame.data(), p.frame.size(), p.fcs, false, p.dbm, decoded) && station.owns(decoded)) {
        station.on_frame(decoded);
        state_changed(station, previous);
      }
    }
    frames.clear();
    if (station.state() == State::Failed) { result = 1; break; }
    while (station.take_addba(answer)) {
      TxRate basic;
      dev.sta_transmit(answer.data(), answer.size(), basic, false);
    }
    if (station.state() == State::Running) {
      if (now - sampled_at >= std::chrono::seconds(2)) { report_data(station); sampled_at = now; }
      // Bounded drains give the RX and shutdown paths time even on a busy TAP.
      bool tap_ok = true;
      for (int i = 0; i < 32; ++i) {
        tap_ok = station.tap().read(eth, i == 0 ? 2 : 0);
        if (!tap_ok || eth.empty()) break;
        station.on_ethernet(eth.data(), eth.size());
      }
      if (!tap_ok) { result = fail("error=tap-read"); break; }
    } else {
      Sleep(2);
    }
  }
  report_data(station);
  station.stop();
  if (dev.restore_failed()) return fail("error=clear-identity");
  return result;
}
} // namespace

int run_rtl_sta() {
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
    if (pipe.stopping()) { report("stopped"); return 0; }
    auto card = devourer::PcieTransport::Open("win", logger, devourer::PcieTransport::Config{});
    if (!card) return fail("error=proxy-open");
    if (card->pci_vendor_id() != 0x10ec || card->pci_device_id() != 0xc852) return fail("error=wrong-card");
    WiFiDriver driver(logger);
    devourer::DeviceConfig config;
    config.tx.retry_limit = 7; // Wait for unicast ACKs with the normal short retry limit.
    auto radio = driver.CreateRadioPcie(std::move(card), config);
    if (!radio) return fail("error=radio-create");
    radio->InitWrite(SelectedChannel{cfg.channel, 0, CHANNEL_WIDTH_20, 0});
    int result = pipe.stopping() ? 0 : serve(*radio, pipe, cfg);
    radio->Stop();
    radio.reset();
    report("stopped");
    return result;
  } catch (...) {
    return fail("error=radio-exception");
  }
}
