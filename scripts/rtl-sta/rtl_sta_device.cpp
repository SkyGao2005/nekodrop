// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_sta_device.h"

#include <algorithm>
#include <cstring>

#include "IRadio.h"
#include "RadiotapBuilder.h"

namespace {
constexpr uint8_t kAwdlBssid[6] = {0x00, 0x25, 0x00, 0xff, 0x94, 0x73};
constexpr uint64_t kLastPn = (uint64_t{1} << 48) - 1;

bool individual(const uint8_t *addr) {
  return !(addr[0] & 1) && std::any_of(addr, addr + 6, [](uint8_t b) { return b != 0; });
}

bool equals(const uint8_t *a, const uint8_t *b) { return std::memcmp(a, b, 6) == 0; }

// Wipe the small software copy used to recognize a confirmed key reinstall.
// The underlying CNG key object is separately destroyed by ccmp::Key::clear.
void wipe(uint8_t *p, size_t n) {
  volatile uint8_t *dst = p;
  while (n--) *dst++ = 0;
}
} // namespace

RtlStaDevice::RtlStaDevice(IRadio &radio, uint8_t channel)
    : _radio(radio), _channel(channel),
      _radiotap(devourer::build_stream_radiotap(devourer::TxMode{}, /*no_ack=*/false)) {}

RtlStaDevice::~RtlStaDevice() { sta_leave(); }

bool RtlStaDevice::KeySlot::same(const uint8_t *key) const {
  return cipher.valid() && std::equal(bytes.begin(), bytes.end(), key);
}

bool RtlStaDevice::KeySlot::install(const uint8_t *key, uint64_t floor) {
  if (same(key)) {
    for (auto &last : received) last = std::max(last, floor);
    return true;
  }
  clear();
  if (!cipher.set(key)) return false;
  std::copy_n(key, bytes.size(), bytes.begin());
  received.fill(floor);
  return true;
}

void RtlStaDevice::KeySlot::clear() {
  cipher.clear();
  wipe(bytes.data(), bytes.size());
  received.fill(0);
}

bool RtlStaDevice::sta_join(const StaParams &p) {
  if (ap_channel_change()) return false;
  sta_leave();
  if (_restore_failed) return false;
  const auto actual = _radio.GetSelectedChannel();
  const auto caps = _radio.GetAdapterCaps();
  if (caps.generation != devourer::ChipGeneration::Kestrel || caps.chip_id != 0x52 ||
      std::strcmp(caps.transport, "pcie") != 0 || !p.channel || p.channel != _channel ||
      actual.Channel != _channel || actual.ChannelWidth != CHANNEL_WIDTH_20 || actual.Band == 6 ||
      p.width != 20 || !individual(p.addr) || !individual(p.bssid) || equals(p.addr, p.bssid))
    return false;
  _params = p;
  if (!set_identity(0)) {
    _restore_failed = !_radio.ClearStationIdentity();
    return false;
  }
  _armed = true;
  return true;
}

bool RtlStaDevice::set_identity(uint16_t aid) {
  devourer::MacAddr own, bssid;
  std::copy_n(_params.addr, 6, own.bytes.begin());
  std::copy_n(_params.bssid, 6, bssid.bytes.begin());
  return _radio.SetInfrastructureStationIdentity(own, bssid, aid);
}

void RtlStaDevice::sta_join_update(const StaParams &p) {
  if (_armed && p.channel == _channel && p.width == 20 && equals(_params.addr, p.addr) &&
      equals(_params.bssid, p.bssid))
    _params = p;
}

bool RtlStaDevice::sta_associated(uint16_t aid, uint8_t) {
  const uint16_t id = aid & 0x3fff;
  _associated = _armed && id >= 1 && id <= 2007 && set_identity(id);
  return _associated;
}

bool RtlStaDevice::sta_set_key(bool group, unsigned index, const uint8_t key[16]) {
  if (group) return sta_set_group_key(index, key, 0);
  if (!_associated || index != 0 || !key) return false;
  const bool same = _pairwise.same(key);
  if (!_pairwise.install(key, 0)) return false;
  if (!same) _tx_pn = 0;
  return true;
}

