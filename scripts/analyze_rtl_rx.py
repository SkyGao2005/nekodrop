"""Summarize observed RTL receive counters, in service-log order, as JSON.

Usage: python3 scripts/analyze_rtl_rx.py PATH
Accepts service.log, a diagnostic Markdown report, or its full logs TXT.
Times are local service timestamps. Missing measurements are null.
"""

import argparse
import json
import re
from pathlib import Path


STAMP = re.compile(r"^(\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) (.+)$")
STATS = re.compile(
    r"^awdld: (\d\d:\d\d:\d\d) INFO\s*: peers (\d+) \| rx action (\d+), data (\d+)"
    r"(?: \(\d+ joined\))? \| tx action (\d+), data (\d+)"
    r"(?: \| unicast rx (\d+))? \| sync tree\b"
)
COUNTERS = ("rx_action", "rx_data", "tx_action", "tx_data", "unicast_rx")
RADIO_FIELDS = set("data crc short bssid_drop bssid_match bssid_unset group own other "
                   "oversize reorder_in reorder_out pipe_ok pipe_fail".split())
AWDLD_FIELDS = set("pipe_data pipe_oversize_data pipe_evicted_data owl_ok_data owl_ignore_data "
                   "owl_error_data owl_nomem_data owl_ethernet host_no_if host_invalid_ip6 "
                   "wintun_ok wintun_fail".split())
PROCESS_FOR_DIAG = {"rtl-rx": "nekodrop-radio-rtl", "rxdiag awdld": "awdld"}


def service_lines(content):
    """The report's timeline and key lines repeat or omit raw events."""
    lines = content.splitlines()
    if any(line.startswith("# nekodrop diagnostic report") for line in lines[:5]):
        block = re.search(r"^<summary>service\.log \(last \d+ lines\)</summary>\r?\n"
                          r"(?:[ \t]*\r?\n)*```\r?\n", content, re.MULTILINE)
        if not block:
            raise ValueError("no service.log detail block; use the full logs TXT or service.log")
        tail = content[block.end():].splitlines()
        for i, line in enumerate(tail):
            if line.strip() == "```":
                return "report service.log tail", tail[:i]
            if line.startswith("(cut at "):
                # report.ps1 inserts this after a possibly incomplete line.
                return "truncated report service.log tail", tail[:max(0, i - 1)]
        if not content.endswith(("\n", "\r")):
            tail = tail[:-1]
        return "truncated report service.log tail", tail
    if lines and lines[0].startswith("====="):
        for i, line in enumerate(lines):
            if re.fullmatch(r"===== service\.log(?: \(\+ service\.log\.1\))? =====", line):
                end = next((j for j in range(i + 1, len(lines)) if lines[j].startswith("===== ")), len(lines))
                return "full logs service.log", lines[i + 1:end]
        raise ValueError("no service.log section in the full logs file")
    return "service.log", lines


def series(samples, trusted_start):
    if not samples:
        return None
    first, last = samples[0], samples[-1]
    delta = None
    if trusted_start and len(samples) > 1:
        delta = {k: last["counters"][k] - v for k, v in first["counters"].items()
                 if k in last["counters"]}
    return {"sample_count": len(samples), "first": first, "last": last, "delta": delta}


class Session:
    def __init__(self, time, reason):
        self.start = time
        self.reason = reason
        self.ready = None
        self.advertised = []
        self.daemon_started = False
        self.stats = []
        self.diagnostics = {}
        self.processes = {}
        self.group_data = None
        self.last = time

    def summary(self, end_reason):
        samples = self.stats
        saw_peer = any(s["peers"] > 0 for s in samples)
        finding = "insufficient_evidence"
        if samples and any(s["counters"]["rx_data"] > 0 for s in samples):
            finding = "rx_data_counted"
        elif saw_peer:
            finding = "peer_seen_rx_data_zero_in_observed_samples"
        trusted = self.reason not in ("partial_log", "counter_reset", "log_gap")
        return {"start": self.start, "start_reason": self.reason,
                "last_observation": self.last, "end_reason": end_reason,
                "processes": self.processes,
                "radio_ready": self.ready, "peer_advertisements": self.advertised,
                "awdld_stats": series(samples, trusted), "finding": finding,
                "radio_group_data_before_bssid": self.group_data,
                "diagnostics": {name: series(values, trusted or values[0]["phase"] == "start")
                                for name, values in self.diagnostics.items()}}


def parse_diagnostics(message):
    if message.startswith("radio:") and "rtl-rx " in message:
        name, fields = "rtl-rx", RADIO_FIELDS
    elif message.startswith("awdld:") and "rxdiag awdld " in message:
        name, fields = "rxdiag awdld", AWDLD_FIELDS
    else:
        return None
    tags = dict(re.findall(r"\b([a-z_0-9]+)=([a-z]+|\d+)\b", message.split(name + " ", 1)[1]))
    phase = tags.get("phase", "sample")
    if phase not in ("start", "sample", "end") or not tags.get("pid", "").isdigit():
        return None
    counters = {k: int(v) for k, v in tags.items() if k in fields and v.isdigit()}
    if not counters:
        return None
    sample = {"pid": int(tags["pid"]), "phase": phase, "counters": counters}
    if name == "rtl-rx" and tags.get("ch", "").isdigit():
        sample["channel"] = int(tags["ch"])
    return name, sample


