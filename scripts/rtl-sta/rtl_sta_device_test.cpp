// SPDX-License-Identifier: GPL-2.0-only
// No hardware: use the production CNG CCMP implementation in both directions.
#include <algorithm>
#include <array>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <thread>
#include <vector>

#include "IRadio.h"
#include "rtl_sta_device.h"
#include "kestrel/MacRegAx.h"

namespace {
struct Radio final : IRadio {
  bool c852 = true, arm_ok = true, clear_ok = true;
  unsigned arms = 0, clears = 0;
  uint8_t channel = 44;
  bool probe_ok = true, return_failed = false;
  unsigned probes = 0, awdl_arms = 0, awdl_clears = 0;
  std::vector<uint8_t> awdl_tx;
  uint16_t last_aid = 0;
  std::vector<uint8_t> last_tx;
  void Init(Action_ParsedRadioPacket, SelectedChannel) override {}
  void InitWrite(SelectedChannel) override {}
  void StartRxLoop(Action_ParsedRadioPacket) override {}
  void SetMonitorChannel(SelectedChannel) override {}
  void SetCcaMode(bool) override {}
  SelectedChannel GetSelectedChannel() override { return {channel, 0, CHANNEL_WIDTH_20, 0}; }
  devourer::AdapterCaps GetAdapterCaps() override {
    devourer::AdapterCaps caps;
    caps.generation = devourer::ChipGeneration::Kestrel;
    caps.chip_id = c852 ? 0x52 : 0x51;
    caps.transport = "pcie";
    return caps;
  }
  bool SetInfrastructureStationIdentity(const devourer::MacAddr &, const devourer::MacAddr &, uint16_t aid) override {
    last_aid = aid;
    ++arms;
    return arm_ok;
  }
  bool ClearStationIdentity() override { ++clears; return clear_ok; }
  bool ArmConcurrentAwdl(const devourer::MacAddr &) override { ++awdl_arms; return true; }
  bool ClearConcurrentAwdl() override { ++awdl_clears; return true; }
  bool SendConcurrentAwdl(const uint8_t *buf, size_t n) override {
    awdl_tx.assign(buf, buf + n);
    return true;
  }
  bool ProbeStationChannel(uint8_t target, uint64_t &out, uint64_t &dwell, uint64_t &back, bool &failed) override {
    ++probes;
    failed = return_failed;
    out = 111; dwell = 20000; back = 222;
    return probe_ok && target == 149;
  }
  bool send_packet(const uint8_t *buf, size_t n) override {
    last_tx.assign(buf, buf + n);
    return true;
  }
};

void check(bool value, const char *what) {
  if (!value) {
    std::fprintf(stderr, "FAIL: %s\n", what);
    std::exit(1);
  }
}

constexpr std::array<uint8_t, 6> ap{2, 1, 2, 3, 4, 1}, own{2, 1, 2, 3, 4, 2};
constexpr std::array<uint8_t, 6> awdl_own{2, 1, 2, 3, 4, 3}, awdl_bssid{0, 0x25, 0, 0xff, 0x94, 0x73};
constexpr std::array<uint8_t, 6> group{0x33, 0x33, 0, 0, 0, 1};
std::vector<uint8_t> frame(bool downlink, bool multicast = false, uint8_t tid = 0) {
  std::vector<uint8_t> f(34, 0);
  f[0] = 0x88; // QoS data
  f[1] = downlink ? 2 : 1;
  const auto &dest = downlink ? (multicast ? group : own) : ap;
  const auto &source = downlink ? ap : own;
  std::copy(dest.begin(), dest.end(), f.begin() + 4);
  std::copy(source.begin(), source.end(), f.begin() + 10);
  std::copy(own.begin(), own.end(), f.begin() + 16);
  f[24] = tid;
  return f;
}

void test_probe(StaParams p, const uint8_t tk[16]) {
  auto associate = [&](RtlStaDevice &dev) {
    check(dev.sta_join(p) && dev.sta_associated(7, 1) && dev.sta_set_key(false, 0, tk), "probe association");
  };
  RtlStaDevice::Excursion round;
  Radio radio;
  p.channel = radio.channel = 36;
  RtlStaDevice dev(radio, 36);
  check(!dev.excursion(149, round), "requires an association");
  {
    Radio moving;
    moving.channel = 36;
    RtlStaDevice station(moving, 36);
    associate(station);
    station.note_ap_channel_change();
    auto up = frame(false);
    up[1] |= 0x40;
    check(!station.excursion(149, round) && moving.probes == 0 &&
          !station.arm_awdl(awdl_own.data(), awdl_bssid.data()) && moving.awdl_arms == 0 &&
          station.sta_transmit(up.data(), up.size(), {}, true) < 0 && moving.last_tx.empty(),
          "AP channel change stops station TX, AWDL arm and pending trips");
    station.sta_leave();
    check(!station.restore_failed() && moving.clears == 1, "card can still be given back");
  }
  associate(dev);
  check(!dev.excursion(44, round) && !dev.excursion(36, round) && radio.probes == 0, "only visit channel 149");
  for (unsigned i = 1; i <= 3; ++i) {
    check(dev.excursion(149, round) && radio.probes == i && round.out_us == 111 && round.dwell_us == 20000 &&
          round.back_us == 222 && !round.return_failed && !dev.restore_failed(), "three independent trips on one PTK");
  }
  check(!dev.excursion(149, round) && radio.probes == 3 && !dev.arm_awdl(awdl_own.data(), awdl_bssid.data()),
        "fourth probe and concurrent AWDL refused");

  for (bool unsafe : {false, true}) {
    Radio failing;
    failing.channel = 36;
    RtlStaDevice bad(failing, 36);
    associate(bad);
    failing.probe_ok = false;
    failing.return_failed = unsafe;
    check(!bad.excursion(149, round) && bad.restore_failed() == unsafe && round.return_failed == unsafe,
          "classify failed return separately");
    check(!bad.excursion(149, round) && failing.probes == 1 && !bad.arm_awdl(awdl_own.data(), awdl_bssid.data()),
          "failure closes the experiment");
    if (unsafe) {
      auto up = frame(false);
      up[1] |= 0x40;
      check(bad.sta_transmit(up.data(), up.size(), {}, true) < 0 && failing.last_tx.empty(),
            "failed return bars station TX");
    }
  }
  Radio coex;
  coex.channel = 36;
  RtlStaDevice same_channel(coex, 36);
  associate(same_channel);
  check(same_channel.arm_awdl(awdl_own.data(), awdl_bssid.data()) && !same_channel.excursion(149, round) &&
        same_channel.disarm_awdl() && !same_channel.excursion(149, round) && coex.probes == 0,
        "standalone probe excludes even a previously disarmed AWDL port");
}
} // namespace

