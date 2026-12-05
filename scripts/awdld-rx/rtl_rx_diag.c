#include "rtl_rx_diag.h"

#include <stdlib.h>
#include <string.h>
#include <windows.h>

#include "log.h"

struct rtl_rx_diagnostics rtl_rx;

void rtl_rx_diag_init(void) {
	const char *setting = getenv("NEKODROP_RTL_RX_DIAG");
	rtl_rx.enabled = setting && strcmp(setting, "1") == 0;
}

void rtl_rx_diag_log(int final) {
	static ULONGLONG previous;
	if (!rtl_rx.enabled)
		return;
	ULONGLONG now = GetTickCount64();
	if (!final && previous && now - previous < 10000)
		return;
	previous = now;
	log_info("rxdiag awdld pid=%lu pipe_data=%llu pipe_oversize_data=%llu pipe_evicted_data=%llu "
	         "owl_ok_data=%llu owl_ignore_data=%llu owl_error_data=%llu owl_nomem_data=%llu "
	         "owl_ethernet=%llu host_no_if=%llu host_invalid_ip6=%llu wintun_ok=%llu wintun_fail=%llu",
	         (unsigned long)GetCurrentProcessId(),
	         atomic_load_explicit(&rtl_rx.pipe_data, memory_order_relaxed),
	         atomic_load_explicit(&rtl_rx.pipe_oversize_data, memory_order_relaxed),
	         atomic_load_explicit(&rtl_rx.pipe_evicted_data, memory_order_relaxed),
	         rtl_rx.owl_ok_data, rtl_rx.owl_ignore_data, rtl_rx.owl_error_data, rtl_rx.owl_nomem_data,
	         rtl_rx.owl_ethernet, rtl_rx.host_no_if, rtl_rx.host_invalid_ip6, rtl_rx.wintun_ok, rtl_rx.wintun_fail);
}