bool RtlStaDevice::sta_set_group_key(unsigned index, const uint8_t key[16], uint64_t rsc) {
  if (!_associated || index >= _group.size() || !key || rsc > kLastPn) return false;
  auto &slot = _group[index];
  if (!slot.install(key, rsc)) return false;
  // An AP can move the same GTK to a different index. Keep the floors when
  // it does and retire its old index; a Key ID is not a new CCMP nonce space.
  for (auto &old : _group) {
    if (&old == &slot || !old.same(key)) continue;
    for (size_t i = 0; i < slot.received.size(); ++i)
      slot.received[i] = std::max(slot.received[i], old.received[i]);
    old.clear();
  }
  return true;
}

void RtlStaDevice::sta_advance_group_rsc(unsigned index, uint64_t rsc) {
  if (!_associated || index >= _group.size() || !_group[index].cipher.valid() || rsc > kLastPn) return;
  for (auto &last : _group[index].received) last = std::max(last, rsc);
}

int RtlStaDevice::sta_transmit(const uint8_t *frame, size_t len, const TxRate &, bool encrypt) {
  // All station uplinks (including directed probes) use the AP as receiver.
  // Start with the OFDM basic rate at 20 MHz for the association bench.
  if (!_armed || _restore_failed || !frame || len < 24 || !equals(frame + 4, _params.bssid) ||
      !equals(frame + 10, _params.addr) || encrypt != ((frame[1] & 0x40) != 0))
    return -1;
  const unsigned type = frame[0] & 0x0c;
  if (type == 0) {
    if ((frame[1] & 3) || !equals(frame + 16, _params.bssid) || encrypt) return -1;
    if (frame[0] == 0xb0 && (len < 30 || frame[24] != 0 || frame[25] != 0)) return -1;
  } else if (type != 8 || (frame[1] & 3) != 1 || !_associated) {
    return -1;
  }
  if (encrypt) {
    if (!_pairwise.cipher.valid() || _tx_pn == kLastPn) return -1;
    if (!_pairwise.cipher.seal(frame, len, ++_tx_pn, 0, _sealed)) return -1;
    frame = _sealed.data();
    len = _sealed.size();
  }
  _tx.assign(_radiotap.begin(), _radiotap.end());
  _tx.insert(_tx.end(), frame, frame + len);
  return !ap_channel_change() && _radio.send_packet(_tx.data(), _tx.size()) ? 0 : -1;
}

bool RtlStaDevice::receive(const uint8_t *f, size_t len, bool fcs_present, bool crc_error, int dbm, RxFrame &out) {
  if (!_armed || crc_error || !f || len < 24u + (fcs_present ? 4u : 0u)) return false;
  if (fcs_present) len -= 4;
  if ((f[0] & 3) || !equals(f + 10, _params.bssid) || (!(f[4] & 1) && !equals(f + 4, _params.addr)))
    return false;
  const bool mgmt = (f[0] & 0x0c) == 0;
  if (mgmt) {
    if ((f[1] & 0x43) || !equals(f + 16, _params.bssid)) return false; // PMF is not negotiated
  } else if ((f[0] & 0x0c) != 8 || (f[1] & 3) != 2 || !_associated) {
    return false;
  }
  out = RxFrame{f, len, static_cast<int8_t>(std::clamp(dbm, -127, 0)), _channel, 0, 0, false};
  if (!(f[1] & 0x40)) return true; // WifiStation gates plaintext EAPOL on its handshake state
  const size_t h = ccmp::header_len(f, len);
  if (!h || len < h + ccmp::kHeaderLen + ccmp::kMicLen || (f[1] & 4) || (f[22] & 0xf)) return false;
  const uint8_t *ccmp_hdr = f + h;
  const unsigned index = ccmp_hdr[3] >> 6;
  if ((ccmp_hdr[3] & 0x3f) != 0x20 || ccmp_hdr[2] != 0 || (!(f[4] & 1) && index != 0)) return false;
  const bool qos = (f[0] & 0x80) != 0;
  if (qos && (f[24] & 0x80)) return false; // no SPP A-MSDU was negotiated
  const unsigned tid = qos ? f[24] & 15 : 0;
  auto &slot = (f[4] & 1) ? _group[index] : _pairwise;
  const uint64_t pn = ccmp::packet_number(ccmp_hdr);
  if (pn <= slot.received[tid] || !slot.cipher.open(f, len, _plaintext)) return false;
  slot.received[tid] = pn;
  out.data = _plaintext.data();
  out.len = _plaintext.size();
  out.status = kStaRxDecDone | kStaRxMicOk;
  out.mic_stripped = true;
  return true;
}

