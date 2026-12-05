"""Run with python3 scripts/test_analyze_rtl_rx.py."""

import unittest
from pathlib import Path

from analyze_rtl_rx import COUNTERS, analyze


FIXTURES = Path(__file__).parent / "fixtures" / "rtl8852ce"
EARLY = (FIXTURES / "early-session.txt").read_text()
EVENING = (FIXTURES / "evening-session.txt").read_text()


def logged(message):
    return "2026-12-05 19:17:09 " + message + "\n"


def sessions(content):
    return analyze(content)["sessions"]


class RtlRxAnalysisTests(unittest.TestCase):
    def test_independent_legacy_sessions(self):
        early, evening = sessions(EARLY + EVENING)
        for session, stamp, expected in (
                (early, "01:33:58", [1, 52, 0, 1399, 198, 0]),
                (evening, "19:17:06", [2, 176, 0, 675, 112, 0])):
            last = session["awdld_stats"]["last"]
            self.assertEqual(last["awdld_time"], stamp)
            self.assertEqual([last["peers"]] + [last["counters"][k] for k in COUNTERS], expected)
            self.assertEqual(session["finding"], "peer_seen_rx_data_zero_in_observed_samples")
            self.assertEqual(session["awdld_stats"]["delta"]["rx_data"], 0)
        self.assertEqual(early["radio_group_data_before_bssid"]["count"], 8)
        self.assertIsNone(evening["radio_group_data_before_bssid"])
        self.assertEqual(evening["radio_ready"]["channel"], 44)
        self.assertEqual(evening["peer_advertisements"][-1]["channel"], 149)
        self.assertEqual(evening["awdld_stats"]["delta"]["rx_action"], 164)

    def test_peer_advertisement_alone(self):
        only, = sessions(logged("radio: devourer [W] radio: event: peer-channel 149"))
        self.assertIsNone(only["radio_ready"])
        self.assertIsNone(only["awdld_stats"])
        self.assertEqual(only["finding"], "insufficient_evidence")

    def test_report_selects_one_underlying_source(self):
        header = "# nekodrop diagnostic report\n## Key log lines\n```\n"
        details = "<details>\n<summary>service.log (last 250 lines)</summary>\n\n```\n"
        report = header + (EARLY + EVENING) * 2 + "```\n" + details + EVENING + "```\n</details>\n"
        self.assertEqual(sessions(report), sessions(EVENING))
        with self.assertRaisesRegex(ValueError, "full logs TXT"):
            analyze(header + EARLY)
        clipped = header + EARLY + "```\n" + details + EVENING.rstrip()[:-9] + "\n(cut at 60000 characters)"
        only, = sessions(clipped)
        self.assertEqual(only["awdld_stats"]["sample_count"], 1)
        self.assertIsNone(only["awdld_stats"]["delta"])
        bundle = "===== service.log (+ service.log.1) =====\n" + EARLY + "===== engine.log =====\n" + EVENING
        self.assertEqual(sessions(bundle), sessions(EARLY))

    def test_restarts_and_discontinuities(self):
        samples = EVENING.splitlines(keepends=True)[-2:]
        boundaries = {
            "radio_restart": logged("radio: devourer [I] radio: ready on channel 44"),
            "awdld_restart": logged("awdld: 19:17:09 INFO : AWDL address <LOCAL> on channel 44"),
            "next_take": logged("taking the card from <OEM-INF>"),
            "log_gap": "[truncated]\n",
            "counter_reset": "",
        }
        for reason, boundary in boundaries.items():
            with self.subTest(reason=reason):
                before, after = sessions(EVENING + boundary + samples[0])
                self.assertEqual(before["end_reason"], reason)
                self.assertIsNone(after["awdld_stats"]["delta"])
        partial, = sessions("".join(samples))
        self.assertIsNone(partial["awdld_stats"]["delta"])

    def test_explicit_process_boundaries_and_late_stdout(self):
        start = logged("process: awdld started pid=10")
        exited = logged("process: awdld exited pid=10")
        restart = logged("process: awdld started pid=20")
        sample = EVENING.splitlines(keepends=True)[-1]
        late = sample.replace("19:17:06", "19:17:10").replace("action 176", "action 179")
        first, second = sessions(start + sample + exited + late + restart + sample)
        self.assertIn("exited", first["processes"]["awdld"])
        self.assertEqual(first["awdld_stats"]["sample_count"], 2)
        self.assertEqual(second["processes"]["awdld"]["pid"], 20)
        self.assertIsNone(second["awdld_stats"]["delta"])

    def test_diagnostic_allowlist_and_pid_reset(self):
        content = (logged("radio: rtl-rx pid=1 ch=44 phase=start data=0 pipe_ok=0")
                   + logged("radio: rtl-rx pid=1 ch=44 phase=sample data=7 pipe_ok=4 private=13")
                   + logged("awdld: 19:17:09 INFO : rxdiag awdld pid=2 pipe_data=4 host_invalid_ip6=3 wintun_ok=1")
                   + logged("awdld: 19:17:09 INFO : rxdiag awdld pid=3 pipe_data=1"))
        before, after = sessions(content)
        radio = before["diagnostics"]["rtl-rx"]
        self.assertEqual(radio["delta"], {"data": 7, "pipe_ok": 4})
        self.assertEqual(before["diagnostics"]["rxdiag awdld"]["last"]["counters"]["host_invalid_ip6"], 3)
        self.assertIsNone(after["diagnostics"]["rxdiag awdld"]["delta"])

    def test_data_and_optional_legacy_fields(self):
        content = EVENING.replace("data 0 | tx", "data 10 (3 joined) | tx").replace(" | unicast rx 0", "")
        only, = sessions(content)
        self.assertEqual(only["finding"], "rx_data_counted")
        self.assertNotIn("unicast_rx", only["awdld_stats"]["delta"])

    def test_repeated_single_sample_is_still_one_observation(self):
        sample = EVENING.splitlines(keepends=True)[-1]
        only, = sessions(logged("taking the card from <OEM-INF>") + sample * 2)
        self.assertEqual(only["awdld_stats"]["sample_count"], 1)
        self.assertIsNone(only["awdld_stats"]["delta"])

    def test_replaced_pid_cannot_reappear_via_buffered_output(self):
        for process, prefix, counter, key in (
            ("awdld", "awdld: 19:17:09 INFO : rxdiag awdld", "pipe_data", "rxdiag awdld"),
            ("nekodrop-radio-rtl", "radio: rtl-rx phase=sample", "data", "rtl-rx"),
        ):
            def sample(pid, value):
                return logged(f"{prefix} pid={pid} {counter}={value}")

            for explicit in (True, False):
                with self.subTest(process=process, explicit=explicit):
                    start = logged(f"process: {process} started pid=20") if explicit else ""
                    late = sample(10, 99)
                    data = sample(10, 1) + start + (late if explicit else "")
                    data += sample(20, 2) + late + sample(20, 5)
                    first, second = sessions(data)
                    self.assertEqual(first["diagnostics"][key]["sample_count"], 1)
                    self.assertEqual(second["diagnostics"][key]["sample_count"], 2)
                    self.assertEqual(second["diagnostics"][key]["delta"], {counter: 3})


if __name__ == "__main__":
    unittest.main()
