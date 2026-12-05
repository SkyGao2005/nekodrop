"""Add an infrastructure port to pinned devourer. Usage: python patch-kestrel-sta.py DEVOURER."""
from pathlib import Path
import sys

src = Path(sys.argv[1]) / "src"
staged = {}


def replace(name, before, after, intermediate=None):
    path = src / name
    text = staged.get(path)
    if text is None:
        text = path.read_text(encoding="utf-8")
    if text.count(after) == 1 and before not in text.replace(after, "", 1):
        staged[path] = text
        return
    if intermediate is not None and text.count(intermediate) == 1:
        before = intermediate
    if text.count(before) != 1 or after in text:
        sys.exit(f"{name}: unexpected station patch anchor {before[:55]!r}")
    staged[path] = text.replace(before, after)


decl = "  virtual bool ClearStationIdentity() { return true; }"
replace("IRadio.h", decl, decl + """
  // C852 standalone infrastructure station: AID 0 while joining, then the AP's AID.
  virtual bool SetInfrastructureStationIdentity(const devourer::MacAddr &,
                                                const devourer::MacAddr &, uint16_t) { return false; }""")
decl = "  bool ClearStationIdentity() override;"
replace("kestrel/RtlKestrelDevice.h", decl, decl + """
  bool SetInfrastructureStationIdentity(const devourer::MacAddr &own,
                                        const devourer::MacAddr &bssid, uint16_t aid) override;""")
replace("kestrel/RtlKestrelDevice.h", "  bool _station_identity = false;",
        "  bool _infra_identity = false;\n  bool _station_identity = false;")
decl = "bool RtlKestrelDevice::ClearStationIdentity() {"
replace("kestrel/RtlKestrelDevice.cpp", decl, """bool RtlKestrelDevice::SetInfrastructureStationIdentity(const devourer::MacAddr &own,
                                                      const devourer::MacAddr &bssid, uint16_t aid) {
  if (!_tx_up || _device.is_usb() || _variant != kestrel::ChipVariant::C8852C || aid > 2007)
    return false;
  // Even a partial arm must run the hardware clear path on failure.
  _station_identity = _infra_identity = true;
  _own = own;
  _bssid = bssid;
  return _hal.set_station_identity(own.data(), bssid.data(), kestrel::reg::MAC_AX_NET_TYPE_INFRA, aid);
}

""" + decl)
replace("kestrel/RtlKestrelDevice.cpp", "  return _hal.clear_station_identity(kInjectSA);",
        """  const bool cleared = _hal.clear_station_identity(kInjectSA);
  if (!_infra_identity) return cleared;
  _infra_identity = false;
  return cleared && _hal.port_has_net_type(kestrel::reg::MAC_AX_NET_TYPE_NO_LINK);""")
replace("kestrel/HalKestrel.h",
        "  bool set_station_identity(const uint8_t own[6], const uint8_t bssid[6]);",
        """  bool set_station_identity(const uint8_t own[6], const uint8_t bssid[6],
                            uint8_t net_type = reg::MAC_AX_NET_TYPE_ADHOC, uint16_t aid = 0);
  bool port_has_net_type(uint8_t net_type);""")
replace("kestrel/HalKestrel.cpp", """bool HalKestrel::set_station_identity(const uint8_t own[6],
                                      const uint8_t bssid[6]) {""",
        """bool HalKestrel::port_has_net_type(uint8_t net_type) {
  const uint32_t port = _device.rtw_read32(reg::R_AX_PORT_CFG_P0);
  return port != 0xffffffff && ((port >> reg::B_AX_NET_TYPE_P0_SH) & reg::B_AX_NET_TYPE_P0_MSK) == net_type;
}

bool HalKestrel::set_station_identity(const uint8_t own[6], const uint8_t bssid[6],
                                      uint8_t net_type, uint16_t aid) {""")
replace("kestrel/HalKestrel.cpp", """  const bool ok = _fw.fw_upd_addr_cam(/*macid=*/0, own, r::MAC_AX_NET_TYPE_ADHOC,
                                      /*addr_cam_idx=*/0, /*bssid_cam_idx=*/0,
                                      bssid);
  field32(r::R_AX_PORT_CFG_P0, r::MAC_AX_NET_TYPE_ADHOC,""",
        """  const bool ok = _fw.fw_upd_addr_cam(/*macid=*/0, own, net_type,
                                      /*addr_cam_idx=*/0, /*bssid_cam_idx=*/0,
                                      bssid, nullptr, aid);
  field32(r::R_AX_PORT_CFG_P0, net_type,""")
