#!/usr/bin/env python3
"""A private virtual X display, e.g. for .tools/screen_e2e.py on a host without the bot desktop.

Xvnc :N (1440x900) with its own Xauthority cookie and no network listener: X on its unix socket only, the VNC side on a
unix socket (mode 600) in $TMPDIR/x-display-N. To watch: vncviewer $TMPDIR/x-display-N/vnc.sock

usage: x_display.py [N]          start display :N (default 21); stays in
                                 the foreground until stopped
       x_display.py [N] --stop   stop it
then:  screen_e2e.py --display :N --xauthority $TMPDIR/x-display-N/Xauthority
"""
import os
import secrets
import signal
import subprocess
import sys

args = [a for a in sys.argv[1:] if not a.startswith("--")]
n = args[0] if args else "21"
if not n.isdigit():
    sys.exit(__doc__)
base = os.path.join(os.environ.get("TMPDIR", "/tmp"), "x-display-" + n)
pid_file = os.path.join(base, "pid")

if "--stop" in sys.argv:
    try:
        pid = int(open(pid_file).read())
        command = open(f"/proc/{pid}/cmdline", "rb").read().split(b"\0")
    except (OSError, ValueError):
        sys.exit(f"display :{n} is not running")
    if command[:2] != [b"Xvnc", f":{n}".encode()]:
        sys.exit(f"pid {pid} is not Xvnc :{n}")
    os.kill(pid, signal.SIGTERM)
    os.remove(pid_file)
    print(f"stopped display :{n}")
    sys.exit(0)

if os.path.exists(f"/tmp/.X11-unix/X{n}"):
    sys.exit(f"display :{n} is taken (not by this tool); pick another number")
os.makedirs(base, mode=0o700, exist_ok=True)
auth, sock = os.path.join(base, "Xauthority"), os.path.join(base, "vnc.sock")
for stale in (auth, sock):
    if os.path.exists(stale):
        os.remove(stale)
os.close(os.open(auth, os.O_WRONLY | os.O_CREAT, 0o600))
# The cookie goes to xauth on stdin, so it is in no command line.
subprocess.run(["xauth", "-f", auth, "source", "-"], input=f"add :{n} MIT-MAGIC-COOKIE-1 {secrets.token_hex(16)}\n", text=True, check=True)
with open(pid_file, "w") as handle:
    handle.write(str(os.getpid()))
os.execvp("Xvnc", ["Xvnc", f":{n}", "-geometry", "1440x900", "-depth", "24", "-auth", auth, "-nolisten", "tcp",
                   "-SecurityTypes", "None", "-localhost", "yes", "-rfbunixpath", sock, "-rfbunixmode", "0600", "-rfbport", "-1"])