#include "rtl_shared_hal_test.inc"

void test_vendor_channel_programming();

int main() {
  Radio radio;
  RtlStaDevice dev(radio, 44);
  StaParams p{};
  p.channel = 44;
  std::copy(ap.begin(), ap.end(), p.bssid);
  std::copy(own.begin(), own.end(), p.addr);
  radio.c852 = false;
  check(!dev.sta_join(p) && radio.arms == 0, "other Realtek chip refused");
  radio.c852 = true;
  radio.arm_ok = false;
  check(!dev.sta_join(p) && radio.clears == 1, "failed hardware arm cleaned up");
  radio.arm_ok = true;
  check(dev.sta_join(p) && !dev.sta_associated(0, 1) && dev.sta_associated(0xc004, 1) && radio.last_aid == 4, "association context");
  const uint8_t tk[16] = {0x12}, gtk[16] = {0x34};
  check(dev.sta_set_key(false, 0, tk) && dev.sta_set_group_key(1, gtk, 8), "install pairwise and group keys");
  ccmp::Key pairwise, grouped;
  check(pairwise.set(tk) && grouped.set(gtk), "reference keys installed");

  auto uplink = frame(false);
  uplink[1] |= 0x40;
  auto sent_pn = [&]() {
    check(dev.sta_transmit(uplink.data(), uplink.size(), {}, true) == 0, "protected TX");
    const size_t off = radio.last_tx[2] | size_t(radio.last_tx[3]) << 8;
    std::vector<uint8_t> clear;
    check(off < radio.last_tx.size() && pairwise.open(radio.last_tx.data() + off, radio.last_tx.size() - off, clear),
          "TX payload authenticates");
    return ccmp::packet_number(clear.data() + 26);
  };
  check(sent_pn() == 1 && dev.sta_set_key(false, 0, tk) && sent_pn() == 2, "reinstall preserves uplink PN");
  RtlStaDevice::Excursion probe;
  check(!dev.excursion(149, probe) && radio.probes == 0, "home channel must be 36");
  check(!dev.arm_awdl(own.data(), awdl_bssid.data()) && !dev.arm_awdl(awdl_own.data(), ap.data()) &&
        dev.arm_awdl(awdl_own.data(), awdl_bssid.data()) && dev.arm_awdl(awdl_own.data(), awdl_bssid.data()) &&
        radio.awdl_arms == 1 && dev.awdl_armed(), "distinct AWDL role installed once");
  std::vector<uint8_t> wire(48, 0);
  wire[2] = 8; wire[8] = 0xd0;
  std::copy(awdl_own.begin(), awdl_own.end(), wire.begin() + 18);
  std::copy(awdl_bssid.begin(), awdl_bssid.end(), wire.begin() + 24);
  constexpr uint8_t action[] = {0x7f, 0, 0x17, 0xf2, 8};
  std::copy_n(action, sizeof(action), wire.begin() + 32);
  check(dev.send_awdl(wire.data(), wire.size()) && !radio.awdl_tx.empty() &&
        std::equal(wire.begin() + 8, wire.end(), radio.awdl_tx.end() - 40), "AWDL action takes its own TX role");
  wire[8] = 0x08;
  constexpr uint8_t snap[] = {0xaa, 0xaa, 3, 0, 0x17, 0xf2, 8, 0};
  std::copy_n(snap, sizeof(snap), wire.begin() + 32);
  check(dev.send_awdl(wire.data(), wire.size()), "AWDL data accepted");
  for (auto offset : {9, 18, 24, 36}) {
    wire[offset] ^= 1;
    check(!dev.send_awdl(wire.data(), wire.size()), "foreign or malformed AWDL frames refused");
    wire[offset] ^= 1;
  }
  check(sent_pn() == 3 && dev.disarm_awdl() && !dev.send_awdl(wire.data(), wire.size()) && radio.awdl_clears == 1,
        "AWDL leaves WPA PN intact and teardown stops its TX");
  {
    Radio joined;
    RtlStaDevice station(joined, 44);
    check(station.sta_join(p) && station.sta_associated(7, 1) && station.sta_set_key(false, 0, tk) &&
          station.arm_awdl(awdl_own.data(), awdl_bssid.data()), "second role active before CSA");
    station.note_ap_channel_change();
    check(!station.send_awdl(wire.data(), wire.size()) && joined.awdl_tx.empty() &&
          station.disarm_awdl() && joined.awdl_clears == 1, "AP move stops active AWDL TX and permits teardown");
  }
  test_probe(p, tk);
  shared_hal_test::run();
  test_vendor_channel_programming();

  RxFrame out{};
  auto rx = [&](const std::vector<uint8_t> &bytes, bool fcs = false, bool crc = false) {
    return dev.receive(bytes.data(), bytes.size(), fcs, crc, -45, out);
  };
  auto seal = [&](const ccmp::Key &key, const std::vector<uint8_t> &f, uint64_t pn, unsigned index) {
    std::vector<uint8_t> wire;
    check(key.seal(f.data(), f.size(), pn, index, wire), "make authenticated downlink");
    return wire;
  };
  auto data = seal(pairwise, frame(true), 1, 0);
  data.resize(data.size() + 4);
  check(!rx(data, true, true) && rx(data, true), "strip FCS and reject CRC errors");
  check(out.mic_stripped && out.status == (kStaRxDecDone | kStaRxMicOk) && out.len == 42, "RX decryption metadata");
  check(!rx(data, true), "drop repeated downlink");
  auto next = seal(pairwise, frame(true), 2, 0);
  auto corrupt = next;
  corrupt.back() ^= 1;
  check(!rx(corrupt) && rx(next), "a bad MIC cannot advance replay state");
  auto other = frame(true);
  other[4] ^= 0x10;
  check(!rx(seal(pairwise, other, 3, 0)), "drop frames for another station");
  check(rx(seal(pairwise, frame(true, false, 5), 1, 0)), "independent QoS receive priorities");
  check(!rx(seal(grouped, frame(true, true), 8, 1)) && rx(seal(grouped, frame(true, true), 9, 1)),
        "respect negotiated group RSC");
  check(dev.sta_set_group_key(2, gtk, 0) && !rx(seal(grouped, frame(true, true), 9, 2)) &&
        rx(seal(grouped, frame(true, true), 10, 2)), "same GTK at new index preserves replay floor");
  check(dev.sta_set_group_key(2, gtk, 13) && !rx(seal(grouped, frame(true, true), 13, 2)), "advance GTK floor");
  dev.sta_advance_group_rsc(2, 15);
  dev.sta_advance_group_rsc(2, 3);
  check(!rx(seal(grouped, frame(true, true, 7), 15, 2)) && rx(seal(grouped, frame(true, true, 7), 16, 2)),
        "refresh GTK floor for every TID without reinstalling");
  dev.sta_leave();
  check(!rx(next) && !dev.sta_set_key(false, 0, tk) && dev.sta_transmit(uplink.data(), uplink.size(), {}, true) < 0,
        "leave clears association");
  check(dev.sta_join(p) && dev.sta_associated(4, 1) && !rx(next), "previous join's keys cleared");
  radio.clear_ok = false;
  dev.sta_leave();
  check(dev.restore_failed() && !dev.sta_join(p), "unverified teardown terminates the bench");
  std::puts("RTL8852CE station adapter OK");
}