replace("kestrel/HalKestrel.cpp", """  return ok;
}

bool HalKestrel::accept_block_ack(""", """  return ok && (net_type != r::MAC_AX_NET_TYPE_INFRA || port_has_net_type(net_type));
}

bool HalKestrel::accept_block_ack(""")
replace("kestrel/KestrelFw.h", "                       const uint8_t *peer = nullptr);",
        "                       const uint8_t *peer = nullptr, uint16_t aid = 0, uint8_t port = 0, bool valid = true);",
        "                       const uint8_t *peer = nullptr, uint16_t aid = 0);")
replace("kestrel/KestrelFw.cpp", """                                const uint8_t *peer) {
  /* fill_addr_cam_info""", """                                const uint8_t *peer, uint16_t aid,
                                uint8_t port, bool valid) {
  /* fill_addr_cam_info""", """                                const uint8_t *peer, uint16_t aid) {
  /* fill_addr_cam_info""")
replace("kestrel/KestrelFw.cpp", "  /* dword9..11: aid12 / sec — all 0 */",
        """  // rtw89 cam.h FWCMD_SET_ADDR_AID12: dword 9 bits 0..11 (zero before association).
  put_le32(c + 36, sw(aid, 0xfff, 0));""")

# Both the radio protocol and the PCIe bus links are local to this build.
# A distinct API makes accidentally using the station's MACID for AWDL impossible.
replace("IRadio.h", "  /* --- Receive side of a block-ack session",
        """  virtual bool ArmConcurrentAwdl(const devourer::MacAddr &) { return false; }
  virtual bool ClearConcurrentAwdl() { return true; }
  virtual bool SendConcurrentAwdl(const uint8_t *, size_t) { return false; }
  virtual bool ProbeStationChannel(uint8_t, uint64_t &, uint64_t &, uint64_t &, bool &) { return false; }

  /* --- Receive side of a block-ack session""")
replace("kestrel/RtlKestrelDevice.h", "  bool EndBlockAck() override;", """  bool EndBlockAck() override;
  bool ArmConcurrentAwdl(const devourer::MacAddr &own) override;
  bool ClearConcurrentAwdl() override;
  bool SendConcurrentAwdl(const uint8_t *packet, size_t len) override;
  bool ProbeStationChannel(uint8_t target, uint64_t &out, uint64_t &dwell, uint64_t &back,
                           bool &return_failed) override;""")
replace("kestrel/RtlKestrelDevice.h", "  bool _block_ack = false;", """  bool _awdl_ready = false;
  uint16_t _awdl_seq = 0;
  bool send_on_port(const uint8_t *packet, size_t length, uint8_t port);
  bool _block_ack = false;""")
replace("kestrel/HalKestrel.h", "  bool port_has_net_type(uint8_t net_type);",
        """  bool port_has_net_type(uint8_t net_type);
  bool arm_secondary_awdl(const uint8_t own[6]);
  bool clear_secondary_awdl();
  bool probe_station_channel(uint8_t home, uint8_t target, uint64_t &out, uint64_t &dwell, uint64_t &back,
                             bool &return_failed);""")
replace("kestrel/HalKestrel.h", "  uint8_t _cur_primary = 0;", """  bool _awdl_port_owned = false;
  uint32_t _awdl_port_saved = 0;
  uint8_t _cur_primary = 0;""")
replace("kestrel/HalKestrel.cpp", "void HalKestrel::set_channel_mac(unsigned width_mhz)",
        '#include "kestrel_awdl_hal.inc"\n\nvoid HalKestrel::set_channel_mac(unsigned width_mhz)')
replace("kestrel/HalKestrel.cpp", "#include <chrono>", "#include <chrono>\n#include <cstdio>")
replace("kestrel/HalKestrel.cpp", '#include "HalKestrel.h"', '#include "HalKestrel.h"\n#include "rtl_probe_ddv.h"')
replace("kestrel/HalKestrel.h", "  void rf_write(uint8_t path, uint8_t rf_addr, uint32_t val);",
        "  bool probe_program_rf_channel(uint8_t channel);\n  void rf_write(uint8_t path, uint8_t rf_addr, uint32_t val);")