def analyze(content):
    source, lines = service_lines(content)
    sessions = []
    current = None
    next_reason = "partial_log"
    pids = {}
    declared = {}
    retired = set()

    def remember_pid(name, pid):
        if name in pids and pids[name] != pid:
            retired.add((name, pids[name]))
        pids[name] = pid

    def end_processes():
        retired.update(pids.items())
        pids.clear()
        declared.clear()

    def close(reason):
        nonlocal current
        if current:
            sessions.append(current.summary(reason))
            current = None

    for line in lines:
        if line.strip() in ("...", "[...]", "[truncated]"):
            close("log_gap")
            # A gap can hide both a restart and OS reuse of the same PID.
            pids.clear()
            declared.clear()
            retired.clear()
            next_reason = "log_gap"
            continue
        entry = STAMP.match(line)
        if not entry:
            continue
        time, message = entry.groups()
        if message.startswith("taking the card from "):
            close("next_take")
            end_processes()
            current = Session(time, "taking_card")
            continue
        if message.startswith(("timing: radio stopped in ", "giving the card back to ")):
            if current:
                current.last = time
            close("radio_stopped")
            end_processes()
            next_reason = "partial_log"
            continue
        process = re.fullmatch(r"process: (nekodrop-radio-rtl|awdld) (started|exited) pid=(\d+)", message)
        if process:
            name, event, pid = process.groups()
            if event == "started":
                if current and (name in current.processes or current.stats or
                                any(PROCESS_FOR_DIAG[key] == name for key in current.diagnostics)):
                    close("process_restart")
                declared[name] = int(pid)
                remember_pid(name, int(pid))
                retired.discard((name, int(pid)))  # A new launch can reuse a PID.
                if not current:
                    current = Session(time, "process_start")
                current.processes[name] = {"pid": int(pid), "started": time}
                current.last = time
            elif current:
                active = current.processes.get(name)
                if active and active["pid"] == int(pid):
                    active["exited"] = time
                    current.last = time
            # The last buffered stdout can arrive after the exit notification.
            continue
        if not message.startswith(("radio:", "awdld:")):
            continue
        ready = re.search(r"\bradio: ready on channel (\d+)\b", message)
        peer = re.search(r"\bevent: peer-channel (\d+)\b", message)
        daemon = bool(re.match(r"awdld: \d\d:\d\d:\d\d INFO\s*: AWDL address ", message))
        group = re.search(r"\bradio: received (\d+) group-addressed data frames\b", message)
        stats = STATS.match(message)
        diagnostic = parse_diagnostics(message)
        if not any((ready, peer, daemon, group, stats, diagnostic)):
            continue
        if ready and current and (current.ready or current.stats or current.daemon_started):
            close("radio_restart")
        if daemon and current and (current.daemon_started or current.stats):
            close("awdld_restart")
        if diagnostic:
            name, sample = diagnostic
            process_name = PROCESS_FOR_DIAG[name]
            pid = sample["pid"]
            if (process_name, pid) in retired or declared.get(process_name, pid) != pid:
                continue  # Buffered output from before the replacement process started.
            remember_pid(process_name, pid)
            old = current.diagnostics.get(name, []) if current else []
            if old and (sample["phase"] == "start" or sample["pid"] != old[-1]["pid"]):
                close("diagnostic_process_restart")
                next_reason = "diagnostic_process_restart"
            elif old and any(v < old[-1]["counters"][k] for k, v in sample["counters"].items()
                             if k in old[-1]["counters"]):
                close("counter_reset")
                next_reason = "counter_reset"
        if stats:
            daemon_time, peers, *numbers = stats.groups()
            counters = {k: int(v) for k, v in zip(COUNTERS, numbers) if v is not None}
            if current and current.stats:
                previous = current.stats[-1]["counters"]
                if any(v < previous[k] for k, v in counters.items() if k in previous):
                    close("counter_reset")
                    next_reason = "counter_reset"
        if not current:
            reason = "radio_ready" if ready else "awdld_start" if daemon else next_reason
            current = Session(time, reason)
            next_reason = "partial_log"
        current.last = time
        if ready:
            current.ready = {"time": time, "channel": int(ready[1])}
        elif peer:
            current.advertised.append({"time": time, "channel": int(peer[1])})
        elif daemon:
            current.daemon_started = True
        elif group:
            current.group_data = {"time": time, "count": int(group[1])}
        elif stats:
            sample = {"time": time, "awdld_time": daemon_time, "peers": int(peers),
                      "counters": counters}
            if not current.stats or current.stats[-1] != sample:
                current.stats.append(sample)
        elif diagnostic:
            name, sample = diagnostic
            values = current.diagnostics.setdefault(name, [])
            sample = {"time": time, **sample}
            if not values or values[-1] != sample:
                values.append(sample)
    close("end_of_input")
    return {"source": source, "sessions": sessions}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("log", type=Path)
    args = parser.parse_args()
    try:
        result = analyze(args.log.read_text(encoding="utf-8-sig"))
    except (ValueError, OSError) as error:
        parser.exit(2, f"{error}\n")
    print(json.dumps(result, indent=2))