bool RtlStaDevice::arm_awdl(const uint8_t own[6], const uint8_t bssid[6]) {
  if (ap_channel_change() || !_armed || !_associated || !_pairwise.cipher.valid() || _restore_failed || _probe_attempts ||
      !own || !bssid || !individual(own) || !equals(bssid, kAwdlBssid) ||
      equals(own, _params.addr) || equals(own, _params.bssid) || equals(own, bssid) ||
      equals(_params.bssid, bssid))
    return false;
  if (_awdl_armed) return equals(own, _awdl_addr.data());
  _awdl_attempted = true;
  devourer::MacAddr awdl;
  std::copy_n(own, 6, awdl.bytes.begin());
  if (!_radio.ArmConcurrentAwdl(awdl)) {
    if (!_radio.ClearConcurrentAwdl()) _restore_failed = true;
    return false;
  }
  _awdl_addr = awdl.bytes;
  _awdl_armed = true;
  return true;
}

bool RtlStaDevice::send_awdl(const uint8_t *wire, size_t len) {
  if (!_awdl_armed || _restore_failed || !wire || len < 8 || len > 16384 || wire[0] != 0) return false;
  const size_t rt = wire[2] | (size_t(wire[3]) << 8);
  if (rt < 8 || rt > len || len - rt < 32) return false;
  const uint8_t *f = wire + rt;
  if ((f[1] & 0x43) || !equals(f + 10, _awdl_addr.data()) || !equals(f + 16, kAwdlBssid)) return false;
  constexpr uint8_t action[] = {0x7f, 0x00, 0x17, 0xf2, 0x08};
  constexpr uint8_t snap[] = {0xaa, 0xaa, 0x03, 0x00, 0x17, 0xf2, 0x08, 0x00};
  if (f[0] == 0xd0) {
    if (len - rt < 40 || std::memcmp(f + 24, action, sizeof(action)) != 0) return false;
  } else if (f[0] != 0x08 || std::memcmp(f + 24, snap, sizeof(snap)) != 0) {
    return false;
  }
  // Both identities use the same fixed 20 MHz rate. OWL supplies an MPDU without FCS.
  _tx.assign(_radiotap.begin(), _radiotap.end());
  _tx.insert(_tx.end(), f, wire + len);
  return !ap_channel_change() && _radio.SendConcurrentAwdl(_tx.data(), _tx.size());
}

bool RtlStaDevice::disarm_awdl() {
  if (!_awdl_armed) return !_restore_failed;
  _awdl_armed = false;
  _awdl_addr.fill(0);
  if (!_radio.ClearConcurrentAwdl()) _restore_failed = true;
  return !_restore_failed;
}

bool RtlStaDevice::excursion(uint8_t target, Excursion &result) {
  result = {};
  if (ap_channel_change() || !_armed || !_associated || !_pairwise.cipher.valid() || _awdl_attempted || _restore_failed ||
      _probe_failed || _probe_attempts >= 3 || _channel != 36 || target != 149)
    return false;
  ++_probe_attempts;
  const bool ok = _radio.ProbeStationChannel(target, result.out_us, result.dwell_us, result.back_us,
                                            result.return_failed);
  if (result.return_failed) _restore_failed = true;
  _probe_failed = !ok || result.return_failed;
  return !_probe_failed;
}

void RtlStaDevice::sta_leave() {
  if (_probe_attempts) _probe_failed = true; // A round cannot continue across a new association.
  disarm_awdl();
  if (_armed && !_radio.ClearStationIdentity()) _restore_failed = true;
  _armed = _associated = false;
  _params = {};
  _pairwise.clear();
  for (auto &slot : _group) slot.clear();
  _tx_pn = 0;
  wipe(_plaintext.data(), _plaintext.size());
  _plaintext.clear();
  _sealed.clear();
  wipe(_tx.data(), _tx.size());
  _tx.clear();
}
