"""Add an infrastructure port to pinned devourer. Usage: python patch-kestrel-sta.py DEVOURER."""
from pathlib import Path
import sys

src = Path(sys.argv[1]) / "src"
staged = {}


def replace(name, before, after):
    path = src / name
    text = staged.get(path)
    if text is None:
        text = path.read_text(encoding="utf-8")
    if text.count(after) == 1 and before not in text.replace(after, "", 1):
        staged[path] = text
        return
    if text.count(before) != 1 or after in text:
        sys.exit(f"{name}: unexpected infrastructure station patch anchor")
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
        "                       const uint8_t *peer = nullptr, uint16_t aid = 0);")
replace("kestrel/KestrelFw.cpp", """                                const uint8_t *peer) {
  /* fill_addr_cam_info""", """                                const uint8_t *peer, uint16_t aid) {
  /* fill_addr_cam_info""")
replace("kestrel/KestrelFw.cpp", "  /* dword9..11: aid12 / sec — all 0 */",
        """  // rtw89 cam.h FWCMD_SET_ADDR_AID12: dword 9 bits 0..11 (zero before association).
  put_le32(c + 36, sw(aid, 0xfff, 0));""")

# Validate all anchors before any writes. A retry after an interrupted write
# accepts either version for each successfully replaced anchor.
for path, text in staged.items():
    if path.read_text(encoding="utf-8") != text:
        path.write_text(text, encoding="utf-8")
print("C852 infrastructure port patch ready")
