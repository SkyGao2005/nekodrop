// SPDX-License-Identifier: GPL-2.0-only
#include "rtl_coex_pipe.h"
#include "RxPacket.h"
#include "radio_link.h"
#include <windows.h>

#include <cassert>
#include <cstring>
#include <vector>

namespace {
const char pipe_name[] = R"(\\.\pipe\nekodrop-rtl-coex-test)";
const rtl_coex::Mac own{2, 1, 2, 3, 4, 5}, peer{2, 5, 4, 3, 2, 1}, infra{2, 7, 7, 7, 7, 7};

HANDLE connect() {
  for (int i = 0; i < 500; ++i) {
    auto h = CreateFileA(pipe_name, GENERIC_READ | GENERIC_WRITE, 0, nullptr, OPEN_EXISTING, 0, nullptr);
    if (h != INVALID_HANDLE_VALUE) return h;
    Sleep(5);
  }
  return INVALID_HANDLE_VALUE;
}
void read(HANDLE h, void *buf, DWORD size) {
  DWORD available = 0, got = 0;
  for (int i = 0; i < 500; ++i) {
    assert(PeekNamedPipe(h, nullptr, 0, nullptr, &available, nullptr));
    if (available >= size) break;
    Sleep(5);
  }
  assert(available >= size && ReadFile(h, buf, size, &got, nullptr) && got == size);
}
void write(HANDLE h, uint16_t type, std::span<const uint8_t> bytes) {
  DWORD count = 0;
  radio_link_header header{type, 0, static_cast<uint32_t>(bytes.size())};
  assert(WriteFile(h, &header, sizeof(header), &count, nullptr) && count == sizeof(header));
  assert(WriteFile(h, bytes.data(), header.length, &count, nullptr) && count == header.length);
}
void hello(HANDLE h) {
  radio_link_header header{};
  radio_link_hello value{};
  read(h, &header, sizeof(header));
  assert(header.type == RADIO_LINK_HELLO && header.length == sizeof(value));
  read(h, &value, sizeof(value));
  assert(value.version == RADIO_LINK_VERSION && value.channel == 44 && value.width_mhz == 20 && !value.reserved[0]);
}
std::vector<uint8_t> action(const rtl_coex::Mac &from, const rtl_coex::Mac &to) {
  std::vector<uint8_t> f(24, 0);
  f[0] = 0xd0;
  std::copy(to.begin(), to.end(), f.begin() + 4);
  std::copy(from.begin(), from.end(), f.begin() + 10);
  std::copy(rtl_coex::bssid.begin(), rtl_coex::bssid.end(), f.begin() + 16);
  f.insert(f.end(), {0x7f, 0, 0x17, 0xf2, 8, 0});
  f.resize(40);
  return f;
}
std::vector<uint8_t> data(const rtl_coex::Mac &from, const rtl_coex::Mac &to) {
  auto f = action(from, to);
  f.resize(24);
  f[0] = 0x08;
  f.insert(f.end(), {0xaa, 0xaa, 0x03, 0, 0x17, 0xf2, 8, 0, 3, 4, 0, 0, 0, 0, 0x86, 0xdd});
  f.resize(f.size() + 40);
  return f;
}
void tx_frame(HANDLE client, const std::vector<uint8_t> &f) {
  std::vector<uint8_t> packet{0, 0, 8, 0, 0, 0, 0, 0};
  packet.insert(packet.end(), f.begin(), f.end());
  write(client, RADIO_LINK_TX, packet);
}
}

int main() {
  unsigned arms = 0, sends = 0, clears = 0;
  RtlCoexPipe link(44, infra, {
    [&](const auto &a, const auto &b) { ++arms; return a == own && b == rtl_coex::bssid; },
    [&](const uint8_t *, size_t) { ++sends; return true; }, [&] { ++clears; return true; }});
  assert(link.start(pipe_name));
  HANDLE probe = connect();
  assert(probe != INVALID_HANDLE_VALUE);
  hello(probe);
  CloseHandle(probe);
  HANDLE client = connect();
  assert(client != INVALID_HANDLE_VALUE);
  hello(client);
  write(client, RADIO_LINK_SET_BSSID_FILTER, rtl_coex::bssid);
  write(client, RADIO_LINK_SET_ADDRESS, own);
  write(client, RADIO_LINK_SET_CHANNEL, std::array<uint8_t, 1>{44});
  tx_frame(client, action(own, peer));
  tx_frame(client, data(own, peer));
  for (int i = 0; i < 500 && sends < 2; ++i) { assert(!link.poll()); Sleep(5); }
  assert(link.active() && arms == 1 && sends == 2);
  auto f = data(peer, own);
  f.insert(f.end(), {0, 0, 0, 0});
  Packet packet{};
  packet.Data = f;
  packet.RxAtrib.fcs_present = true;
  packet.RxAtrib.rssi[0] = 60;
  f[1] = 2; // AP data path must never enter the AWDL pipe.
  link.receive(packet);
  f[1] = 0;
  link.receive(packet);
  radio_link_header header{};
  read(client, &header, sizeof(header));
  assert(header.type == RADIO_LINK_RX && header.length == 10 + f.size());
  std::vector<uint8_t> received(header.length);
  read(client, received.data(), header.length);
  assert(received[8] == 0x10 && received[9] == static_cast<uint8_t>(-50));
  assert(std::equal(f.begin(), f.end(), received.begin() + 10));
  write(client, RADIO_LINK_SET_CHANNEL, std::array<uint8_t, 1>{149});
  const char *error = nullptr;
  for (int i = 0; i < 500 && !error; ++i) { error = link.poll(); Sleep(5); }
  assert(error && std::strcmp(error, "error=coex-channel") == 0 && sends == 2);
  // Stop must cancel the blocked pipe reader even while the client is open.
  assert(link.stop() && clears == 1);
  assert(link.stop() && clears == 1);
  CloseHandle(client);
}