rf_write = "void HalKestrel::rf_write(uint8_t path, uint8_t rf_addr, uint32_t val) {"
replace("kestrel/HalKestrel.cpp", rf_write, """bool HalKestrel::probe_program_rf_channel(uint8_t channel) {
  rtl_probe::DdvWrites writes(this);
  kestrel_halrf_ctl_band_ch_bw(_halrf_ctx, _cur_band_type, channel, CHANNEL_WIDTH_20);
  std::fprintf(stderr, "rtl-sta: probe-ddv-write phase=%s a=%s b=%s upper_a=%s upper_b=%s\\n",
               channel == 149 ? "visit" : "return", writes.status(0), writes.status(1),
               writes.upper(0), writes.upper(1));
  return writes.confirmed();
}

""" + rf_write + """
  if (rf_addr == 0x18 && path <= 1) {
    if (auto *probe = rtl_probe::DdvWrites::for_device(this)) {
      probe->write(_device, path, val, [] { delay_us(1); });
      return;
    }
  }""")
replace("kestrel/RtlKestrelDevice.cpp", "#include <chrono>", "#include <chrono>\n#include <cstdio>")
replace("kestrel/RtlKestrelDevice.cpp", "void RtlKestrelDevice::SetCcaMode(bool disabled)",
        '#include "kestrel_awdl_device.inc"\n\nvoid RtlKestrelDevice::SetCcaMode(bool disabled)')
replace("kestrel/KestrelFw.cpp", "put_le32(c + 8, 0x1u /* VALID BIT(0) */",
        "put_le32(c + 8, (valid ? 1u : 0u) /* VALID BIT(0) */")
replace("kestrel/KestrelFw.cpp", "put_le32(c + 52, 0x1u /* B_VALID BIT(0) */",
        "put_le32(c + 52, (valid ? 1u : 0u) /* B_VALID BIT(0) */")
replace("kestrel/KestrelFw.cpp", "put_le32(c + 32, sw(macid, 0xff, 0));",
        "put_le32(c + 32, sw(macid, 0xff, 0) | sw(port, 7, 8) | sw(port, 7, 11));")
head = "bool RtlKestrelDevice::send_packet(const uint8_t *packet, size_t length) {"
replace("kestrel/RtlKestrelDevice.cpp", head, head + """
  return send_on_port(packet, length, 0);
}

bool RtlKestrelDevice::send_on_port(const uint8_t *packet, size_t length, uint8_t port) {""")
replace("kestrel/RtlKestrelDevice.cpp", "  auto buf = aggregatable", """  auto &sequence = port ? _awdl_seq : _tx_seq;
  auto buf = aggregatable""")
descriptor = """                 ? kestrel::build_data_txdesc(frame, flen, tr, 0, own_seq,
                                              wd_len, txcnt, stf, &aggregate)
             : use_data_q
                 ? kestrel::build_data_txdesc(frame, flen, tr, 0,
                                              _tx_seq++ & 0xfff, wd_len, txcnt,
                                              stf)
                 : kestrel::build_mgnt_txdesc(frame, flen, tr, 0,
                                              _tx_seq++ & 0xfff, wd_len, txcnt,
                                              stf);"""
replace("kestrel/RtlKestrelDevice.cpp", descriptor,
        descriptor.replace("tr, 0,", "tr, port,").replace("_tx_seq++", "sequence++"))
replace("kestrel/RtlKestrelDevice.cpp", "  if (use_data_q)\n    ep = _tx_data_q;", """  // rtw89 TXWD_INFO0_MULTIPORT_ID, bits 6:4. Port 0 is already zero.
  if (port) buf[wd_len] |= static_cast<uint8_t>(port << 4);
  if (use_data_q)
    ep = _tx_data_q;""")

# Validate all anchors before any writes. A retry after an interrupted write
# accepts either version for each successfully replaced anchor.
for path, text in staged.items():
    if path.read_text(encoding="utf-8") != text:
        path.write_text(text, encoding="utf-8")
for name in ("kestrel_awdl_hal.inc", "kestrel_awdl_device.inc", "rtl_probe_ddv.h"):
    data = Path(__file__).with_name(name).read_bytes()
    dest = src / "kestrel" / name
    if not dest.exists() or dest.read_bytes() != data:
        dest.write_bytes(data)
print("C852 station port patch ready")
