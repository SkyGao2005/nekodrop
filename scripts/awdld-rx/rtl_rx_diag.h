#pragma once

#include <stddef.h>
#include <stdint.h>
#include <stdatomic.h>

/* One radio connection per awdld process. Only the pipe reader updates
 * pipe_* while the event loop samples them. All other counters belong to
 * the event loop. enabled is set once before the reader thread starts. */
extern struct rtl_rx_diagnostics {
	int enabled;
	_Atomic unsigned long long pipe_data, pipe_oversize_data, pipe_evicted_data;
	unsigned long long owl_ok_data, owl_ignore_data, owl_error_data, owl_nomem_data;
	unsigned long long owl_ethernet, host_no_if, host_invalid_ip6, wintun_ok, wintun_fail;
} rtl_rx;

/* RADIO_LINK_RX uses a radiotap header followed by the 802.11 MPDU. Read
 * only the type bits; neither an FCS nor a QoS/A-MSDU payload changes them. */
static inline int rtl_rx_is_data(const uint8_t *frame, size_t length) {
	if (length < 8 || frame[0] != 0)
		return 0;
	size_t header = frame[2] | ((size_t)frame[3] << 8);
	return header >= 8 && header <= length - 2 && (frame[header] & 0x0c) == 0x08;
}

void rtl_rx_diag_init(void);
void rtl_rx_diag_log(int final);
