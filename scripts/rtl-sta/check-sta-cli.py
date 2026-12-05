"""Check the production Windows CLI and pipe lifecycle without opening a radio."""
import subprocess
import sys


def invoke(args, payload, status, lines):
    run = subprocess.run([sys.argv[1], *args], input=payload, capture_output=True, timeout=12)
    if run.returncode != status or run.stdout.decode("ascii").splitlines() != lines:
        sys.exit("standalone station CLI self-test failed")


profile = (
    b"ssid=bench\r\nbssid=02:00:00:00:00:01\r\nchannel=44\r\n"
    b"psk=" + b"A" * 64 + b"\r\ntap={12345678-1111-1111-1111-123456789abc}\r\n"
    b"mac=02:00:00:00:00:02\r\n\r\n"
)
invoke(["--sta-only", "44"], b"", 2, [])
invoke(["--sta-only"], b"ssid=partial\n\n", 1, ["rtl-sta: error=profile", "rtl-sta: state=failed"])
# The valid header and quit are delivered together. The CLI acknowledges
# shutdown before opening the PCI proxy, including on a CI host with no C852.
invoke(["--sta-only"], profile + b"quit\r\n", 0, ["rtl-sta: stopped"])
invoke(["--sta-managed"], profile + b"quit\r\n", 0, ["rtl-sta: stopped"])
invoke(["--sta-managed", "149"], b"", 2, [])
invoke(["--sta-managed"], b"ssid=partial\n\n", 1, ["rtl-sta: error=profile", "rtl-sta: state=failed"])
invoke(["--sta-managed"], profile + b"probe\n", 1, ["rtl-sta: error=probe-command", "rtl-sta: state=failed"])
invoke(["--sta-awdl", "44"], profile + b"quit\n", 0, ["rtl-sta: stopped"])
invoke(["--sta-awdl", "149"], profile + b"quit\n", 1, ["rtl-sta: error=coex-channel", "rtl-sta: state=failed"])
invoke(["--sta-awdl", "44x"], b"", 2, [])
invoke(["--sta-awdl"], b"", 2, [])
invoke(["--sta-awdl", "36"], b"", 2, [])
home36 = profile.replace(b"channel=44", b"channel=36")
invoke(["--sta-channel-probe", "149"], home36 + b"quit\n", 0, ["rtl-sta: stopped"])
invoke(["--sta-channel-probe", "149"], home36 + b"probe\n", 1,
       ["rtl-sta: error=probe-command", "rtl-sta: state=failed"])
invoke(["--sta-channel-probe", "149"], profile.replace(b"channel=44", b"channel=149"), 1,
       ["rtl-sta: error=excursion-failed", "rtl-sta: state=failed"])
invoke(["--sta-channel-probe", "149"], profile + b"quit\n", 1,
       ["rtl-sta: error=excursion-failed", "rtl-sta: state=failed"])
invoke(["--sta-channel-probe", "44"], b"", 2, [])
print("RTL station, concurrent and channel probe CLI OK")
