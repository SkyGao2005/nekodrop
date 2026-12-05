// SPDX-License-Identifier: GPL-2.0-only
bool RtlKestrelDevice::ArmConcurrentAwdl(const devourer::MacAddr &own) {
  if (!_infra_identity || !_tx_up || _device.is_usb() || _variant != kestrel::ChipVariant::C8852C ||
      _channel.ChannelWidth != CHANNEL_WIDTH_20 || _awdl_ready || own.bytes == _own.bytes ||
      (own.bytes[0] & 1)) return false;
  _awdl_ready = _hal.arm_secondary_awdl(own.data());
  return _awdl_ready;
}

bool RtlKestrelDevice::ClearConcurrentAwdl() {
  _awdl_ready = false;
  return _hal.clear_secondary_awdl();
}

bool RtlKestrelDevice::SendConcurrentAwdl(const uint8_t *packet, size_t len) {
  return _infra_identity && _awdl_ready && send_on_port(packet, len, 1);
}

bool RtlKestrelDevice::ProbeStationChannel(uint8_t target, uint64_t &out, uint64_t &dwell,
                                          uint64_t &back, bool &return_failed) {
  const char *invalid = nullptr;
  if (!_tx_up || _device.is_usb() || _variant != kestrel::ChipVariant::C8852C) invalid = "device";
  else if (!_infra_identity) invalid = "port";
  else if (_awdl_ready) invalid = "awdl";
  else if (_channel.ChannelWidth != CHANNEL_WIDTH_20) invalid = "width";
  else if (_channel.Band == 6) invalid = "band";
  else if (_channel.Channel != 36 || target != 149) invalid = "channels";
  if (invalid) {
    out = dwell = back = 0;
    return_failed = false;
    std::fprintf(stderr, "rtl-sta: probe-context=%s\nrtl-sta: probe-check=home-readback\n", invalid);
    return false;
  }
  return _hal.probe_station_channel(_channel.Channel, target, out, dwell, back, return_failed);
}
